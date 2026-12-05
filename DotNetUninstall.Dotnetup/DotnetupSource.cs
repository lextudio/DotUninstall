using DotNetUninstall.Core.Providers;
using DotNetUninstall.Models;

namespace DotNetUninstall.Dotnetup;

/// <summary>
/// Read-only installation source backed by the <c>dotnetup</c> command line tool.
/// </summary>
/// <remarks>
/// <para>
/// dotnetup manages user-scoped installs without elevation, so this source never elevates and never
/// touches dotnetup's state files directly — the CLI is the only writer.
/// </para>
/// <para>
/// Absence of dotnetup is an ordinary, expected state: probing reports
/// <see cref="SourceAvailability.NotFound"/> with a message, discovery contributes nothing, and no
/// other source is affected.
/// </para>
/// </remarks>
public sealed class DotnetupSource : IInstallationSource
{
    public const string SourceId = "dotnetup";

    /// <summary>Microsoft's official installation instructions. Never install dotnetup for the user.</summary>
    public const string InstallGuideUrl =
        "https://learn.microsoft.com/en-us/dotnet/core/tools/dotnetup/getting-started";

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly DotnetupExecutableLocator _locator;
    private readonly ICliRunner _runner;
    private readonly string? _workingDirectory;
    private readonly IReadOnlyDictionary<string, string?>? _environmentOverrides;
    private readonly string? _contextDescription;

    private DotnetupExecutableCandidate? _resolved;
    private IReadOnlyList<DotnetupExecutableCandidate> _candidates = [];

    /// <param name="locator">Finds the executable.</param>
    /// <param name="runner">Executes it.</param>
    /// <param name="workingDirectory">
    /// Neutral working directory, so the tool never infers configuration from where the app happened
    /// to be launched.
    /// </param>
    /// <param name="environmentOverrides">
    /// Applied to every invocation. Used to point the tool at the original user's home when the app
    /// itself is running elevated.
    /// </param>
    /// <param name="contextDescription">
    /// Explains an unusual context (such as running elevated) in the message shown when dotnetup is
    /// not found. Without it, "not installed" is indistinguishable from "looked in the wrong place".
    /// </param>
    public DotnetupSource(
        DotnetupExecutableLocator locator,
        ICliRunner runner,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null,
        string? contextDescription = null)
    {
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _workingDirectory = workingDirectory;
        _environmentOverrides = environmentOverrides;
        _contextDescription = contextDescription;
    }

    public string Id => SourceId;

    public string DisplayName => "dotnetup";

    /// <summary>Every dotnetup executable found during the last probe, most authoritative first.</summary>
    public IReadOnlyList<DotnetupExecutableCandidate> Candidates => _candidates;

