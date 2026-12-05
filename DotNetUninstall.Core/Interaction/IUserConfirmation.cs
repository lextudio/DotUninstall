namespace DotNetUninstall.Core.Interaction;

/// <summary>
/// Outcome of a user confirmation prompt.
/// </summary>
public enum UserConfirmationOutcome
{
    /// <summary>The user explicitly approved the operation.</summary>
    Approved,

    /// <summary>The user declined, dismissed, or cancelled the prompt.</summary>
    Declined,

    /// <summary>
    /// No prompt could be presented (no window, unsupported platform, dialog failure).
    /// Callers <b>must</b> treat this as a refusal.
    /// </summary>
    Unavailable
}

/// <summary>
/// Asks the user to confirm a destructive operation before it is executed.
/// </summary>
/// <remarks>
/// This contract exists so that the decision layer (view models / application services) never has to
/// construct platform dialogs itself, and so that "could not ask" is never conflated with "user said yes".
/// <para>
/// Implementations <b>must never approve by default</b>. When a prompt cannot be displayed they must
/// return <see cref="UserConfirmationOutcome.Unavailable"/> so that callers fail closed.
/// </para>
/// </remarks>
public interface IUserConfirmation
{
    /// <summary>Presents the prompt and waits for the user's answer.</summary>
    Task<UserConfirmationOutcome> ConfirmAsync(
        UserConfirmationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Content of a confirmation prompt. All strings are caller-supplied and localizable.</summary>
/// <param name="Title">Dialog title, e.g. <c>Confirm Uninstall</c>.</param>
/// <param name="Message">Body text. May contain line breaks for multi-line impact summaries.</param>
/// <param name="ApproveText">Label of the destructive/primary action.</param>
/// <param name="DeclineText">Label of the safe/cancel action. This is the default button.</param>
public sealed record UserConfirmationRequest(
    string Title,
    string Message,
    string ApproveText,
    string DeclineText);
