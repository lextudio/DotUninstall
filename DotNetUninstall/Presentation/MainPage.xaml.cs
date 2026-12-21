using System;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Animation;
using Uno.Extensions.Navigation;
using Windows.Foundation;
using Windows.Graphics;

namespace DotNetUninstall.Presentation;

public sealed partial class MainPage : Page
{
    private readonly DispatcherTimer? _macSystemThemePollTimer;
    private ElementTheme? _lastObservedMacSystemTheme;

    public MainPage()
    {
        this.InitializeComponent();
        this.DataContextChanged += MainPage_DataContextChanged;
        this.Loaded += MainPage_Loaded;
        this.Unloaded += MainPage_Unloaded;

        if (OperatingSystem.IsMacOS())
        {
            _macSystemThemePollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _macSystemThemePollTimer.Tick += (_, _) => ApplyMacSystemThemeIfNeeded();
        }
    }

    private MainViewModel? _vm;

    private void MainPage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= VmOnPropertyChanged;
            _vm.UninstallingChanged -= RefreshUninstallButtons;
            _vm.UninstallFailed -= ShowMessageCenter;
            _vm.AnimateRemoval = null;
        }
        _vm = DataContext as MainViewModel;
        if (_vm != null)
        {
            _vm.PropertyChanged += VmOnPropertyChanged;
            _vm.UninstallingChanged += RefreshUninstallButtons;
            _vm.UninstallFailed += ShowMessageCenter;
            _vm.AnimateRemoval = AnimateRemovalAsync;
            ApplyRequestedTheme();
            if (_vm.RefreshCommand.CanExecute(null))
            {
                _ = _vm.RefreshCommand.ExecuteAsync(null);
            }
        }
        UpdateUninstallButtons();
    }

    private void VmOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsElevated) || e.PropertyName == nameof(MainViewModel.ShowElevationOffer))
        {
            UpdateUninstallButtons();
        }

        if (e.PropertyName == nameof(MainViewModel.RequestedElementTheme))
        {
            ApplyRequestedTheme();
        }

        if (e.PropertyName == nameof(MainViewModel.ShowElevationWarning) && _vm?.ShowElevationWarning == true)
        {
            RevealMessageCenterForWarning();
        }
    }

    // Fuses the page with the native title bar: the window content extends under it and the top
    // row of the page becomes the drag region. The title is centred, so it stays clear of the macOS
    // traffic-light buttons at the left edge.
    private void ExtendIntoTitleBar()
    {
        try
        {
            if (App.CurrentMainWindow is not { } window) return;

            window.ExtendsContentIntoTitleBar = true;
            window.SetTitleBar(TitleBarDragRegion);

            MessageCenterButton.LayoutUpdated -= OnMessageCenterButtonLayoutUpdated;
            MessageCenterButton.LayoutUpdated += OnMessageCenterButtonLayoutUpdated;
            UpdateTitleBarPassthrough();
        }
        catch
        {
            // Title bar integration is cosmetic; the app works with the default title bar.
        }
    }

    private RectInt32 _titleBarPassthrough;

    private void OnMessageCenterButtonLayoutUpdated(object? sender, object e) => UpdateTitleBarPassthrough();

    // Uno always makes the full-width strip of the standard title bar height a caption (drag) region, in
    // addition to the element given to SetTitleBar. The message center button overlaps that strip, so it
    // must be registered as a passthrough region or presses on its upper part drag the window instead.
    private void UpdateTitleBarPassthrough()
    {
        if (App.CurrentMainWindow is not { } window || MessageCenterButton.XamlRoot is not { } root) return;

        // Region rects are in physical pixels relative to the window content.
        var scale = root.RasterizationScale;
        var bounds = MessageCenterButton.TransformToVisual(null).TransformBounds(
            new Rect(0, 0, MessageCenterButton.ActualWidth, MessageCenterButton.ActualHeight));
        var left = (int)Math.Floor(bounds.Left * scale);
        var top = (int)Math.Floor(bounds.Top * scale);
        var rect = new RectInt32(
            left,
            top,
            (int)Math.Ceiling(bounds.Right * scale) - left,
            (int)Math.Ceiling(bounds.Bottom * scale) - top);
        if (rect.Width <= 0 || rect.Height <= 0 || rect.Equals(_titleBarPassthrough)) return;

        InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, [rect]);
        _titleBarPassthrough = rect;
    }

    private bool _warningRevealed;

    // The root-privilege warning used to be an always-visible banner. It now lives in the message
    // center, so open the flyout once per session to keep the safety notice from going unnoticed.
    private void RevealMessageCenterForWarning()
    {
        if (_warningRevealed) return;
        _warningRevealed = true;
        ShowMessageCenter();
    }

    private void ShowMessageCenter()
    {
        void Show()
        {
            try { MessageCenterButton.Flyout?.ShowAt(MessageCenterButton); }
            catch { }
        }

        if (MessageCenterButton.IsLoaded)
        {
            DispatcherQueue.TryEnqueue(Show);
        }
        else
        {
            RoutedEventHandler? handler = null;
            handler = (_, _) =>
            {
                MessageCenterButton.Loaded -= handler;
                DispatcherQueue.TryEnqueue(Show);
            };
            MessageCenterButton.Loaded += handler;
        }
    }

    private void ApplyRequestedTheme()
    {
        if (_vm == null)
        {
            return;
        }

        var requestedTheme = _vm.RequestedElementTheme;
        if (requestedTheme == ElementTheme.Default && OperatingSystem.IsMacOS())
        {
            StartMacSystemThemeSync();
            ApplyMacSystemThemeIfNeeded(force: true);
            return;
        }

        StopMacSystemThemeSync();
        ApplyTheme(this, requestedTheme);

        // Apply at window root too so Shell-level visuals refresh immediately.
        if (DotNetUninstall.App.CurrentMainWindow?.Content is FrameworkElement root && !ReferenceEquals(root, this))
        {
            ApplyTheme(root, requestedTheme);
        }
    }

    private void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        ExtendIntoTitleBar();
        if (_vm?.RequestedElementTheme == ElementTheme.Default && OperatingSystem.IsMacOS())
        {
            StartMacSystemThemeSync();
            ApplyMacSystemThemeIfNeeded(force: true);
        }
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        MessageCenterButton.LayoutUpdated -= OnMessageCenterButtonLayoutUpdated;
        StopMacSystemThemeSync();
    }

    private void StartMacSystemThemeSync()
    {
        if (_macSystemThemePollTimer is null || _macSystemThemePollTimer.IsEnabled)
        {
            return;
        }

        _macSystemThemePollTimer.Start();
    }

    private void StopMacSystemThemeSync()
    {
        if (_macSystemThemePollTimer is null)
        {
            return;
        }

        if (_macSystemThemePollTimer.IsEnabled)
        {
            _macSystemThemePollTimer.Stop();
        }

        _lastObservedMacSystemTheme = null;
    }

    private void ApplyMacSystemThemeIfNeeded(bool force = false)
    {
        if (!OperatingSystem.IsMacOS() || _vm?.RequestedElementTheme != ElementTheme.Default)
        {
            return;
        }

        var currentSystemTheme = DetectMacSystemTheme();
        if (currentSystemTheme is null)
        {
            return;
        }

        var resolvedTheme = currentSystemTheme.Value;
        if (!force && _lastObservedMacSystemTheme == resolvedTheme)
        {
            return;
        }

        _lastObservedMacSystemTheme = resolvedTheme;
        ApplyTheme(this, resolvedTheme);
        if (DotNetUninstall.App.CurrentMainWindow?.Content is FrameworkElement root && !ReferenceEquals(root, this))
        {
            ApplyTheme(root, resolvedTheme);
        }
    }

    private static ElementTheme? DetectMacSystemTheme()
    {
        try
        {
            var psi = new ProcessStartInfo("defaults", "read -g AppleInterfaceStyle")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            var output = proc.StandardOutput.ReadToEnd();
            var error = proc.StandardError.ReadToEnd();
            proc.WaitForExit(600);
            if (proc.ExitCode == 0 && output.Trim().Equals("Dark", StringComparison.OrdinalIgnoreCase))
            {
                return ElementTheme.Dark;
            }

            // In light mode macOS reports missing key via non-zero exit code.
            if (proc.ExitCode != 0 &&
                error.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                return ElementTheme.Light;
            }

            if (proc.ExitCode == 0)
            {
                return ElementTheme.Light;
            }
        }
        catch
        {
            // Ignore detection errors to avoid forcing wrong theme.
        }

        return null;
    }

    private static void ApplyTheme(FrameworkElement element, ElementTheme requestedTheme)
    {
        if (requestedTheme == ElementTheme.Default)
        {
            // System mode: clear local value so Uno can track OS theme changes live.
            element.ClearValue(FrameworkElement.RequestedThemeProperty);
            return;
        }

        element.RequestedTheme = requestedTheme;
    }

    private void UpdateUninstallButtons()
    {
        if (!OperatingSystem.IsMacOS()) return; // Only enforce on macOS
        var root = this; // search visual tree for buttons
        RefreshUninstallButtons();
    }

    private void RefreshUninstallButtons()
    {
        // Traverse visual tree when loaded; for simplicity, walk logical children of Pivot
        if (MainPivot == null) return;
        foreach (var item in MainPivot.Items)
        {
            if (item is PivotItem pi && pi.Content is FrameworkElement fe)
            {
                RefreshInChildren(fe);
            }
        }
    }

    private void RefreshInChildren(FrameworkElement fe)
    {
        if (fe is Button btn && (btn.Tag as string) == "UninstallButton")
        {
            ApplyUninstallEnabled(btn);
        }
        int count = VisualTreeHelper.GetChildrenCount(fe);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(fe, i) is FrameworkElement child)
            {
                RefreshInChildren(child);
            }
        }
    }

    private void Button_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && _vm is not null)
        {
            ApplyUninstallEnabled(b);
        }
    }

    // Decided per entry: a dotnetup row never needs elevation, a platform row does on macOS. Unlike
    // the old "disable only" logic this can also re-enable a button once the app is elevated.
    private void ApplyUninstallEnabled(Button button)
    {
        if (_vm is not null && button.DataContext is DotnetInstallEntry entry)
        {
            button.IsEnabled = _vm.CanUninstallEntry(entry);
            // With no icon text on the button, the tooltip is the label: the elevation hint when that is
            // what blocks it, otherwise the plain action.
            var uninstalling = _vm.IsUninstalling(entry);
            ToolTipService.SetToolTip(button, uninstalling
                ? $"Uninstalling {entry.Version}..."
                : _vm.UninstallElevationHint(entry) ?? $"Uninstall {entry.Version}");

            if (button.Content is Panel content)
            {
                foreach (var child in content.Children)
                {
                    if (child is ProgressRing ring)
                    {
                        ring.IsActive = uninstalling;
                        ring.Visibility = uninstalling ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else
                    {
                        child.Visibility = uninstalling ? Visibility.Collapsed : Visibility.Visible;
                    }
                }
            }
        }
    }

    private static readonly TimeSpan RemovalDuration = TimeSpan.FromMilliseconds(300);

    // Fades and folds the rows (or the whole card when its last row goes), so what is below slides up.
    // The returned action resets the containers, which the lists may reuse for other rows.
    private async Task<Action> AnimateRemovalAsync(
        IReadOnlyCollection<DotnetInstallEntry> entries,
        IReadOnlyCollection<ChannelGroup> groups)
    {
        var targets = new List<FrameworkElement>();
        foreach (var item in MainPivot.Items)
        {
            if (item is PivotItem { Content: FrameworkElement content })
            {
                FindRemovalTargets(content, entries, groups, targets);
            }
        }

        if (targets.Count == 0) return static () => { };

        var storyboard = new Storyboard();
        foreach (var target in targets)
        {
            var height = target.ActualHeight;
            target.MinHeight = 0;
            target.Height = height;
            AddAnimation(target, "Opacity", target.Opacity);
            AddAnimation(target, "Height", height);
        }

        var completed = new TaskCompletionSource();
        storyboard.Completed += (_, _) => completed.TrySetResult();
        storyboard.Begin();
        // The timeout only matters if the animation is never ticked, e.g. for a minimized window.
        await Task.WhenAny(completed.Task, Task.Delay(RemovalDuration * 3));

        return () =>
        {
            storyboard.Stop();
            foreach (var target in targets)
            {
                target.ClearValue(HeightProperty);
                target.ClearValue(MinHeightProperty);
            }
        };

        void AddAnimation(FrameworkElement target, string property, double from)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = 0,
                Duration = new Duration(RemovalDuration),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
    }

    private static void FindRemovalTargets(
        DependencyObject node,
        IReadOnlyCollection<DotnetInstallEntry> entries,
        IReadOnlyCollection<ChannelGroup> groups,
        List<FrameworkElement> targets)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Border { Tag: "ChannelCard", DataContext: ChannelGroup group } card && groups.Contains(group))
            {
                // The card's container includes its margin, so nothing jumps when the card is removed.
                targets.Add(VisualTreeHelper.GetParent(card) as ContentPresenter ?? (FrameworkElement)card);
            }
            else if (child is ListViewItem { Content: DotnetInstallEntry entry } row && entries.Contains(entry))
            {
                if (row.ActualHeight > 0) targets.Add(row);
            }
            else
            {
                FindRemovalTargets(child, entries, groups, targets);
            }
        }
    }

    private void OnOpenReleasePage(object sender, RoutedEventArgs e)
    {
        try
        {
            var tag = _vm?.LatestReleaseTag;
            var url = string.IsNullOrWhiteSpace(tag)
                ? "https://github.com/lextudio/DotUninstall/releases/latest"
                : $"https://github.com/lextudio/DotUninstall/releases/tag/{tag}";
            // Cross-platform open
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("cmd", $"/c start {url}") { CreateNoWindow = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else if (OperatingSystem.IsLinux())
            {
                Process.Start("xdg-open", url);
            }
        }
        catch { }
    }

    /// <summary>
    /// Opens Microsoft's dotnetup installation instructions in the user's browser.
    /// </summary>
    /// <remarks>
    /// Deliberately a link and not an automatic download: fetching and running an install script on
    /// the user's behalf would require consent, provenance checks and signature validation first.
    /// </remarks>
    private void OnOpenDotnetupInstallGuide(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = DotNetUninstall.Dotnetup.DotnetupSource.InstallGuideUrl;
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("cmd", $"/c start {url}") { CreateNoWindow = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else if (OperatingSystem.IsLinux())
            {
                Process.Start("xdg-open", url);
            }
        }
        catch { }
    }

    private void OnOpenChannelDownload(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button b && b.Tag is string url && !string.IsNullOrWhiteSpace(url))
            {
                if (OperatingSystem.IsWindows())
                {
                    Process.Start(new ProcessStartInfo("cmd", $"/c start {url}") { CreateNoWindow = true });
                }
                else if (OperatingSystem.IsMacOS())
                {
                    Process.Start("open", url);
                }
                else if (OperatingSystem.IsLinux())
                {
                    Process.Start("xdg-open", url);
                }
            }
        }
        catch { }
    }

    // The InfoBars in the message center stay open permanently; their visibility is driven by the
    // view model. Letting the control close itself would overwrite the IsOpen binding, so the close
    // button is intercepted and routed to the dismiss command instead.
    private void OnInfoBarClosing(InfoBar sender, InfoBarClosingEventArgs args)
    {
        args.Cancel = true;
        var command = sender.CloseButtonCommand;
        var parameter = sender.CloseButtonCommandParameter;
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    // Turning details on inside a folded channel would show nothing, so open the channel as well.
    private void OnDetailsToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { IsChecked: true } details) return;

        DependencyObject? node = details;
        while (node is not null && node is not Border { Tag: "ChannelCard" })
        {
            node = VisualTreeHelper.GetParent(node);
        }

        if (node is not null && FindGroupToggle(node) is { } groupToggle)
        {
            groupToggle.IsChecked = true;
        }
    }

    private static Microsoft.UI.Xaml.Controls.Primitives.ToggleButton? FindGroupToggle(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Name: "GroupToggle" } toggle) return toggle;
            if (FindGroupToggle(child) is { } found) return found;
        }
        return null;
    }

    // Opens the URL carried in a button's Tag (release notes link on a version row).
    private async void OnOpenUrlFromTag(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { Tag: string url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // Opening a link is best effort.
        }
    }

    private void OnMessageCenterFlyoutOpening(object sender, object e)
    {
        if (sender is Flyout flyout && flyout.Content is FrameworkElement contentRoot)
        {
            contentRoot.DataContext = _vm ?? DataContext;

            // InfoBar text wraps based on available width from its parent container.
            // Keep flyout responsive while preventing overly wide notification rows.
            var availableWidth = this.ActualWidth;
            if (availableWidth > 0)
            {
                var maxWidth = Math.Clamp(availableWidth - 24, 280, 420);
                contentRoot.MinWidth = 280;
                contentRoot.MaxWidth = maxWidth;
            }
        }
    }

}
