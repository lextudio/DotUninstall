using DotNetUninstall.Core.Providers;
using DotNetUninstall.Models;

namespace DotNetUninstall.Core.Tests;

/// <summary>
/// Configurable stand-in for a real installation source so the facade can be exercised
/// without touching the machine.
/// </summary>
internal sealed class FakeSource : IInstallationSource
{
    public FakeSource(string id, SourceAvailability availability = SourceAvailability.Ready)
    {
        Id = id;
        Availability = availability;
    }

    public string Id { get; }

    public string DisplayName => Id;

    public SourceAvailability Availability { get; set; }

    /// <summary>Message the probe reports, to verify it reaches the diagnostic unchanged.</summary>
    public string? ProbeMessage { get; set; }

    public List<DotnetInstallEntry> Items { get; } = [];

    /// <summary>Entry ids passed to <see cref="UninstallAsync"/>.</summary>
    public List<string> Uninstalled { get; } = [];

    public OperationResult UninstallResult { get; set; } = OperationResult.Success();

    public bool ThrowOnProbe { get; set; }

    public bool ThrowOnDiscover { get; set; }

    /// <summary>Extra source ids that also claim ownership, to simulate ambiguous targets.</summary>
    public Func<DotnetInstallEntry, bool>? OwnsOverride { get; set; }

    public int DiscoverCount { get; private set; }

    public Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default)
        => ThrowOnProbe
            ? Task.FromException<SourceProbe>(new InvalidOperationException($"{Id} probe failed"))
            : Task.FromResult(new SourceProbe(Availability, ProbeMessage));

    public Task<SourceInventory> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        DiscoverCount++;
        return ThrowOnDiscover
            ? Task.FromException<SourceInventory>(new InvalidOperationException($"{Id} discover failed"))
            : Task.FromResult(new SourceInventory(Items));
    }

    public bool Owns(DotnetInstallEntry entry)
        => OwnsOverride?.Invoke(entry) ?? string.Equals(entry.Source, Id, StringComparison.OrdinalIgnoreCase);

    public Task<OperationResult> UninstallAsync(
        DotnetInstallEntry entry,
        IProgress<OperationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Uninstalled.Add(entry.Version);
        return Task.FromResult(UninstallResult);
    }

    public static DotnetInstallEntry Entry(
        string source,
        string version,
        string type = "sdk",
        string? installRoot = null) => new(type, type, version, "arm64", true, null)
        {
            Source = source,
            InstallRoot = installRoot,
        };
}
