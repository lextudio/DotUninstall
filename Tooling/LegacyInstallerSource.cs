using DotNetUninstall.Core.Providers;
using DotNetUninstall.Models;

namespace DotNetUninstall.Tooling;

/// <summary>
/// Adapts the vendored <see cref="BundleListing"/> implementation (Microsoft's cli-lab uninstall
/// logic for Windows and macOS) to the <see cref="IInstallationSource"/> contract.
/// </summary>
/// <remarks>
/// This is a pure adapter: it adds no behaviour of its own, so the existing platform uninstall
/// semantics are preserved exactly. It exists so the UI can treat "system installs" as one source
/// among several instead of calling static methods directly.
/// </remarks>
public sealed class LegacyInstallerSource : IInstallationSource
{
    /// <summary>Stable id used to tag entries that come from platform installers.</summary>
    public const string SourceId = "system";

    public string Id => SourceId;

    public string DisplayName => "System install";

    /// <summary>Supply <c>macPreserveVsSdks</c> to mirror the legacy "preserve Visual Studio SDKs" toggle.</summary>
    public bool MacPreserveVsSdks { get; init; }

    public Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default)
    {
        // Supported on Windows (registry) and macOS (file system); elsewhere it yields nothing.
        var supported = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        return Task.FromResult(supported
            ? SourceProbe.Ready()
            : SourceProbe.NotFound("System installs are only enumerated on Windows and macOS."));
    }

    public Task<SourceInventory> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var entries = BundleListing.List(MacPreserveVsSdks).Select(Map).ToList();
        return Task.FromResult(new SourceInventory(entries));
    }

    public bool Owns(DotnetInstallEntry entry)
        => entry is not null && string.Equals(entry.Source, SourceId, StringComparison.OrdinalIgnoreCase);

    public Task<OperationResult> UninstallAsync(
        DotnetInstallEntry entry,
        IProgress<OperationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (entry is null)
        {
            return Task.FromResult(OperationResult.Unavailable("No entry supplied."));
        }

        if (!string.IsNullOrWhiteSpace(entry.UninstallCommand))
        {
            progress?.Report(new OperationEvent($"Uninstalling {entry.Type} {entry.Version}..."));
        }

        // Field mapping intentionally mirrors the previous in-view-model reconstruction so that the
        // platform behaviour is byte-for-byte what it was before this adapter was introduced.
        var bundle = new BundleInfoEntry(
            entry.Type,
            entry.Version,
            entry.Architecture,
            entry.CanUninstall,
            entry.Reason,
            entry.DisplayName ?? entry.Version,
            entry.UninstallCommand ?? string.Empty);

        var (success, error) = BundleListing.Uninstall(bundle);

        return Task.FromResult(success
            ? OperationResult.Success()
            : OperationResult.Failure(error ?? "Uninstall failed."));
    }

    private static DotnetInstallEntry Map(BundleInfoEntry bundle) => new(
        bundle.Type,
        bundle.Type,
        bundle.Version,
        bundle.Architecture,
        bundle.CanUninstall,
        bundle.Reason)
    {
        Source = SourceId,
        UninstallCommand = bundle.UninstallCommand,
        DisplayName = bundle.DisplayName,
        SubType = bundle.SubType,
    };
}
