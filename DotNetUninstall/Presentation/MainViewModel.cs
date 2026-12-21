using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization; // For JsonPropertyName attributes mapping kebab-case properties
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DotNetUninstall.Core.Interaction;
using DotNetUninstall.Core.Providers;
using DotNetUninstall.Dotnetup;
using DotNetUninstall.Models;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.UI.Xaml;
using Mono.Unix.Native; // Mono.Posix for elevation detection
using NuGet.Versioning;
using Octokit;
using Uno.Extensions.Navigation;
using Windows.Foundation.Metadata;

namespace DotNetUninstall.Presentation;

public partial class MainViewModel : ObservableObject
{
    private readonly INavigator _navigator;
    private readonly IUserConfirmation _userConfirmation;
    private readonly InventoryService _inventory;

    public ObservableCollection<DotnetInstallEntry> SdkItems { get; } = new();
    public ObservableCollection<DotnetInstallEntry> RuntimeItems { get; } = new();
    public ObservableCollection<ChannelGroup> GroupedSdkItems { get; } = new();
    public ObservableCollection<ChannelGroup> GroupedRuntimeItems { get; } = new();
    public int SdkCount => SdkItems.Count;
    public int RuntimeCount => RuntimeItems.Count;
    public int TotalCount => SdkItems.Count + RuntimeItems.Count;

    // Elevation (sudo/root) detection on macOS
    [ObservableProperty]
    private bool isElevated; // True when effective UID == 0 (macOS/Linux)

    [ObservableProperty]
    private string? originalUser; // SUDO_USER or current user when elevated

    [ObservableProperty]
    private bool showElevationWarning; // Controls visibility of the banner

    [ObservableProperty]
    private bool showElevationOffer; // Shown when NOT elevated on macOS

    public bool CanPerformUninstalls
        => !OperatingSystem.IsMacOS() || IsElevated; // On macOS require elevation

    /// <summary>
    /// Whether this particular entry can be removed right now: the source must allow it, and
    /// elevation is only demanded for entries that actually need it (platform installs).
    /// </summary>
    public bool CanUninstallEntry(DotnetInstallEntry? entry)
        => entry is { CanUninstall: true } && (!entry.RequiresElevation || CanPerformUninstalls);

    // By reference: two rows may be equal records, and only the clicked one is being removed.
    private readonly HashSet<DotnetInstallEntry> _uninstalling = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether this row's uninstall is running, from the approval until the row is gone.</summary>
    public bool IsUninstalling(DotnetInstallEntry? entry) => entry is not null && _uninstalling.Contains(entry);

    /// <summary>Raised on the UI thread when the result of <see cref="IsUninstalling"/> changes.</summary>
    public event Action? UninstallingChanged;

    /// <summary>
    /// Set by the view to animate rows and whole channel cards out. It is awaited before the items are
    /// taken out of the collections and returns the cleanup to run afterwards.
    /// </summary>
    public Func<IReadOnlyCollection<DotnetInstallEntry>, IReadOnlyCollection<ChannelGroup>, Task<Action>>? AnimateRemoval { get; set; }

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private string? statusMessage;

    [ObservableProperty]
    private string? errorMessage;

    public bool ShowErrorBanner => !string.IsNullOrWhiteSpace(ErrorMessage);

