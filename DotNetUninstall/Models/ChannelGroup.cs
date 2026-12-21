using System.Collections.ObjectModel;
using System.ComponentModel;
using NuGet.Versioning;

namespace DotNetUninstall.Models;

public sealed class ChannelGroup : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Channel { get; }
    public ObservableCollection<DotnetInstallEntry> Items { get; }
    public string? ReleaseType { get; }    // lts | sts
    public string? SupportPhase { get; }   // active | maintenance | eol | preview | go-live
    public DateTime? EolDate { get; }
    public string? EolDisplay => EolDate.HasValue ? $"End of life {EolDate:yyyy-MM-dd}" : null;
    public string? EolBadge => EolDate.HasValue ? $"EOL:{EolDate:yyyy-MM-dd}" : null;
    public string? EolDateValue => EolDate.HasValue ? EolDate.Value.ToString("yyyy-MM-dd") : null; // For two-segment badge (label|value)
    public string LifecycleState { get; }  // eol | expiring | supported
    public bool IsExpiringSoon => LifecycleState == "expiring";
    public bool IsEol => LifecycleState == "eol";
    // MAUI-specific lifecycle (scraped separately)
    public DateTime? MauiEolDate { get; }
    public string? MauiEolBadge => MauiEolDate.HasValue ? $"MAUI EOL:{MauiEolDate:yyyy-MM-dd}" : null;
    public string? MauiEolDateValue => MauiEolDate.HasValue ? MauiEolDate.Value.ToString("yyyy-MM-dd") : null;
    public string? MauiEolInfoUrl => MauiEolDate.HasValue ? "https://dotnet.microsoft.com/platform/support/policy/maui" : null;
    public string? LatestSdkVersion { get; }
    public string? LatestRuntimeVersion { get; }
    public string? LatestSecuritySdkVersion { get; }
    public string? LatestSecurityRuntimeVersion { get; }
    // Security update presence no longer surfaced as separate badge; we track only if latest relevant is security.
    public bool HasSecurityUpdate => false; // retained for backwards compatibility (always false now)
    public bool IsLatestSecuritySdkInstalled => IsInstalled("sdk", LatestSecuritySdkVersion);
    public bool IsLatestSecurityRuntimeInstalled => IsInstalled("runtime", LatestSecurityRuntimeVersion);
    public bool IsLatestSdkInstalled => IsInstalled("sdk", LatestSdkVersion);
    public bool IsLatestRuntimeInstalled => IsInstalled("runtime", LatestRuntimeVersion);
    public bool IsSdkGroup { get; }
    public string ChannelDownloadUrl { get; }
    // Relevant (tab-specific) latest version properties
    public string? LatestRelevantVersion => IsSdkGroup ? LatestSdkVersion : LatestRuntimeVersion;
    // Relevant latest security version (SDK vs Runtime depending on tab)
    public string? LatestSecurityRelevantVersion => IsSdkGroup ? LatestSecuritySdkVersion : LatestSecurityRuntimeVersion;
    public bool IsLatestRelevantInstalled => IsSdkGroup ? IsLatestSdkInstalled : IsLatestRuntimeInstalled;
    public bool ShowLatestRelevantMissing => !string.IsNullOrWhiteSpace(LatestRelevantVersion) && !IsLatestRelevantInstalled;
    public string? LatestRelevantLabel => LatestRelevantVersion is null ? null : $"latest:{LatestRelevantVersion}";
    public string? SecurityUpdateTooltip => null; // deprecated
    // Indicates whether the latest relevant (SDK or Runtime) version is itself a security release
    public bool LatestRelevantIsSecurity { get; }
    // Distinguish missing latest into security vs normal for styling
    public bool ShowLatestRelevantMissingSecurity => ShowLatestRelevantMissing && LatestRelevantIsSecurity;
    public bool ShowLatestRelevantMissingNormal => ShowLatestRelevantMissing && !LatestRelevantIsSecurity;

    // Documentation links
    public string? ReleaseTypeInfoUrl => ReleaseType is null ? null : "https://learn.microsoft.com/lifecycle/faq/dotnet-core";
    public string? SupportPhaseInfoUrl => SupportPhase is null ? null : "https://dotnet.microsoft.com/platform/support/policy/dotnet-core";
    public string? EolInfoUrl => EolDate.HasValue ? "https://learn.microsoft.com/lifecycle/products/microsoft-net-and-net-core" : null;

    // Backwards-compat (not used in UI after refinement)
    public bool ShowLatestMissing => ShowLatestRelevantMissing;

    public ChannelGroup(
        string channel,
        IEnumerable<DotnetInstallEntry> items,
        string? releaseType,
        string? supportPhase,
        DateTime? eolDate,
        DateTime? mauiEolDate,
        string? latestSdkVersion,
        string? latestRuntimeVersion,
        string? latestSecuritySdkVersion,
        string? latestSecurityRuntimeVersion,
        bool isSdkGroup,
        bool latestRelevantIsSecurity)
    {
        Channel = string.IsNullOrWhiteSpace(channel) ? "Other" : channel;

        // Order items by semantic version descending (stable > prerelease when equal core, higher patch first)
        var ordered = items
            .Select(i =>
            {
                NuGetVersion? v = NuGetVersion.TryParse(i.Version, out var parsed) ? parsed : null;
                return (entry: i, version: v);
            })
            // Ascending semantic version order (older first, newest last); unparsable go last
            .OrderBy(t => t.version, new NuGetVersionDescComparer())
            .ThenBy(t => t.entry.Version, StringComparer.OrdinalIgnoreCase) // stable deterministic secondary
            .Select(t => t.entry);

        Items = new ObservableCollection<DotnetInstallEntry>(ordered);
        ReleaseType = releaseType;
        SupportPhase = supportPhase;
        EolDate = eolDate;
        MauiEolDate = mauiEolDate;
        LatestSdkVersion = latestSdkVersion;
        LatestRuntimeVersion = latestRuntimeVersion;
        LatestSecuritySdkVersion = latestSecuritySdkVersion;
        LatestSecurityRuntimeVersion = latestSecurityRuntimeVersion;
        IsSdkGroup = isSdkGroup;
        ChannelDownloadUrl = $"https://dotnet.microsoft.com/download/dotnet/{Channel}"; // Generic channel landing page
        LifecycleState = ComputeLifecycleState();
        LatestRelevantIsSecurity = latestRelevantIsSecurity;

        // Rows are removed in place after an uninstall; refresh what the card header derives from them.
        Items.CollectionChanged += (_, _) =>
        {
            foreach (var name in ItemDependentProperties)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        };
    }

    private static readonly string[] ItemDependentProperties =
    [
        nameof(InstalledCountText),
        nameof(UnpatchedCount),
        nameof(AttentionText),
        nameof(IsLatestRelevantInstalled),
        nameof(ShowLatestRelevantMissing),
        nameof(ShowLatestRelevantMissingSecurity),
        nameof(ShowLatestRelevantMissingNormal),
    ];

    // Simple string match against the versions listed in this channel.
    private bool IsInstalled(string type, string? version)
        => !string.IsNullOrWhiteSpace(version)
            && Items.Any(i => i.Type == type && string.Equals(i.Version, version, StringComparison.OrdinalIgnoreCase));

    private sealed class NuGetVersionDescComparer : IComparer<NuGetVersion?>
    {
        public int Compare(NuGetVersion? x, NuGetVersion? y)
        {
            if (x is null && y is null) return 0;
            if (x is null) return 1;  // null/unparsable versions last
            if (y is null) return -1;
            return y.CompareTo(x);    // natural descending
        }
    }

    /// <summary>"LTS · supported until 2028-11-14" style line for the collapsed-friendly header.</summary>
    public string StatusSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ReleaseType)) parts.Add(ReleaseType.ToUpperInvariant());
            if (EolDate.HasValue)
            {
                parts.Add(IsEol ? $"ended {EolDate:yyyy-MM-dd}" : $"supported until {EolDate:yyyy-MM-dd}");
            }
            else if (!string.IsNullOrWhiteSpace(SupportPhase))
            {
                parts.Add(SupportPhase);
            }
            return string.Join(" · ", parts);
        }
    }

    public string InstalledCountText => $"{Items.Count} installed";

    public int UnpatchedCount => Items.Count(i => i.UnpatchedNote is not null);

    /// <summary>What needs attention in this channel, shown even while it is collapsed; null if nothing.</summary>
    public string? AttentionText
        => IsEol ? "end of support" : UnpatchedCount > 0 ? $"{UnpatchedCount} unpatched" : null;

    /// <summary>Channels with something to act on open by default; the rest start folded.</summary>
    public bool InitiallyExpanded => IsEol || UnpatchedCount > 0 || ShowLatestRelevantMissingSecurity;

    /// <summary>Everything the compact header no longer spells out, for the header's tooltip.</summary>
    public string DetailTooltip
    {
        get
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(ReleaseType)) lines.Add($"Release type: {ReleaseType.ToUpperInvariant()}");
            if (!string.IsNullOrWhiteSpace(SupportPhase)) lines.Add($"Support phase: {SupportPhase}");
            if (EolDisplay is not null) lines.Add(EolDisplay);
            if (MauiEolDate.HasValue) lines.Add($"MAUI end of life {MauiEolDate:yyyy-MM-dd}");
            return string.Join('\n', lines);
        }
    }

    private string ComputeLifecycleState()
    {
        var today = DateTime.UtcNow.Date;
        if (SupportPhase == "eol" || (EolDate.HasValue && EolDate.Value < today)) return "eol";
        if (EolDate.HasValue)
        {
            var days = (EolDate.Value - today).TotalDays;
            if (days <= 90) return "expiring"; // threshold window
        }
        return "supported";
    }
}
