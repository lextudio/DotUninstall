using DotNetUninstall.Core.Interaction;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls;

namespace DotNetUninstall.Presentation.Services;

/// <summary>
/// Cross-platform <see cref="IUserConfirmation"/> built on a XAML <see cref="ContentDialog"/>.
/// </summary>
/// <remarks>
/// The dialog is attached to the main window's <see cref="XamlRoot"/>, which is what makes it work on
/// every Uno target (Windows, macOS and Linux Skia) instead of only on Windows.
/// <para>
/// This type fails closed: if the dialog cannot be created or shown for any reason, it reports
/// <see cref="UserConfirmationOutcome.Unavailable"/> rather than approving. Prompts are serialized
/// because a XAML ContentDialog may not be shown while another one is open.
/// </para>
/// </remarks>
public sealed class DialogUserConfirmation : IUserConfirmation
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The prompt currently on screen, if any. Read by the Debug automation actions.</summary>
    internal static ContentDialog? Current { get; private set; }

    public async Task<UserConfirmationOutcome> ConfirmAsync(
        UserConfirmationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return UserConfirmationOutcome.Declined;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var xamlRoot = ResolveXamlRoot();
            if (xamlRoot is null)
            {
                // No visual tree to host the dialog: refuse rather than approve.
                return UserConfirmationOutcome.Unavailable;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = request.Title,
                Content = request.Message,
                PrimaryButtonText = request.ApproveText,
                CloseButtonText = request.DeclineText,
                // Closing is the default so an accidental Enter does not destroy anything.
                DefaultButton = ContentDialogButton.Close,
            };

            // Stable identifiers so UI automation can find the dialog and its buttons.
            AutomationProperties.SetAutomationId(dialog, "ConfirmDialog");
            dialog.Loaded += (_, _) =>
            {
                try
                {
                    TagButtons(dialog);
                }
                catch
                {
                    // Cosmetic for automation only; never let it disturb the prompt.
                }
            };

            Current = dialog;
            var result = await dialog.ShowAsync().AsTask(cancellationToken).ConfigureAwait(true);

            return result == ContentDialogResult.Primary
                ? UserConfirmationOutcome.Approved
                : UserConfirmationOutcome.Declined;
        }
        catch
        {
            // Fail closed. A prompt that could not be completed is a refusal, never an approval.
            return UserConfirmationOutcome.Unavailable;
        }
        finally
        {
            Current = null;
            _gate.Release();
        }
    }

    /// <summary>
    /// Gives the template's buttons fixed automation ids: <c>ConfirmPrimaryButton</c> approves,
    /// <c>ConfirmCloseButton</c> declines.
    /// </summary>
    private static void TagButtons(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { Name: "PrimaryButton" } primary)
            {
                AutomationProperties.SetAutomationId(primary, "ConfirmPrimaryButton");
            }
            else if (child is Button { Name: "CloseButton" } close)
            {
                AutomationProperties.SetAutomationId(close, "ConfirmCloseButton");
            }

            TagButtons(child);
        }
    }

    private static XamlRoot? ResolveXamlRoot()
        => (App.CurrentMainWindow?.Content as FrameworkElement)?.XamlRoot;
}