    partial void OnErrorMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(ShowErrorBanner));
        RaiseBannerNotificationStateChanged();
    }

    /// <summary>Raised when an uninstall ended with an error, so the view can open the message center.</summary>
    public event Action? UninstallFailed;

    // Legacy properties retained for minimal XAML changes but now constant
    [ObservableProperty]
    private bool hasUninstallTool = true; // Always true: using embedded logic

    [ObservableProperty]
    private string? uninstallToolPath; // Unused

    [ObservableProperty]
    private string? uninstallToolVersion; // Unused

    [ObservableProperty]
    private string? suggestedDownload; // Unused

    // GitHub update notification
    [ObservableProperty]
    private string? latestReleaseTag;

    [ObservableProperty]
    private bool hasUpdate;

    [ObservableProperty]
    private string? updateMessage;

    // Metadata acquisition status flags
    [ObservableProperty]
    private bool isUsingSnapshot; // True when data came from embedded snapshot (no network)

    [ObservableProperty]
    private bool isUsingCachedLive; // True when data served from on-disk cached JSON within TTL

    [ObservableProperty]
    private bool isSnapshotBannerDismissed;

    [ObservableProperty]
    private bool isCachedLiveBannerDismissed;

    [ObservableProperty]
    private bool isUpdateBannerDismissed;

    /// <summary>
    /// Set from inventory diagnostics when the dotnetup source cannot be used, e.g. because it is
    /// not installed. Null means there is nothing to report.
    /// </summary>
    [ObservableProperty]
    private string? dotnetupStatusMessage;

    [ObservableProperty]
    private bool isDotnetupBannerDismissed;

    public bool ShowSnapshotBanner => IsUsingSnapshot && !IsSnapshotBannerDismissed;

    public bool ShowCachedLiveBanner => IsUsingCachedLive && !IsCachedLiveBannerDismissed;

    public bool ShowUpdateBanner => HasUpdate && !IsUpdateBannerDismissed;

    public string UpdateNotificationMessage
        => string.IsNullOrWhiteSpace(UpdateMessage)
            ? "A newer release is available."
            : UpdateMessage;

    public string ElevationWarningMessage
    {
        get
        {
            var user = string.IsNullOrWhiteSpace(OriginalUser) ? Environment.UserName : OriginalUser;
            return $"Original user: {user}. Uninstalls may affect the entire system. Proceed with caution.";
        }
    }

    public string ElevationOfferMessage
        => "Some uninstall operations may require administrator rights. Relaunch with elevated privileges to uninstall all entries.";

    /// <summary>True when the dotnetup source has something to say and the user has not dismissed it.</summary>
    public bool ShowDotnetupBanner
        => !string.IsNullOrWhiteSpace(DotnetupStatusMessage) && !IsDotnetupBannerDismissed;

    public string DotnetupBannerMessage => DotnetupStatusMessage ?? string.Empty;

    /// <summary>Shown when dotnetup is absent, so the user knows the app is not simply missing entries.</summary>
    public string DotnetupMissingHint
        => "Install dotnetup to have its SDKs and runtimes listed and managed here too.";

    /// <summary>
    /// True when at least one listed entry can only be removed with administrator rights. A list that
    /// only holds user-owned entries (for example dotnetup's) gains nothing from an elevation offer.
    /// </summary>
    public bool AnyEntryNeedsElevation
        => SdkItems.Concat(RuntimeItems).Any(e => e.CanUninstall && e.RequiresElevation);

    public bool ShowElevationOfferBanner => ShowElevationOffer && AnyEntryNeedsElevation;

    /// <summary>
    /// Explains why an entry's Uninstall button is disabled by the missing elevation, or null when
    /// elevation is not what is in the way.
    /// </summary>
    public string? UninstallElevationHint(DotnetInstallEntry? entry)
        => entry is { CanUninstall: true, RequiresElevation: true } && !CanPerformUninstalls
            ? "Administrator rights are required to uninstall this entry. Relaunch as administrator first."
            : null;

    public int ActiveBannerCount
        => (ShowErrorBanner ? 1 : 0)
        + (ShowSnapshotBanner ? 1 : 0)
        + (ShowCachedLiveBanner ? 1 : 0)
        + (ShowUpdateBanner ? 1 : 0)
        + (ShowElevationWarning ? 1 : 0)
        + (ShowElevationOfferBanner ? 1 : 0)
        + (ShowDotnetupBanner ? 1 : 0);

    public bool HasActiveBanners => ActiveBannerCount > 0;

    public string MessageCenterAutomationName
        => HasActiveBanners
            ? $"Messages and notifications, {ActiveBannerCount} active"
            : "Messages and notifications";

    // User preference: metadata-enriched details are optional and off by default
    [ObservableProperty]
    private bool showDotNetMetadata;

    [ObservableProperty]
    private string themeMode = "System";

    public IReadOnlyList<string> ThemeModes { get; } = ["System", "Light", "Dark"];

    public ElementTheme RequestedElementTheme => ThemeMode switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    // Effective runtime mode for the current session.
    [ObservableProperty]
    private bool isMetadataEnabledInSession;

    private readonly SemaphoreSlim metadataModeChangeGate = new(1, 1);

    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand<DotnetInstallEntry> UninstallCommand { get; }
    public IAsyncRelayCommand BrowseCommand { get; }
    public IAsyncRelayCommand CheckUpdateNowCommand { get; }
    public IAsyncRelayCommand ClearCacheCommand { get; }

    public string Title { get; }
    public string AppVersion => GetCurrentVersion();

    public MainViewModel(IStringLocalizer localizer, IOptions<AppConfig> appInfo, INavigator navigator, IUserConfirmation userConfirmation, InventoryService inventory)
    {
        _navigator = navigator;
        // The elevation offer depends on what is listed, so follow the lists.
        SdkItems.CollectionChanged += (_, _) => OnEntriesChangedForElevation();
        RuntimeItems.CollectionChanged += (_, _) => OnEntriesChangedForElevation();
        _userConfirmation = userConfirmation ?? throw new ArgumentNullException(nameof(userConfirmation));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        Title = $".NET Uninstall Tool UI - {localizer["ApplicationName"]} {appInfo?.Value?.Environment}";
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        UninstallCommand = new AsyncRelayCommand<DotnetInstallEntry>(UninstallAsync, _ => HasUninstallTool);
        BrowseCommand = new AsyncRelayCommand(BrowseAsync);
        CheckUpdateNowCommand = new AsyncRelayCommand(ForceCheckForUpdatesAsync);
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync);
        var uiSettings = LoadUiSettings();
        showDotNetMetadata = uiSettings.ShowDotNetMetadata;
        themeMode = NormalizeThemeMode(uiSettings.ThemeMode);
        isMetadataEnabledInSession = showDotNetMetadata;
        SdkItems.CollectionChanged += (_, __) =>
        {
            OnPropertyChanged(nameof(SdkCount));
            OnPropertyChanged(nameof(TotalCount));
        };
        RuntimeItems.CollectionChanged += (_, __) =>
        {
            OnPropertyChanged(nameof(RuntimeCount));
            OnPropertyChanged(nameof(TotalCount));
        };
        // External tool path no longer required.
        DetectElevation();
        // Fire and forget update check
        _ = Task.Run(CheckForUpdatesAsync);
    }

    public async Task RefreshAsync()
    {
        // A running uninstall updates the list itself when it ends.
        if (IsLoading || _uninstalling.Count > 0) return;
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = "Refreshing...";
        SdkItems.Clear();
        RuntimeItems.Clear();
        try
        {
            if (await DiscoverEntriesAsync() is { } entries)
            {
                AddEntries(entries);
            }
            BuildGroups();
            StatusMessage = $"Loaded {TotalCount} entries.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "Failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnShowDotNetMetadataChanged(bool value)
    {
        PersistUiSettings();
        _ = ApplyMetadataModeChangeAsync(value);
    }

    private async Task ApplyMetadataModeChangeAsync(bool enabled)
    {
        await metadataModeChangeGate.WaitAsync();
        try
        {
            if (IsMetadataEnabledInSession == enabled)
            {
                return;
            }

            IsMetadataEnabledInSession = enabled;
            StatusMessage = enabled
                ? "Metadata mode enabled. Refreshing..."
                : "Metadata mode disabled. Refreshing...";

            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            metadataModeChangeGate.Release();
        }
    }

    partial void OnIsUsingSnapshotChanged(bool value)
    {
        if (!value)
        {
            IsSnapshotBannerDismissed = false;
        }

        OnPropertyChanged(nameof(ShowSnapshotBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnIsUsingCachedLiveChanged(bool value)
    {
        if (!value)
        {
            IsCachedLiveBannerDismissed = false;
        }

        OnPropertyChanged(nameof(ShowCachedLiveBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnHasUpdateChanged(bool value)
    {
        IsUpdateBannerDismissed = false;

        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(UpdateNotificationMessage));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnShowElevationWarningChanged(bool value)
    {
        RaiseBannerNotificationStateChanged();
    }

    partial void OnShowElevationOfferChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowElevationOfferBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnIsSnapshotBannerDismissedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSnapshotBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnIsCachedLiveBannerDismissedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCachedLiveBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnIsUpdateBannerDismissedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowUpdateBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnDotnetupStatusMessageChanged(string? value)
    {
        // A fresh diagnosis should be visible again even if an earlier one was dismissed.
        IsDotnetupBannerDismissed = false;
        OnPropertyChanged(nameof(ShowDotnetupBanner));
        OnPropertyChanged(nameof(DotnetupBannerMessage));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnIsDotnetupBannerDismissedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDotnetupBanner));
        RaiseBannerNotificationStateChanged();
    }

    partial void OnLatestReleaseTagChanged(string? value)
    {
        if (HasUpdate)
        {
            IsUpdateBannerDismissed = false;
        }
    }

    partial void OnUpdateMessageChanged(string? value)
    {
        if (HasUpdate && !string.IsNullOrWhiteSpace(value))
        {
            IsUpdateBannerDismissed = false;
        }

        OnPropertyChanged(nameof(UpdateNotificationMessage));
    }

    partial void OnOriginalUserChanged(string? value)
    {
        OnPropertyChanged(nameof(ElevationWarningMessage));
    }

    [RelayCommand]
    private void DismissSnapshotBanner()
    {
        IsSnapshotBannerDismissed = true;
    }

    [RelayCommand]
    private void DismissCachedLiveBanner()
    {
        IsCachedLiveBannerDismissed = true;
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsUpdateBannerDismissed = true;
    }

    [RelayCommand]
    private void DismissDotnetupBanner()
    {
        IsDotnetupBannerDismissed = true;
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorMessage = null;
    }

    [RelayCommand]
    private void DismissAllBanners()
    {
        ErrorMessage = null;
        IsSnapshotBannerDismissed = true;
        IsCachedLiveBannerDismissed = true;
        IsUpdateBannerDismissed = true;
        IsDotnetupBannerDismissed = true;
        ShowElevationWarning = false;
        ShowElevationOffer = false;
    }

    private void OnEntriesChangedForElevation()
    {
        OnPropertyChanged(nameof(AnyEntryNeedsElevation));
        OnPropertyChanged(nameof(ShowElevationOfferBanner));
        RaiseBannerNotificationStateChanged();
    }

    private void RaiseBannerNotificationStateChanged()
    {
        OnPropertyChanged(nameof(ActiveBannerCount));
        OnPropertyChanged(nameof(HasActiveBanners));
        OnPropertyChanged(nameof(MessageCenterAutomationName));
    }

    partial void OnThemeModeChanged(string value)
    {
        var normalized = NormalizeThemeMode(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            ThemeMode = normalized;
            return;
        }

        PersistUiSettings();
        OnPropertyChanged(nameof(RequestedElementTheme));
    }

    private static string NormalizeThemeMode(string? value)
    {
        if (string.Equals(value, "Light", StringComparison.OrdinalIgnoreCase)) return "Light";
        if (string.Equals(value, "Dark", StringComparison.OrdinalIgnoreCase)) return "Dark";
        return "System";
    }


    /// <summary>
    /// Turns source diagnostics into the message-center banner. A source being unavailable is
    /// reported but never treated as an error: the entries from other sources are unaffected.
    /// </summary>
    private void PublishSourceDiagnostics(IReadOnlyList<SourceDiagnostic> diagnostics)
    {
        var dotnetup = diagnostics.FirstOrDefault(
            d => string.Equals(d.SourceId, DotnetupSource.SourceId, StringComparison.OrdinalIgnoreCase));

        DotnetupStatusMessage = dotnetup?.Message;
    }

    /// <summary>Lists the installs with their metadata, or null (with the error message set) on failure.</summary>
    private async Task<List<DotnetInstallEntry>?> DiscoverEntriesAsync()
    {
        var parsed = new List<DotnetInstallEntry>();
        try
        {
            // Discovery goes through the inventory facade so that additional installation sources
            // can be added without touching this view model.
            var snapshot = await _inventory.GetAsync();
            parsed.AddRange(snapshot.Items);
            PublishSourceDiagnostics(snapshot.Diagnostics);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return null;
        }

        if (!IsMetadataEnabledInSession)
        {
            IsUsingSnapshot = false;
            IsUsingCachedLive = false;
        }

        // Prepare metadata before building the final entries
        if (IsMetadataEnabledInSession)
        {
            try
            {
                var neededChannels = new HashSet<string>(parsed.Select(p => DeriveChannel(p.Version)), StringComparer.OrdinalIgnoreCase);
                if (neededChannels.Count > 0)
                {
                    await EnsureMetadataAsync(neededChannels);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = (StatusMessage ?? "") + $" (Metadata fetch failed: {ex.Message})";
            }
        }

        var entries = new List<DotnetInstallEntry>(parsed.Count);
        foreach (var baseEntry in parsed)
        {
            DotnetInstallEntry finalEntry = baseEntry;
            if (IsMetadataEnabledInSession)
            {
                try
                {
                    var channel = DeriveChannel(baseEntry.Version);
                    ChannelResolved? meta = null;
                    if (_channelCache != null)
                    {
                        _channelCache.TryGetValue(channel, out meta);
                    }
                    var (previewKind, previewNum) = DerivePreviewInfo(baseEntry.Version);
                    bool isPreview = previewKind != "ga";
                    bool outOfSupport = meta != null && (meta.SupportPhase == "eol" || (meta.EolDate.HasValue && meta.EolDate.Value < DateTime.UtcNow.Date));
                    bool isSecurity = meta != null && ((baseEntry.Type == "sdk" && meta.SecurityVersions.Contains(baseEntry.Version)) || (baseEntry.Type == "runtime" && meta.SecurityVersions.Contains(baseEntry.Version)));
                    SecurityStatus securityStatus = SecurityStatus.None;
                    string? securityTooltip = null;
                    if (meta != null)
                    {
                        var latestSec = baseEntry.Type == "sdk" ? meta.LatestSecuritySdk : meta.LatestSecurityRuntime;
                        (securityStatus, securityTooltip) = DotNetUninstall.Core.SecurityClassificationHelper.Classify(baseEntry.Version, latestSec, isSecurity);
                    }
                    finalEntry = baseEntry with
                    {
                        Channel = channel,
                        ReleaseType = meta?.ReleaseType?.ToUpperInvariant(),
                        SupportPhase = meta?.SupportPhase,
                        IsOutOfSupport = outOfSupport,
                        PreviewKind = previewKind,
                        PreviewNumber = previewNum,
                        IsPreview = isPreview,
                        IsSecurityUpdate = isSecurity,
                        EolDate = meta?.EolDate,
                        SecurityStatus = securityStatus,
                        SecurityTooltip = securityTooltip,
                        ReleaseDate = ResolveReleaseDate(meta, baseEntry.Version),
                        ReleaseNotesUrl = ResolveReleaseNotes(meta, baseEntry.Version)
                    };
                }
                catch { }
            }

            entries.Add(finalEntry);
        }

        return entries;
    }

    private void AddEntries(IEnumerable<DotnetInstallEntry> entries)
    {
        foreach (var entry in entries)
        {
            (entry.Type == "sdk" ? SdkItems : RuntimeItems).Add(entry);
        }
    }

    private static readonly Uri ReleaseMetadataIndex = new("https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json");
    private const string AppDataDirectoryName = "dotnet-uninstall-ui";
    private const string UiSettingsFileName = "ui-settings.json";

    private sealed class UiSettings
    {
        public bool ShowDotNetMetadata { get; set; }
        public string ThemeMode { get; set; } = "System";
    }

    // Real schema (subset) for releases-index.json
    private sealed class ReleasesIndexRoot
    {
        [JsonPropertyName("releases-index")] public List<ChannelInfo>? ReleasesIndex { get; set; }
    }
    private sealed class ChannelInfo
    {
        [JsonPropertyName("channel-version")] public string? ChannelVersion { get; set; }
        [JsonPropertyName("release-type")] public string? ReleaseType { get; set; }      // lts | sts
        [JsonPropertyName("support-phase")] public string? SupportPhase { get; set; }     // preview | go-live | active | maintenance | eol
        [JsonPropertyName("eol-date")] public DateTime? EolDate { get; set; }
        [JsonPropertyName("releases.json")] public string? ReleasesJson { get; set; }
    }
    // Per-channel releases.json subset
    private sealed class ChannelReleases { public List<ChannelRelease>? Releases { get; set; } }
    private sealed class ChannelRelease
    {
        [JsonPropertyName("release-version")] public string? ReleaseVersion { get; set; }
        [JsonPropertyName("release-date")] public DateTime? ReleaseDate { get; set; }
        [JsonPropertyName("release-notes")] public string? ReleaseNotes { get; set; }
        public bool? Security { get; set; }
        public SdkRelease? Sdk { get; set; }
        public List<SdkRelease>? Sdks { get; set; }
        public RuntimeRelease? Runtime { get; set; }
    }
    private sealed class SdkRelease { public string? Version { get; set; } }
    private sealed class RuntimeRelease { public string? Version { get; set; } }

    // Simple in-memory cache (lifetime of process)
    private static DateTime _metaCacheTime = DateTime.MinValue;
    private static Dictionary<string, ChannelResolved>? _channelCache; // key = channel
    private sealed class ChannelResolved
    {
        public string? ReleaseType { get; set; }
        public string? SupportPhase { get; set; }
        public DateTime? EolDate { get; set; }
        public HashSet<string> SdkVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RuntimeVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> SecurityVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? LatestSdk { get; set; }
        public string? LatestRuntime { get; set; }
        public DateTime? MauiEolDate { get; set; }
        public string? LatestSecuritySdk { get; set; }
        public string? LatestSecurityRuntime { get; set; }
        // Per-version release date & notes
        public Dictionary<string, DateTime?> ReleaseDates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string?> ReleaseNotes { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Map version -> CVE ids (flattened), union stored in AllCves
        public Dictionary<string, List<string>> VersionCves { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AllCves { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, DateTime?>? _mauiLifecycle; // channel -> eolDate
    private static bool _mauiLifecycleLoaded;

    private static string GetAppDataRootPath()
    {
        try
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                var dir = System.IO.Path.Combine(baseDir, AppDataDirectoryName);
                System.IO.Directory.CreateDirectory(dir);
                return dir;
            }
        }
        catch { }

        try
        {
            var fallback = System.IO.Path.Combine(System.IO.Path.GetTempPath(), AppDataDirectoryName);
            System.IO.Directory.CreateDirectory(fallback);
            return fallback;
        }
        catch
        {
            return System.IO.Path.GetTempPath();
        }
    }

    private static string GetUiSettingsPath() => System.IO.Path.Combine(GetAppDataRootPath(), UiSettingsFileName);

    private static UiSettings LoadUiSettings()
    {
        try
        {
            var settingsPath = GetUiSettingsPath();
            if (System.IO.File.Exists(settingsPath))
            {
                var json = System.IO.File.ReadAllText(settingsPath);
                var settings = JsonSerializer.Deserialize<UiSettings>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (settings != null)
                {
                    return settings;
                }
            }
        }
        catch { }

        return new UiSettings();
    }

    private void PersistUiSettings()
    {
        try
        {
            var settings = new UiSettings
            {
                ShowDotNetMetadata = ShowDotNetMetadata,
                ThemeMode = ThemeMode
            };
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var settingsPath = GetUiSettingsPath();
            System.IO.File.WriteAllText(settingsPath, json);
        }
        catch { }
    }

    private static void EnsureMauiLifecycleLoaded()
    {
        if (_mauiLifecycleLoaded) return;
        _mauiLifecycleLoaded = true;
        try
        {
            var asm = typeof(MainViewModel).Assembly;
            var res = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("MetadataSnapshot.maui-lifecycle.json", StringComparison.OrdinalIgnoreCase));
            if (res == null) return;
            using var s = asm.GetManifestResourceStream(res);
            if (s == null) return;
            using var doc = JsonDocument.Parse(s);
            var dict = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entries.EnumerateArray())
                {
                    var channel = e.TryGetProperty("channel", out var chEl) ? chEl.GetString() : null;
                    DateTime? eol = null;
                    if (e.TryGetProperty("eolDate", out var eolEl) && eolEl.ValueKind == JsonValueKind.String)
                    {
                        if (DateTime.TryParse(eolEl.GetString(), out var parsed)) eol = parsed.Date;
                    }
                    if (!string.IsNullOrWhiteSpace(channel)) dict[channel!] = eol;
                }
            }
            _mauiLifecycle = dict;
        }
        catch { }
    }

    private static string DeriveChannel(string version)
    {
        if (NuGet.Versioning.NuGetVersion.TryParse(version, out var nv))
        {
            return nv.Major + "." + nv.Minor;
        }
        // Fallback to previous heuristic
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _)) return parts[0] + "." + parts[1];
        if (parts.Length >= 1) return parts[0];
        return version;
    }

    private static (string kind, int? number) DerivePreviewInfo(string version)
    {
        if (NuGet.Versioning.NuGetVersion.TryParse(version, out var nv))
        {
            if (!nv.IsPrerelease) return ("ga", null);
            // nv.ReleaseLabels is IEnumerable<string>
            var labels = nv.ReleaseLabels?.ToArray() ?? Array.Empty<string>();
            if (labels.Length == 0) return ("ga", null);
            var first = labels[0].ToLowerInvariant();
            if (first == "preview" || first == "rc")
            {
                int? num = null;
                if (labels.Length > 1 && int.TryParse(labels[1], out var n)) num = n;
                return (first, num);
            }
            return ("ga", null);
        }
        // Fallback regex (should rarely be needed once parsing succeeds)
        var v = version.ToLowerInvariant();
        var m = System.Text.RegularExpressions.Regex.Match(v, "-(preview|rc)(?:\\.(?<n>[0-9]+))?");
        if (!m.Success) return ("ga", null);
        int? num2 = null;
        if (m.Groups["n"].Success && int.TryParse(m.Groups["n"].Value, out var parsed2)) num2 = parsed2;
        return (m.Groups[1].Value, num2);
    }

    private static DateTime? ResolveReleaseDate(ChannelResolved? meta, string version)
    {
        if (meta == null) return null;
        if (meta.ReleaseDates.TryGetValue(version, out var dt)) return dt;
        return null;
    }

    private static string? ResolveReleaseNotes(ChannelResolved? meta, string version)
    {
        if (meta == null) return null;
        if (meta.ReleaseNotes.TryGetValue(version, out var rn)) return rn;
        return null;
    }

    private async Task EnsureMetadataAsync(HashSet<string> neededChannels)
    {
        // Refresh in-memory cache every 12 hours
        if (_channelCache != null && (DateTime.UtcNow - _metaCacheTime) < TimeSpan.FromHours(12))
        {
            // If cache already contains all needed channels, we are done
            if (neededChannels.All(c => _channelCache.ContainsKey(c))) return;
        }

        _channelCache ??= new();
        ReleasesIndexRoot? indexRoot = null;
        bool usedSnapshot = false;
        bool usedDiskCache = false;

        // Determine disk cache paths
        string? cacheDir = null;
        try
        {
            cacheDir = System.IO.Path.Combine(GetAppDataRootPath(), "cache");
            System.IO.Directory.CreateDirectory(cacheDir);
        }
        catch { cacheDir = null; }

        var indexCachePath = cacheDir is null ? null : System.IO.Path.Combine(cacheDir, "releases-index.json");
        TimeSpan diskTtl = TimeSpan.FromDays(1); // TTL for disk cached live results

        // Try disk cache first (fresh enough)
        if (indexCachePath != null && System.IO.File.Exists(indexCachePath))
        {
            try
            {
                var age = DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(indexCachePath);
                if (age < diskTtl)
                {
                    var json = await System.IO.File.ReadAllTextAsync(indexCachePath);
                    indexRoot = JsonSerializer.Deserialize<ReleasesIndexRoot>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (indexRoot != null) usedDiskCache = true;
                }
            }
            catch { }
        }

        // If not served from disk cache attempt live network
        if (indexRoot == null)
        {
            try
            {
                using var http = new HttpClient();
                using var s = await http.GetStreamAsync(ReleaseMetadataIndex);
                indexRoot = await JsonSerializer.DeserializeAsync<ReleasesIndexRoot>(s, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                // Write to disk cache
                if (indexRoot != null && indexCachePath != null)
                {
                    try
                    {
                        var json = JsonSerializer.Serialize(indexRoot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        await System.IO.File.WriteAllTextAsync(indexCachePath, json);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Fallback to embedded snapshot if still null
        if (indexRoot == null)
        {
            try
            {
                var asm = typeof(MainViewModel).Assembly;
                var snapshotName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("MetadataSnapshot.releases-index.json", StringComparison.OrdinalIgnoreCase));
                if (snapshotName != null)
                {
                    using var rs = asm.GetManifestResourceStream(snapshotName);
                    if (rs != null)
                    {
                        indexRoot = await JsonSerializer.DeserializeAsync<ReleasesIndexRoot>(rs, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        usedSnapshot = indexRoot != null;
                    }
                }
            }
            catch { }
        }

        if (indexRoot?.ReleasesIndex == null) return;

        var indexLookup = indexRoot.ReleasesIndex
            .Where(c => !string.IsNullOrWhiteSpace(c.ChannelVersion))
            .ToDictionary(c => c.ChannelVersion!, StringComparer.OrdinalIgnoreCase);

        foreach (var ch in neededChannels)
        {
            if (_channelCache.ContainsKey(ch)) continue; // already cached
            if (!indexLookup.TryGetValue(ch, out var ci) || string.IsNullOrWhiteSpace(ci.ReleasesJson)) continue;
            try
            {
                ChannelReleases? rels = null;
                if (!usedSnapshot)
                {
                    try
                    {
                        ChannelReleases? diskCached = null;
                        string? channelCachePath = null;
                        if (cacheDir != null)
                        {
                            channelCachePath = System.IO.Path.Combine(cacheDir, $"channel-{ch}.json");
                            if (System.IO.File.Exists(channelCachePath))
                            {
                                try
                                {
                                    var age = DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(channelCachePath);
                                    if (age < diskTtl)
                                    {
                                        var cachedJson = await System.IO.File.ReadAllTextAsync(channelCachePath);
                                        diskCached = JsonSerializer.Deserialize<ChannelReleases>(cachedJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                                        if (diskCached != null) usedDiskCache = true;
                                    }
                                }
                                catch { }
                            }
                        }
                        if (diskCached != null)
                        {
                            rels = diskCached;
                        }
                        else
                        {
                            using var http = new HttpClient();
                            using var rs = await http.GetStreamAsync(ci.ReleasesJson);
                            rels = await JsonSerializer.DeserializeAsync<ChannelReleases>(rs, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                            if (rels != null && channelCachePath != null)
                            {
                                try
                                {
                                    var json = JsonSerializer.Serialize(rels, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                                    await System.IO.File.WriteAllTextAsync(channelCachePath, json);
                                }
                                catch { }
                            }
                        }
                    }
                    catch { /* will attempt snapshot below */ }
                }
                if (rels == null)
                {
                    // Attempt snapshot file: replace domain path with local resource naming convention
                    // Expect file name like 'releases-index' provides channel 'x.y' file pattern maybe not shipped; skip if unavailable
                    var asm = typeof(MainViewModel).Assembly;
                    var channelToken = ch.Replace('.', '_');
                    var resourceName = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains($"MetadataSnapshot.{channelToken}", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                    if (resourceName != null)
                    {
                        try
                        {
                            using var rs2 = asm.GetManifestResourceStream(resourceName);
                            if (rs2 != null)
                            {
                                rels = await JsonSerializer.DeserializeAsync<ChannelReleases>(rs2, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                            }
                        }
                        catch { }
                    }
                }
                var resolved = new ChannelResolved
                {
                    ReleaseType = ci.ReleaseType?.ToLowerInvariant(),
                    SupportPhase = ci.SupportPhase?.ToLowerInvariant(),
                    EolDate = ci.EolDate?.Date
                };
                if (rels?.Releases != null)
                {
                    int dbgTotalReleases = 0;
                    int dbgWithDate = 0;
                    // We prefer highest stable (non-prerelease) versions; if none exist for a channel (e.g., during preview / RC)
                    // we fallback to the highest prerelease so the UI can still surface a Latest badge (e.g., 10.0.0-rc.2).
                    NuGetVersion? maxStableSdk = null;
                    NuGetVersion? maxStableRuntime = null;
                    NuGetVersion? maxStableSecSdk = null;
                    NuGetVersion? maxStableSecRuntime = null;
                    NuGetVersion? maxAnySdk = null;
                    NuGetVersion? maxAnyRuntime = null;
                    NuGetVersion? maxAnySecSdk = null;       // any security (incl. prerelease)
                    NuGetVersion? maxAnySecRuntime = null;    // any security (incl. prerelease)
                    foreach (var r in rels.Releases)
                    {
                        dbgTotalReleases++;
                        bool sec = r.Security == true;
                        List<string>? cves = null;
                        if (sec && r is not null)
                        {
                            try
                            {
                                if (r is ChannelRelease cr && cr.GetType().GetProperty("CveList") != null) { }
                            }
                            catch { }
                        }
                        void AddSdk(string? v) { if (!string.IsNullOrWhiteSpace(v)) { resolved.SdkVersions.Add(v); if (sec) resolved.SecurityVersions.Add(v); } }
                        void AddRuntime(string? v) { if (!string.IsNullOrWhiteSpace(v)) { resolved.RuntimeVersions.Add(v); if (sec) resolved.SecurityVersions.Add(v); } }
#pragma warning disable CS8602
                        var localSdk = r.Sdk;
#pragma warning restore CS8602
                        if (localSdk is not null)
                        {
                            var sdkVerTmp = localSdk.Version;
                            if (!string.IsNullOrWhiteSpace(sdkVerTmp)) AddSdk(sdkVerTmp);
                        }
                        if (r.Sdks != null) foreach (var srel in r.Sdks) { var sv = srel.Version; if (!string.IsNullOrWhiteSpace(sv)) AddSdk(sv); }
                        var rtVerTmp = r.Runtime?.Version;
                        if (!string.IsNullOrWhiteSpace(rtVerTmp)) AddRuntime(rtVerTmp);

                        // Track latest versions (stable and any) for SDK
                        var sdkVersionString = r.Sdk?.Version;
                        if (!string.IsNullOrWhiteSpace(sdkVersionString) && NuGetVersion.TryParse(sdkVersionString, out var sdkNv))
                        {
                            if (maxAnySdk == null || sdkNv > maxAnySdk) maxAnySdk = sdkNv;
                            if (!sdkNv.IsPrerelease && (maxStableSdk == null || sdkNv > maxStableSdk)) maxStableSdk = sdkNv;
                            if (sec)
                            {
                                if (maxAnySecSdk == null || sdkNv > maxAnySecSdk) maxAnySecSdk = sdkNv;
                                if (!sdkNv.IsPrerelease && (maxStableSecSdk == null || sdkNv > maxStableSecSdk)) maxStableSecSdk = sdkNv;
                            }
                        }
                        // Track latest versions (stable and any) for Runtime
                        if (r.Runtime?.Version != null && NuGetVersion.TryParse(r.Runtime.Version, out var rtNv))
                        {
                            if (maxAnyRuntime == null || rtNv > maxAnyRuntime) maxAnyRuntime = rtNv;
                            if (!rtNv.IsPrerelease && (maxStableRuntime == null || rtNv > maxStableRuntime)) maxStableRuntime = rtNv;
                            if (sec)
                            {
                                if (maxAnySecRuntime == null || rtNv > maxAnySecRuntime) maxAnySecRuntime = rtNv;
                                if (!rtNv.IsPrerelease && (maxStableSecRuntime == null || rtNv > maxStableSecRuntime)) maxStableSecRuntime = rtNv;
                            }
                        }

                        // Parse CVE list placeholder
                        if (sec)
                        {
                            try
                            {
                                var keyVer = r.Sdk?.Version ?? r.Runtime?.Version;
                                if (!string.IsNullOrWhiteSpace(keyVer)) resolved.VersionCves[keyVer!] = cves ?? new List<string>();
                            }
                            catch { }
                        }
                        // Track release date / notes keyed by primary version (prefer SDK version, else runtime, else channel release-version)
                        // Capture all plausible version keys (some installed entries show shorter release-version while metadata contains full build)
                        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(r.Sdk?.Version)) keys.Add(r.Sdk!.Version!);
                        if (!string.IsNullOrWhiteSpace(r.Runtime?.Version)) keys.Add(r.Runtime!.Version!);
                        if (!string.IsNullOrWhiteSpace(r.ReleaseVersion)) keys.Add(r.ReleaseVersion!);
                        // Some metadata includes "version-display"; attempt reflection-free extraction by scanning runtime JSON? (Not strongly typed here)
                        // If runtime version contains a build suffix (e.g., -rc.2.25502.107) and release-version is shorter (-rc.2), our keys set already has both.
                        foreach (var k in keys)
                        {
                            if (r.ReleaseDate.HasValue)
                            {
                                dbgWithDate++;
                                if (!resolved.ReleaseDates.ContainsKey(k)) resolved.ReleaseDates[k] = r.ReleaseDate.Value.Date;
                            }
                            if (!string.IsNullOrWhiteSpace(r.ReleaseNotes) && !resolved.ReleaseNotes.ContainsKey(k)) resolved.ReleaseNotes[k] = r.ReleaseNotes;
                        }
                    }
                    // Apply fallback: prefer stable, else prerelease
                    resolved.LatestSdk = (maxStableSdk ?? maxAnySdk)?.ToNormalizedString();
                    resolved.LatestRuntime = (maxStableRuntime ?? maxAnyRuntime)?.ToNormalizedString();
                    resolved.LatestSecuritySdk = (maxStableSecSdk ?? maxAnySecSdk)?.ToNormalizedString();
                    resolved.LatestSecurityRuntime = (maxStableSecRuntime ?? maxAnySecRuntime)?.ToNormalizedString();
                }
                _channelCache[ch] = resolved;
            }
            catch { /* ignore per-channel errors */ }
        }
        _metaCacheTime = DateTime.UtcNow;
        IsUsingSnapshot = usedSnapshot;
        IsUsingCachedLive = !usedSnapshot && usedDiskCache;
    }

    private async Task ClearCacheAsync()
    {
        if (IsLoading) return;
        try
        {
            var cacheDir = System.IO.Path.Combine(GetAppDataRootPath(), "cache");
            if (System.IO.Directory.Exists(cacheDir))
            {
                System.IO.Directory.Delete(cacheDir, true);
            }
        }
        catch { /* ignore errors deleting cache */ }
        _channelCache = null;
        _metaCacheTime = DateTime.MinValue;
        IsUsingCachedLive = false;
        IsUsingSnapshot = false;
        StatusMessage = "Cache cleared. Refreshing...";
        await RefreshAsync();
    }

    // TagEntriesAsync removed; tagging now performed during initial list parsing for better Uno binding behavior.

    private async Task UninstallAsync(DotnetInstallEntry? entry)
    {
        if (entry == null) return;
        await UninstallEntryAsync(entry);
        if (ShowErrorBanner)
        {
            UninstallFailed?.Invoke();
        }
    }

    private async Task UninstallEntryAsync(DotnetInstallEntry entry)
    {
        // The UI disables the button, but the command is the actual gate.
        if (entry.RequiresElevation && !CanPerformUninstalls)
        {
            ErrorMessage = "Administrator rights are required to uninstall this entry. Relaunch as administrator first.";
            return;
        }
        if (!entry.CanUninstall)
        {
            ErrorMessage = entry.Reason ?? "This entry cannot be uninstalled.";
            return;
        }
        ErrorMessage = null;
        StatusMessage = $"Uninstalling {entry.Type} {entry.Version}...";
        try
        {
            // Installer-backed entries carry a command; requirement-backed (dotnetup) entries carry a target instead.
            if (entry.RequirementTarget is null && string.IsNullOrWhiteSpace(entry.UninstallCommand)) { ErrorMessage = "Missing uninstall command."; StatusMessage = null; return; }
            // Explicit confirmation is mandatory; if no prompt can be shown, the operation is refused.
            if (!await ConfirmAsync($"Are you sure you want to uninstall {entry.Type} {entry.Version}?"))
            {
                if (string.IsNullOrEmpty(ErrorMessage))
                {
                    StatusMessage = "Uninstall canceled.";
                }
                return;
            }
            SetUninstalling(entry, true);
            // Off the UI thread, so the progress ring keeps turning whatever a source does synchronously.
            var result = await Task.Run(() => _inventory.UninstallAsync(entry));
            // Also after a failure: the tool may have removed something before it failed.
            await ReconcileAfterUninstallAsync();
            if (!result.Succeeded)
            {
                // Last, so a failing re-scan cannot replace the reason the uninstall failed.
                ErrorMessage = $"Could not uninstall {entry.Type} {entry.Version}. {result.Message}".TrimEnd();
            }
            StatusMessage = result.Succeeded ? $"Uninstalled {entry.Type} {entry.Version}." : "Uninstall failed.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "Uninstall failed.";
        }
        finally
        {
            SetUninstalling(entry, false);
        }
    }

    private void SetUninstalling(DotnetInstallEntry entry, bool value)
    {
        if (value ? _uninstalling.Add(entry) : _uninstalling.Remove(entry))
        {
            UninstallingChanged?.Invoke();
        }
    }

    /// <summary>
    /// Brings the list in line with the machine after an uninstall. Rows that are gone are animated out
    /// in place, which keeps the other cards as they are; anything else rebuilds the list.
    /// </summary>
    private async Task ReconcileAfterUninstallAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        try
        {
            if (await DiscoverEntriesAsync() is not { } entries) return;

            var added = new List<DotnetInstallEntry>(entries);
            var gone = SdkItems.Concat(RuntimeItems).Where(e => !added.Remove(e)).ToList();
            if (added.Count > 0)
            {
                SdkItems.Clear();
                RuntimeItems.Clear();
                AddEntries(entries);
                BuildGroups();
            }
            else if (gone.Count > 0)
            {
                await RemoveEntriesAsync(gone);
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task RemoveEntriesAsync(List<DotnetInstallEntry> gone)
    {
        var goneSet = new HashSet<DotnetInstallEntry>(gone, ReferenceEqualityComparer.Instance);
        var emptied = GroupedSdkItems.Concat(GroupedRuntimeItems).Where(g => g.Items.All(goneSet.Contains)).ToList();

        Action? cleanup = null;
        if (AnimateRemoval is { } animate)
        {
            try { cleanup = await animate(goneSet, emptied); }
            catch { /* The animation is cosmetic; the rows are removed regardless. */ }
        }

        foreach (var groups in new[] { GroupedSdkItems, GroupedRuntimeItems })
        {
            foreach (var group in groups.ToList())
            {
                if (emptied.Contains(group)) groups.Remove(group);
                else RemoveByReference(group.Items, goneSet);
            }
        }
        RemoveByReference(SdkItems, goneSet);
        RemoveByReference(RuntimeItems, goneSet);
        cleanup?.Invoke();
    }

    private static void RemoveByReference(ObservableCollection<DotnetInstallEntry> items, HashSet<DotnetInstallEntry> gone)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (gone.Contains(items[i])) items.RemoveAt(i);
        }
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        var request = new UserConfirmationRequest(
            Title: "Confirm Uninstall",
            Message: message,
            ApproveText: "Uninstall",
            DeclineText: "Cancel");

        try
        {
            var outcome = await _userConfirmation.ConfirmAsync(request);
            if (outcome != UserConfirmationOutcome.Approved && outcome != UserConfirmationOutcome.Declined)
            {
                // Fail closed: surface the reason instead of silently doing nothing.
                ErrorMessage = "Could not display the confirmation prompt; the uninstall was aborted.";
            }

            return outcome == UserConfirmationOutcome.Approved;
        }
        catch (Exception ex)
        {
            // Fail closed: an unexpected prompt failure is never an approval.
            ErrorMessage = $"Could not display the confirmation prompt ({ex.Message}); the uninstall was aborted.";
            return false;
        }
    }

    private async Task BrowseAsync()
    {
        try
        {
            var pickerAvailable = ApiInformation.IsTypePresent("Windows.Storage.Pickers.FileOpenPicker");
            if (!pickerAvailable)
            {
                ErrorMessage = "File picker API unavailable; paste path manually.";
                return;
            }
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
#if WINDOWS
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Microsoft.UI.Xaml.Window.Current);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }
            catch { }
#endif
            picker.FileTypeFilter.Add("*");
            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                UninstallToolPath = file.Path;
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private Task ApplyToolPathAsync() => Task.CompletedTask; // No-op

    private static string[] SplitLines(string text) => text
        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<(int exitCode, string stdout, string stderr)> RunProcessAsync(string fileName, string arguments)
    {
        var tcs = new TaskCompletionSource<(int, string, string)>();
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        string so = string.Empty, se = string.Empty;
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) so += e.Data + "\n"; };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) se += e.Data + "\n"; };
        proc.Exited += (_, _) => tcs.TrySetResult((proc.ExitCode, so, se));
        if (!proc.Start()) throw new InvalidOperationException($"Cannot start process {fileName}");
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return await tcs.Task.ConfigureAwait(false);
    }

    private void BuildGroups()
    {
        GroupedSdkItems.Clear();
        GroupedRuntimeItems.Clear();
        static (int major, int minor) ParseChannel(string? channel)
        {
            if (string.IsNullOrWhiteSpace(channel)) return (-1, -1);
            var parts = channel.Split('.', StringSplitOptions.RemoveEmptyEntries);
            int major = -1, minor = -1;
            if (parts.Length > 0) int.TryParse(parts[0], out major);
            if (parts.Length > 1) int.TryParse(parts[1], out minor);
            return (major, minor);
        }
        IOrderedEnumerable<IGrouping<string?, DotnetInstallEntry>> OrderGroups(IEnumerable<IGrouping<string?, DotnetInstallEntry>> groups)
            => groups.OrderByDescending(g => ParseChannel(g.Key).major)
                     .ThenByDescending(g => ParseChannel(g.Key).minor);
        if (SdkItems.Count > 0)
        {
            foreach (var grp in OrderGroups(SdkItems.GroupBy(i => i.Channel ?? DeriveChannel(i.Version))))
            {
                var first = grp.FirstOrDefault();
                var rt = first?.ReleaseType?.ToUpperInvariant();
                ChannelResolved? cr = null;
                if (IsMetadataEnabledInSession)
                {
                    _channelCache?.TryGetValue(grp.Key!, out cr);
                }
                DateTime? mauiEol = null;
                if (IsMetadataEnabledInSession)
                {
                    EnsureMauiLifecycleLoaded();
                    if (_mauiLifecycle != null && grp.Key != null && _mauiLifecycle.TryGetValue(grp.Key, out var mdt)) mauiEol = mdt;
                }
                bool latestRelevantIsSecurity = false;
                if (cr?.LatestSecuritySdk != null && cr.LatestSdk == cr.LatestSecuritySdk)
                {
                    latestRelevantIsSecurity = true;
                }
                GroupedSdkItems.Add(new ChannelGroup(
                    grp.Key!,
                    grp,
                    rt,
                    first?.SupportPhase,
                    first?.EolDate,
                    mauiEol,
                    cr?.LatestSdk,
                    cr?.LatestRuntime,
                    cr?.LatestSecuritySdk,
                    cr?.LatestSecurityRuntime,
                    isSdkGroup: true,
                    latestRelevantIsSecurity: latestRelevantIsSecurity));
            }
        }
        if (RuntimeItems.Count > 0)
        {
            foreach (var grp in OrderGroups(RuntimeItems.GroupBy(i => i.Channel ?? DeriveChannel(i.Version))))
            {
                var first = grp.FirstOrDefault();
                var rt2 = first?.ReleaseType?.ToUpperInvariant();
                ChannelResolved? cr2 = null;
                if (IsMetadataEnabledInSession)
                {
                    _channelCache?.TryGetValue(grp.Key!, out cr2);
                }
                DateTime? mauiEol2 = null;
                if (IsMetadataEnabledInSession)
                {
                    EnsureMauiLifecycleLoaded();
                    if (_mauiLifecycle != null && grp.Key != null && _mauiLifecycle.TryGetValue(grp.Key, out var mdt2)) mauiEol2 = mdt2;
                }
                bool latestRelevantIsSecurityRt = false;
                if (cr2?.LatestSecurityRuntime != null && cr2.LatestRuntime == cr2.LatestSecurityRuntime)
                {
                    latestRelevantIsSecurityRt = true;
                }
                GroupedRuntimeItems.Add(new ChannelGroup(
                    grp.Key!,
                    grp,
                    rt2,
                    first?.SupportPhase,
                    first?.EolDate,
                    mauiEol2,
                    cr2?.LatestSdk,
                    cr2?.LatestRuntime,
                    cr2?.LatestSecuritySdk,
                    cr2?.LatestSecurityRuntime,
                    isSdkGroup: false,
                    latestRelevantIsSecurity: latestRelevantIsSecurityRt));
            }
        }
        OnPropertyChanged(nameof(GroupedSdkItems));
        OnPropertyChanged(nameof(GroupedRuntimeItems));
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            // Limit to at most once per day using a small persisted stamp file.
            var stamp = GetUpdateStampPath();
            if (File.Exists(stamp))
            {
                try
                {
                    var txt = await File.ReadAllTextAsync(stamp);
                    if (DateTimeOffset.TryParse(txt, out var last) && (DateTimeOffset.UtcNow - last) < TimeSpan.FromDays(1))
                    {
                        return; // already checked within past day
                    }
                }
                catch { }
            }

            var owner = "lextudio";
            var repo = "dotuninstall"; // current repository name
            var client = new GitHubClient(new ProductHeaderValue("dotuninstall"))
            {
                // Set a very small request timeout guard via a CTS when calling below
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Release? latestRelease = null;
            try
            {
                latestRelease = await client.Repository.Release.GetLatest(owner, repo).WaitAsync(cts.Token);
            }
            catch { return; } // ignore errors/timeouts
            var tag = latestRelease?.TagName;
            if (string.IsNullOrWhiteSpace(tag)) return;
            LatestReleaseTag = tag;
            var current = GetCurrentVersion();
            if (TryParseVersion(tag, out var latest) && TryParseVersion(current, out var currentV))
            {
                if (latest > currentV)
                {
                    HasUpdate = true;
                    UpdateMessage = $"A newer release {latest} is available (current {currentV}).";
                }
            }
            // Persist stamp only after a successful request (even if no update available)
            try { await File.WriteAllTextAsync(stamp, DateTimeOffset.UtcNow.ToString("o")); } catch { }
        }
        catch { }
    }

    // Manual update check invoked from Settings page, bypassing daily throttle
    public async Task ForceCheckForUpdatesAsync()
    {
        try
        {
            var stamp = GetUpdateStampPath();
            if (File.Exists(stamp))
            {
                try { File.Delete(stamp); } catch { }
            }
            await CheckForUpdatesAsync();
            if (!HasUpdate)
            {
                UpdateMessage = $"You are running the latest version ({GetCurrentVersion()}).";
            }
        }
        catch { }
    }

    private static string GetUpdateStampPath()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dir = Path.Combine(home, ".dotuninstall");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "last_update_check.txt");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "dotuninstall_last_update_check.txt");
        }
    }

    private static string GetCurrentVersion()
    {
        try
        {
            var asm = typeof(MainViewModel).Assembly;
            var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault();
            return info?.InformationalVersion ?? "0.0";
        }
        catch { return "0.0"; }
    }

    private static bool TryParseVersion(string? text, out NuGetVersion version)
    {
        version = new NuGetVersion(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.StartsWith('v')) text = text[1..];
        if (!NuGetVersion.TryParse(text, out var parsed) || parsed is null)
        {
            return false;
        }
        version = parsed;
        return true;
    }

    private Task UpdateToolVersionAsync() => Task.CompletedTask; // No-op

    private void DetectElevation()
    {
        try
        {
            if (!OperatingSystem.IsMacOS()) return; // Scope detection to macOS per requirement
            var euid = Syscall.geteuid();
            if (euid == 0)
            {
                IsElevated = true;
                OriginalUser = Environment.GetEnvironmentVariable("SUDO_USER") ?? Environment.UserName;
                ShowElevationWarning = true; // Only show if actually elevated
                OnPropertyChanged(nameof(CanPerformUninstalls));
            }
            else
            {
                // Not elevated – offer to restart with privileges
                ShowElevationOffer = true;
                OnPropertyChanged(nameof(CanPerformUninstalls));
            }
        }
        catch
        {
            // Swallow any unexpected errors; elevation detection is advisory only
        }
    }

    [RelayCommand]
    private void DismissElevationWarning()
    {
        ShowElevationWarning = false;
    }

    [RelayCommand]
    private async Task ElevateAsync()
    {
        try
        {
            if (!OperatingSystem.IsMacOS()) return; // Only implemented for macOS right now
            if (IsElevated) return; // Already elevated

            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;

            // Derive bundle executable (prefer launching the actual binary, not using 'open').
            string launchTarget = exe; // default fallback
            try
            {
                var exeDir = Path.GetDirectoryName(exe) ?? string.Empty;
                var contentsDir = Directory.GetParent(exeDir); // .../Contents/MacOS
                var appRoot = contentsDir?.Parent?.FullName;   // .../AppName.app
                if (!string.IsNullOrWhiteSpace(appRoot) && appRoot.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(appRoot))
                {
                    var candidate = Path.Combine(appRoot, "Contents", "MacOS", Path.GetFileName(exe));
                    if (File.Exists(candidate)) launchTarget = candidate;
                }
            }
            catch { }

            // Escape for shell inside AppleScript (we wrap in double quotes).
            string EscapeForShell(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
            // Preserve original command-line arguments (so hosts like 'dotnet' get their args, e.g. 'run')
            var rawArgs = Environment.GetCommandLineArgs();
            string argsPart = string.Empty;
            if (rawArgs != null && rawArgs.Length > 1)
            {
                var quoted = rawArgs.Skip(1).Select(a => $"\"{EscapeForShell(a)}\"");
                argsPart = " " + string.Join(' ', quoted);
            }
            // Build the shell command (one single string) and then escape it for embedding in AppleScript.
            var shellCmd = $"\"{EscapeForShell(launchTarget)}\"{argsPart}";
            // AppleScript string literal needs backslashes and quotes escaped again
            var appleScriptInner = shellCmd.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var elevationPrompt = "DotUninstall needs administrator privileges to relaunch and perform uninstall operations.";
            var promptEscaped = elevationPrompt.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var appleScript = $"do shell script \"{appleScriptInner}\" with administrator privileges with prompt \"{promptEscaped}\"";

            var psi = new ProcessStartInfo
            {
                FileName = "osascript",
                ArgumentList = { "-e", appleScript },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                ErrorMessage = "Elevation failed: could not start osascript.";
                ShowElevationOffer = true;
                return;
            }

            // Hide this non-elevated window while the elevated instance is active.
            var hidden = TrySetCurrentWindowVisible(false);
            if (hidden)
            {
                ShowElevationOffer = false;
                StatusMessage = "Elevated instance launched. This window is hidden until it exits.";
            }

            // Keep parent process alive while elevated process is running (AppleScript blocks on child lifetime).
            await proc.WaitForExitAsync();
            if (proc.HasExited)
            {
                var code = proc.ExitCode;
                if (code != 0)
                {
                    if (hidden)
                    {
                        TrySetCurrentWindowVisible(true);
                    }
                    ErrorMessage = $"Elevation script error (code {code})";
                    ShowElevationOffer = true; // keep offer visible
                    return;
                }

                // Elevated child exited; terminate this hidden parent process.
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            // Surface any failure through status / error messages without crashing.
            ErrorMessage = "Elevation failed: " + ex.Message;
            ShowElevationOffer = true; // keep banner so user can try again
        }
    }

    private static bool TrySetCurrentWindowVisible(bool visible)
    {
        try
        {
            var window = Microsoft.UI.Xaml.Window.Current ?? DotNetUninstall.App.CurrentMainWindow;
            if (window == null)
            {
                TraceVisibility($"TrySetCurrentWindowVisible({visible}) -> no window instance");
                // Even if Uno window lookup fails, macOS app hide can still work.
                var nativeOnly = TrySetVisibilityUsingMacNativeApplication(visible);
                TraceVisibility($"TrySetVisibilityUsingMacNativeApplication({visible}) [no-window-path] => {nativeOnly}");
                return nativeOnly;
            }

            if (TrySetVisibilityUsingNativeWindow(window, visible))
            {
                TraceVisibility($"TrySetVisibilityUsingNativeWindow({visible}) => true");
                if (visible) window.Activate();
                return true;
            }
            TraceVisibility($"TrySetVisibilityUsingNativeWindow({visible}) => false");

            if (TrySetVisibilityUsingCoreWindow(window, visible))
            {
                TraceVisibility($"TrySetVisibilityUsingCoreWindow({visible}) => true");
                if (visible) window.Activate();
                return true;
            }
            TraceVisibility($"TrySetVisibilityUsingCoreWindow({visible}) => false");

            if (TrySetVisibilityUsingAppWindow(window, visible))
            {
                TraceVisibility($"TrySetVisibilityUsingAppWindow({visible}) => true");
                if (visible) window.Activate();
                return true;
            }
            TraceVisibility($"TrySetVisibilityUsingAppWindow({visible}) => false");

            if (TrySetVisibilityUsingMacNativeApplication(visible))
            {
                TraceVisibility($"TrySetVisibilityUsingMacNativeApplication({visible}) => true");
                if (visible) window.Activate();
                return true;
            }
            TraceVisibility($"TrySetVisibilityUsingMacNativeApplication({visible}) => false");

            var windowType = window.GetType();
            // Fallback: direct window Show/Hide methods if exposed on the runtime type.
            var direct = windowType.GetMethod(visible ? "Show" : "Hide", Type.EmptyTypes);
            if (direct != null)
            {
                direct.Invoke(window, null);
                TraceVisibility($"Direct {windowType.FullName}.{(visible ? "Show" : "Hide")}() invoked");
                if (visible) window.Activate();
                return true;
            }
            TraceVisibility($"Direct {windowType.FullName}.{(visible ? "Show" : "Hide")}() missing");
        }
        catch (Exception ex)
        {
            TraceVisibility($"TrySetCurrentWindowVisible({visible}) exception: {ex.GetType().Name}: {ex.Message}");
        }

        TraceVisibility($"TrySetCurrentWindowVisible({visible}) => false (all paths)");
        return false;
    }

    private static bool TrySetVisibilityUsingNativeWindow(Microsoft.UI.Xaml.Window window, bool visible)
    {
        try
        {
            var windowType = window.GetType();
            var nativeWindow = windowType.GetProperty("NativeWindow")?.GetValue(window)
                ?? windowType.GetProperty("NativeWrapper")?.GetValue(window);
            if (nativeWindow == null) return false;

            var nativeType = nativeWindow.GetType();
            if (!visible)
            {
                var hide = nativeType.GetMethod("Hide", Type.EmptyTypes);
                if (hide != null)
                {
                    hide.Invoke(nativeWindow, null);
                    if (!IsWindowVisible(window)) return true;
                }
            }

            var isVisibleProp = nativeType.GetProperty("IsVisible");
            if (isVisibleProp?.CanWrite == true)
            {
                isVisibleProp.SetValue(nativeWindow, visible);
                return true;
            }

            if (visible)
            {
                var show = nativeType.GetMethod("Show", Type.EmptyTypes);
                if (show != null)
                {
                    show.Invoke(nativeWindow, null);
                    return true;
                }

                var activate = nativeType.GetMethod("Activate", Type.EmptyTypes);
                if (activate != null)
                {
                    activate.Invoke(nativeWindow, null);
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static bool TrySetVisibilityUsingCoreWindow(Microsoft.UI.Xaml.Window window, bool visible)
    {
        try
        {
            var windowType = window.GetType();
            var coreWindow = windowType.GetProperty("CoreWindow")?.GetValue(window)
                ?? windowType.GetProperty("CoreWindowSafe")?.GetValue(window);
            if (coreWindow == null) return false;

            var coreType = coreWindow.GetType();
            var visibleProp = coreType.GetProperty("Visible");
            if (visibleProp?.CanWrite == true)
            {
                visibleProp.SetValue(coreWindow, visible);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static bool TrySetVisibilityUsingAppWindow(Microsoft.UI.Xaml.Window window, bool visible)
    {
        try
        {
            var appWindow = window.GetType().GetProperty("AppWindow")?.GetValue(window);
            if (appWindow == null) return false;

            var appWindowType = appWindow.GetType();
            if (visible)
            {
                var showNoArgs = appWindowType.GetMethod("Show", Type.EmptyTypes);
                if (showNoArgs != null)
                {
                    showNoArgs.Invoke(appWindow, null);
                    return true;
                }

                var showWithActivate = appWindowType.GetMethod("Show", new[] { typeof(bool) });
                if (showWithActivate != null)
                {
                    showWithActivate.Invoke(appWindow, new object[] { true });
                    return true;
                }
            }
            else
            {
                var hide = appWindowType.GetMethod("Hide", Type.EmptyTypes);
                if (hide != null)
                {
                    hide.Invoke(appWindow, null);
                    if (!IsWindowVisible(window)) return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static bool IsWindowVisible(Microsoft.UI.Xaml.Window window)
    {
        try
        {
            var visibleProp = window.GetType().GetProperty("Visible");
            if (visibleProp?.PropertyType == typeof(bool))
            {
                var value = visibleProp.GetValue(window);
                if (value is bool b) return b;
            }
        }
        catch { }

        return true;
    }

    private static bool TrySetVisibilityUsingMacNativeApplication(bool visible)
    {
        if (!OperatingSystem.IsMacOS()) return false;

        try
        {
            var nsApplication = objc_getClass("NSApplication");
            if (nsApplication == IntPtr.Zero) return false;

            var sharedApplicationSel = sel_registerName("sharedApplication");
            if (sharedApplicationSel == IntPtr.Zero) return false;

            var app = objc_msgSend_IntPtr(nsApplication, sharedApplicationSel);
            if (app == IntPtr.Zero) return false;

            var setActivationPolicySel = sel_registerName("setActivationPolicy:");
            var activateIgnoringOtherAppsSel = sel_registerName("activateIgnoringOtherApps:");
            var selectorName = visible ? "unhide:" : "hide:";
            var selector = sel_registerName(selectorName);
            if (selector == IntPtr.Zero || setActivationPolicySel == IntPtr.Zero) return false;

            if (visible)
            {
                // Restore app as a regular Dock-visible application before unhiding.
                _ = objc_msgSend_Bool_nint(app, setActivationPolicySel, NSApplicationActivationPolicyRegular);
                objc_msgSend_Void_IntPtr(app, selector, IntPtr.Zero); // unhide:
                if (activateIgnoringOtherAppsSel != IntPtr.Zero)
                {
                    objc_msgSend_Void_Bool(app, activateIgnoringOtherAppsSel, true);
                }
            }
            else
            {
                // Hide first, then remove Dock presence while parent waits in background.
                objc_msgSend_Void_IntPtr(app, selector, IntPtr.Zero); // hide:
                _ = objc_msgSend_Bool_nint(app, setActivationPolicySel, NSApplicationActivationPolicyProhibited);
            }

            return true;
        }
        catch (Exception ex)
        {
            TraceVisibility($"TrySetVisibilityUsingMacNativeApplication({visible}) exception: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private const nint NSApplicationActivationPolicyRegular = 0;
    private const nint NSApplicationActivationPolicyProhibited = 2;

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern IntPtr objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern bool objc_msgSend_Bool_nint(IntPtr receiver, IntPtr selector, nint arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void_Bool(IntPtr receiver, IntPtr selector, bool arg1);

    private static void TraceVisibility(string message)
    {
        try
        {
            var line = $"{DateTimeOffset.UtcNow:O} {message}";
            var logPath = Path.Combine(GetAppDataRootPath(), "visibility-debug.log");
            File.AppendAllText(logPath, line + Environment.NewLine);
        }
        catch { }
    }

    [RelayCommand]
    private void DismissElevationOffer()
    {
        ShowElevationOffer = false;
    }
}
