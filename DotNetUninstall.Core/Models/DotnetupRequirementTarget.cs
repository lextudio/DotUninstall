namespace DotNetUninstall.Models;

/// <summary>
/// The minimum information needed to remove a user-scoped toolchain manager's install requirement.
/// </summary>
/// <remarks>
/// Every value is copied verbatim from what the tool reported during discovery. Nothing here is
/// inferred or normalized: a requirement is addressed by the exact specification string that was
/// stored, never by the version it happens to resolve to.
/// </remarks>
/// <param name="ExecutablePath">Absolute path to the executable that owns the requirement.</param>
/// <param name="Kind">Component kind as the tool names it, e.g. <c>sdk</c> or <c>runtime</c>.</param>
/// <param name="Spec">Raw specification string, e.g. <c>latest</c>, <c>10.0.1xx</c>, <c>10.0</c>.</param>
/// <param name="Component">
/// Runtime flavor when the tool reports it separately from the specification
/// (<c>runtime</c>, <c>aspnetcore</c>, <c>windowsdesktop</c>). Null for SDKs.
/// </param>
/// <param name="SourceKind">How the requirement was created, e.g. <c>Explicit</c> or <c>GlobalJson</c>.</param>
/// <param name="InstallPath">Installation root the requirement belongs to.</param>
/// <param name="SourcePath">
/// The <c>global.json</c> the requirement was derived from, when the source is <c>GlobalJson</c>.
/// Removing the requirement does not delete this file.
/// </param>
public sealed record DotnetupRequirementTarget(
    string ExecutablePath,
    string Kind,
    string Spec,
    string? Component,
    string? SourceKind,
    string InstallPath,
    string? SourcePath = null);
