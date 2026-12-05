using DotNetUninstall.Models;

namespace DotNetUninstall.Core.Providers;

/// <summary>
/// Whether an <see cref="IInstallationSource"/> can be used on this machine right now.
/// </summary>
public enum SourceAvailability
{
    /// <summary>The source is present and its data can be trusted for read-only discovery.</summary>
    Ready,

    /// <summary>Nothing provides this source on this machine (e.g. the tool is not installed).</summary>
    NotFound,

    /// <summary>The source exists but is too old/new for the features we rely on.</summary>
    VersionUnsupported,

    /// <summary>The source exists but its state or output cannot be trusted.</summary>
    BrokenOrUntrusted
}

/// <summary>Explains why a source contributed nothing. Never used to block other sources.</summary>
public sealed record SourceDiagnostic(string SourceId, SourceAvailability Availability, string Message);

/// <summary>
/// Result of probing a source: whether it is usable, and — when it is not — a message that can be
/// shown to the user verbatim.
/// </summary>
/// <param name="Availability">Usability of the source.</param>
/// <param name="Message">User-facing explanation. Null when <see cref="SourceAvailability.Ready"/>.</param>
/// <param name="ExecutablePath">Resolved executable, when the source is CLI-backed.</param>
public sealed record SourceProbe(
    SourceAvailability Availability,
    string? Message = null,
    string? ExecutablePath = null)
{
    public bool IsReady => Availability == SourceAvailability.Ready;

    public static SourceProbe Ready(string? executablePath = null)
        => new(SourceAvailability.Ready, null, executablePath);

    public static SourceProbe NotFound(string message)
        => new(SourceAvailability.NotFound, message);

    public static SourceProbe VersionUnsupported(string message)
        => new(SourceAvailability.VersionUnsupported, message);

    public static SourceProbe Broken(string message)
        => new(SourceAvailability.BrokenOrUntrusted, message);
}

/// <summary>Result of a single read-only discovery pass for one source.</summary>
public sealed record SourceInventory(
    IReadOnlyList<DotnetInstallEntry> Items,
    SourceDiagnostic? Diagnostic = null);

/// <summary>Terminal state of a write operation.</summary>
public enum OperationOutcome
{
    Succeeded,

    /// <summary>The source attempted the operation and it failed.</summary>
    Failed,

    /// <summary>The user declined, or no confirmation could be obtained.</summary>
    Declined,

    /// <summary>No source was willing or able to perform the operation.</summary>
    Unavailable
}

/// <summary>Outcome of a single write operation, reported as data rather than via exceptions.</summary>
public sealed record OperationResult(OperationOutcome Outcome, string? Message)
{
    public bool Succeeded => Outcome == OperationOutcome.Succeeded;

    public static OperationResult Success() => new(OperationOutcome.Succeeded, null);

    public static OperationResult Failure(string message) => new(OperationOutcome.Failed, message);

    public static OperationResult Declined(string message) => new(OperationOutcome.Declined, message);

    public static OperationResult Unavailable(string message) => new(OperationOutcome.Unavailable, message);
}

/// <summary>Optional progress signal emitted while a write operation runs.</summary>
public sealed record OperationEvent(string Message);

/// <summary>
/// One installable/manageable origin of .NET SDKs and runtimes, such as the platform installer
/// registry or a user-scoped toolchain manager.
/// </summary>
/// <remarks>
/// Sources are the single authority for the entries they own. A source must never report entries it
/// cannot vouch for, and must never claim ownership of an entry that belongs to another source.
/// Read-only operations must not write to disk or require elevation.
/// </remarks>
public interface IInstallationSource
{
    /// <summary>Stable identifier used to tag entries, e.g. <c>system</c>.</summary>
    string Id { get; }

    /// <summary>Localizable display name shown to users.</summary>
    string DisplayName { get; }

    /// <summary>Cheap, side-effect-free check for whether this source is usable.</summary>
    Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the current inventory. Must be repeatable and must not mutate disk state.</summary>
    Task<SourceInventory> DiscoverAsync(CancellationToken cancellationToken = default);

    /// <summary>True when this source is the authoritative writer for <paramref name="entry"/>.</summary>
    bool Owns(DotnetInstallEntry entry);

    /// <summary>Performs the uninstall. Callers must already have obtained explicit user approval.</summary>
    Task<OperationResult> UninstallAsync(
        DotnetInstallEntry entry,
        IProgress<OperationEvent>? progress = null,
        CancellationToken cancellationToken = default);
}