    public async Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default)
    {
        Resolve();

        if (_resolved is null)
        {
            return SourceProbe.NotFound(DescribeNotFound());
        }

        var version = await _runner
            .RunAsync(new CliInvocation(_resolved.Path, ["--version"], _workingDirectory, _environmentOverrides), ProbeTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (!version.Succeeded)
        {
            return SourceProbe.Broken($"dotnetup at {_resolved.Path} could not be run{FormatDetail(version)}");
        }

        return SourceProbe.Ready(_resolved.Path);
    }

    /// <summary>
    /// Locates the executable if that has not happened yet.
    /// </summary>
    /// <remarks>
    /// Discovery must not depend on <see cref="ProbeAsync"/> having been called first: a source that
    /// silently reports "not installed" because of call ordering would hide every entry it owns.
    /// </remarks>
    private void Resolve()
    {
        if (_resolved is not null)
        {
            return;
        }

        _candidates = _locator.FindAll();
        _resolved = _candidates.FirstOrDefault();
    }

    public async Task<SourceInventory> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        Resolve();

        if (_resolved is null)
        {
            return new SourceInventory([], new SourceDiagnostic(
                SourceId, SourceAvailability.NotFound, DescribeNotFound()));
        }

        var result = await _runner
            .RunAsync(
                new CliInvocation(_resolved.Path, ["list", "--format", "json"], _workingDirectory, _environmentOverrides),
                ReadTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        if (result.TimedOut)
        {
            return new SourceInventory([], new SourceDiagnostic(
                SourceId, SourceAvailability.BrokenOrUntrusted, "dotnetup did not respond in time."));
        }

        if (!result.Succeeded)
        {
            return new SourceInventory([], new SourceDiagnostic(
                SourceId,
                SourceAvailability.BrokenOrUntrusted,
                $"dotnetup list failed{FormatDetail(result)}"));
        }

        if (!JsonObjectExtractor.TryExtract(result.StandardOutput, out var json))
        {
            return new SourceInventory([], new SourceDiagnostic(
                SourceId, SourceAvailability.BrokenOrUntrusted, "dotnetup list did not return JSON."));
        }

        var parsed = DotnetupListParser.Parse(json, _resolved.Path);

        // Several installs of the tool itself would mean the list came from an arbitrary one of them.
        var ambiguity = _candidates.Count > 1
            ? $" {_candidates.Count} dotnetup executables were found; using {_resolved.Path} ({_resolved.Origin})."
            : string.Empty;

        var warning = parsed.Warning is null ? null : parsed.Warning + ambiguity;

        if (warning is null && ambiguity.Length == 0)
        {
            return new SourceInventory(parsed.Items);
        }

        return new SourceInventory(parsed.Items, new SourceDiagnostic(
            SourceId, SourceAvailability.Ready, warning ?? ambiguity.Trim()));
    }

    public bool Owns(DotnetInstallEntry entry)
        => entry is not null && string.Equals(entry.Source, SourceId, StringComparison.OrdinalIgnoreCase);

    public Task<OperationResult> UninstallAsync(
        DotnetInstallEntry entry,
        IProgress<OperationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (entry?.RequirementTarget is null)
        {
            return Task.FromResult(OperationResult.Unavailable(
                "This entry does not carry a dotnetup requirement, so it cannot be removed."));
        }

        if (_environmentOverrides is not null)
        {
            // Running the tool as root against another account's installation would create root-owned
            // files inside it. Reading is fine; changing state is not.
            return Task.FromResult(OperationResult.Unavailable(
                "This app is running with elevated privileges. Restart it as the account that owns " +
                "the dotnetup installation before removing anything."));
        }

        return RemoveRequirementAsync(entry.RequirementTarget, progress, cancellationToken);
    }

    /// <summary>
    /// Builds and runs the removal command for one requirement.
    /// </summary>
    /// <remarks>
    /// The specification string is passed through exactly as it was reported. Deriving it from the
    /// installed version would be wrong: a requirement stored as <c>latest</c> or <c>10.0.1xx</c>
    /// does not match an exact-version command.
    /// </remarks>
    private async Task<OperationResult> RemoveRequirementAsync(
        DotnetupRequirementTarget target,
        IProgress<OperationEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (_resolved is null || !string.Equals(_resolved.Path, target.ExecutablePath, StringComparison.Ordinal))
        {
            return OperationResult.Unavailable(
                "dotnetup changed since this entry was read; refresh before removing it.");
        }

        var arguments = BuildRemovalArguments(target);
        progress?.Report(new OperationEvent($"dotnetup {string.Join(' ', arguments)}"));

        var result = await _runner
            .RunAsync(new CliInvocation(target.ExecutablePath, arguments, _workingDirectory, _environmentOverrides), ReadTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (result.TimedOut)
        {
            return OperationResult.Failure("dotnetup did not respond in time.");
        }

        if (!result.Succeeded)
        {
            return OperationResult.Failure($"dotnetup reported a failure{FormatDetail(result)}");
        }

        return OperationResult.Success();
    }

    /// <summary>
    /// Argument list for removing a requirement, e.g.
    /// <c>sdk uninstall 10.0.1xx --source Explicit --install-path &lt;root&gt; --non-interactive</c>.
    /// </summary>
    internal static IReadOnlyList<string> BuildRemovalArguments(DotnetupRequirementTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var arguments = new List<string> { target.Kind, "uninstall" };

        var specification = DotnetupListParser.FormatRequirement(target.Component, target.Spec);
        arguments.Add(specification);

        if (!string.IsNullOrWhiteSpace(target.SourceKind))
        {
            arguments.Add("--source");
            // Passed through verbatim: dotnetup accepts its documented names (Explicit, GlobalJson).
            arguments.Add(target.SourceKind);
        }

        arguments.Add("--install-path");
        arguments.Add(target.InstallPath);

        // The app has already asked the user; the tool must never wait on a prompt of its own.
        arguments.Add("--non-interactive");

        return arguments;
    }

    /// <summary>
    /// Explains a miss, including where the search looked and any unusual context.
    /// </summary>
    /// <remarks>
    /// "Not installed" and "looked in the wrong place" are indistinguishable without this, which
    /// makes a real problem look like a missing tool.
    /// </remarks>
    private string DescribeNotFound()
    {
        var message = "dotnetup is not installed on this machine.";

        if (_locator.SearchLocations.Count > 0)
        {
            message += $" Searched PATH and: {string.Join(", ", _locator.SearchLocations)}.";
        }

        if (!string.IsNullOrWhiteSpace(_contextDescription))
        {
            message += $" {_contextDescription}";
        }

        message += PlatformNote(OperatingSystem.IsLinux());

        return message;
    }

    /// <summary>
    /// Extra explanation for Linux, where dotnetup is the only installation source this app manages.
    /// </summary>
    /// <remarks>
    /// An empty list would otherwise read as "nothing is installed" when the real situation is that
    /// system-wide .NET is owned by the package manager, which this app does not touch.
    /// </remarks>
    internal static string PlatformNote(bool isLinux)
        => isLinux
            ? " On Linux this app manages dotnetup installs only; .NET installed with a package manager (apt, dnf, snap) is not listed here and should be removed with that package manager."
            : string.Empty;

    private static string FirstLine(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var index = value.IndexOfAny(['\r', '\n']);
        var line = index < 0 ? value : value[..index];
        return line.Trim();
    }

    /// <summary>
    /// Formats an error detail for a message.
    /// </summary>
    /// <remarks>
    /// dotnetup writes its errors to <b>standard output</b>, not standard error (verified against
    /// 0.3.0-preview.1), so stdout has to be consulted as well or every failure reads as blank.
    /// </remarks>
    private static string FormatDetail(CliResult result)
    {
        var detail = FirstLine(result.StandardError);
        if (detail.Length == 0)
        {
            detail = FirstLine(result.StandardOutput);
        }

        return detail.Length > 0 ? $": {detail}" : ".";
    }
}
