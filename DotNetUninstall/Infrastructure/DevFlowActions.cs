#if DEBUG
using Microsoft.Maui.DevFlow.Agent.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using DotNetUninstall.Presentation.Services;

namespace DotNetUninstall.Infrastructure;

/// <summary>
/// Debug-only DevFlow actions for the uninstall confirmation prompt. DevFlow cannot see XAML popups,
/// so automation answers the prompt through the app itself. Not compiled into Release builds.
/// </summary>
public static class DevFlowActions
{
    [DevFlowAction("confirm.status", Description = "Whether the confirmation prompt is open, with its title and message.")]
    public static string Status()
        => OnUiThread(() =>
        {
            var dialog = DialogUserConfirmation.Current;
            return dialog is null
                ? "{\"open\":false}"
                : System.Text.Json.JsonSerializer.Serialize(new { open = true, title = dialog.Title?.ToString(), message = dialog.Content?.ToString() });
        });

    [DevFlowAction("confirm.accept", Description = "Approve the open confirmation prompt (presses its primary button).")]
    public static string Accept()
        => OnUiThread(() =>
        {
            var dialog = DialogUserConfirmation.Current;
            if (dialog is null) return "{\"accepted\":false,\"reason\":\"no prompt open\"}";
            var primary = FindButton(dialog, "PrimaryButton");
            if (primary is null) return "{\"accepted\":false,\"reason\":\"primary button not found\"}";
            (new ButtonAutomationPeer(primary).GetPattern(PatternInterface.Invoke) as IInvokeProvider)?.Invoke();
            return "{\"accepted\":true}";
        });

    [DevFlowAction("confirm.decline", Description = "Decline the open confirmation prompt.")]
    public static string Decline()
        => OnUiThread(() =>
        {
            var dialog = DialogUserConfirmation.Current;
            if (dialog is null) return "{\"declined\":false,\"reason\":\"no prompt open\"}";
            dialog.Hide();
            return "{\"declined\":true}";
        });

    [DevFlowAction("uninstall.start", Description = "Run the Uninstall command for the entry with this exact version, as the Uninstall button would (the confirmation prompt then opens).")]
    public static string StartUninstall(string version)
        => OnUiThread(() =>
        {
            if (FindViewModel(App.CurrentMainWindow?.Content as DependencyObject) is not { } vm)
                return "{\"started\":false,\"reason\":\"view model not found\"}";

            var entry = vm.SdkItems.Concat(vm.RuntimeItems).FirstOrDefault(e => e.Version == version);
            if (entry is null) return "{\"started\":false,\"reason\":\"no entry with that version\"}";
            if (!vm.CanUninstallEntry(entry)) return "{\"started\":false,\"reason\":\"entry cannot be uninstalled\"}";

            vm.UninstallCommand.Execute(entry);
            return "{\"started\":true}";
        });

    [DevFlowAction("messages.status", Description = "The texts shown in the open message center flyout, and the badge count.")]
    public static string MessagesStatus()
        => OnUiThread(() =>
        {
            var root = App.CurrentMainWindow?.Content;
            var popups = root?.XamlRoot is { } xamlRoot ? VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot) : [];
            var texts = new List<string>();
            foreach (var popup in popups)
            {
                if (popup.Child is { } child) CollectVisibleText(child, texts);
            }

            return System.Text.Json.JsonSerializer.Serialize(new { active = FindViewModel(root)?.ActiveBannerCount, openPopups = popups.Count, texts });
        });

    private static void CollectVisibleText(DependencyObject node, List<string> texts)
    {
        if (node is UIElement { Visibility: Visibility.Collapsed }) return;
        if (node is TextBlock { Text.Length: > 0 } text) texts.Add(text.Text);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            CollectVisibleText(VisualTreeHelper.GetChild(node, i), texts);
        }
    }

    private static MainViewModel? FindViewModel(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is FrameworkElement { DataContext: MainViewModel vm }) return vm;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindViewModel(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        }

        return null;
    }

    private static Button? FindButton(DependencyObject root, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button && button.Name == name) return button;
            if (FindButton(child, name) is { } found) return found;
        }

        return null;
    }

    private static string OnUiThread(Func<string> work)
    {
        var window = App.CurrentMainWindow;
        if (window is null) return "{\"error\":\"window not available\"}";

        var result = "{\"error\":\"UI dispatcher timeout\"}";
        using var done = new ManualResetEventSlim();
        window.DispatcherQueue.TryEnqueue(() =>
        {
            try { result = work(); }
            catch (Exception ex) { result = System.Text.Json.JsonSerializer.Serialize(new { error = ex.Message }); }
            finally { done.Set(); }
        });
        done.Wait(TimeSpan.FromSeconds(5));
        return result;
    }
}
#endif
