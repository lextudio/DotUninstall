using DotNetUninstall.Core.Providers;
using DotNetUninstall.Models;
using NUnit.Framework;

namespace DotNetUninstall.Core.Tests;

/// <summary>
/// Guards the two promises the inventory facade makes: one source failing never hides another
/// source, and an uninstall is only ever performed by the single owner of an entry.
/// </summary>
[TestFixture]
public class InventoryServiceTests
{
    // ---- discovery ---------------------------------------------------------------------------

    [Test]
    public async Task UnavailableSource_ContributesNothing_AndIsReported()
    {
        var missing = new FakeSource("dotnetup", SourceAvailability.NotFound)
        {
            Items = { FakeSource.Entry("dotnetup", "10.0.100") },
        };
        var system = new FakeSource("system") { Items = { FakeSource.Entry("system", "9.0.100") } };

        var snapshot = await new InventoryService([system, missing]).GetAsync();

        Assert.That(snapshot.Items.Select(i => i.Version), Is.EqualTo(new[] { "9.0.100" }),
            "an unavailable source must not hide the entries of other sources");
        Assert.That(snapshot.Diagnostics, Has.Count.EqualTo(1));
        Assert.That(snapshot.Diagnostics[0].SourceId, Is.EqualTo("dotnetup"));
        Assert.That(snapshot.Diagnostics[0].Availability, Is.EqualTo(SourceAvailability.NotFound));
        Assert.That(missing.DiscoverCount, Is.Zero, "an unavailable source must not be scanned");
    }

    [Test]
    public async Task ProbeMessageIsSurfacedVerbatim()
    {
        var missing = new FakeSource("dotnetup", SourceAvailability.NotFound)
        {
            ProbeMessage = "dotnetup is not installed on this machine.",
        };

        var snapshot = await new InventoryService([missing]).GetAsync();

        Assert.That(snapshot.Diagnostics.Single().Message,
            Is.EqualTo("dotnetup is not installed on this machine."),
            "the source's own explanation must reach the UI unchanged");
    }

    [Test]
    public async Task ThrowingSource_DoesNotBreakOtherSources()
    {
        var broken = new FakeSource("dotnetup") { ThrowOnDiscover = true };
        var system = new FakeSource("system") { Items = { FakeSource.Entry("system", "9.0.100") } };

        var snapshot = await new InventoryService([broken, system]).GetAsync();

        Assert.That(snapshot.Items.Select(i => i.Version), Is.EqualTo(new[] { "9.0.100" }));
        Assert.That(snapshot.Diagnostics.Single().Availability,
            Is.EqualTo(SourceAvailability.BrokenOrUntrusted));
    }

    [Test]
    public void CanceledDiscovery_IsNotReportedAsABrokenSource()
    {
        var source = new FakeSource("dotnetup") { Items = { FakeSource.Entry("dotnetup", "9.0.100") } };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await new InventoryService([source]).GetAsync(cts.Token));
    }

    [Test]
    public async Task SameVersionFromTwoSources_IsNotMerged()
    {
        var system = new FakeSource("system") { Items = { FakeSource.Entry("system", "8.0.400") } };
        var dotnetup = new FakeSource("dotnetup") { Items = { FakeSource.Entry("dotnetup", "8.0.400") } };

        var snapshot = await new InventoryService([system, dotnetup]).GetAsync();

        Assert.That(snapshot.Items, Has.Count.EqualTo(2),
            "the same version installed by two sources must stay as two distinct rows");
        Assert.That(snapshot.Items.Select(i => i.Source), Is.EqualTo(new[] { "system", "dotnetup" }));
    }

    [Test]
    public async Task DuplicateEntriesWithinOneSource_AreDeduplicated()
    {
        var source = new FakeSource("system")
        {
            Items = { FakeSource.Entry("system", "8.0.400"), FakeSource.Entry("system", "8.0.400") },
        };

        var snapshot = await new InventoryService([source]).GetAsync();

        Assert.That(snapshot.Items, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RegistrationOrderIsPreserved()
    {
        var first = new FakeSource("a") { Items = { FakeSource.Entry("a", "1.0.0") } };
        var second = new FakeSource("b") { Items = { FakeSource.Entry("b", "2.0.0") } };

        var snapshot = await new InventoryService([first, second]).GetAsync();

        Assert.That(snapshot.Items.Select(i => i.Source), Is.EqualTo(new[] { "a", "b" }));
    }

    // ---- ownership routing --------------------------------------------------------------------

    [Test]
    public async Task Uninstall_RoutesToTheOwningSource()
    {
        var system = new FakeSource("system");
        var dotnetup = new FakeSource("dotnetup");
        var service = new InventoryService([system, dotnetup]);

        var result = await service.UninstallAsync(FakeSource.Entry("dotnetup", "10.0.100"));

        Assert.That(result.Succeeded, Is.True);
        Assert.That(dotnetup.Uninstalled, Is.EqualTo(new[] { "10.0.100" }));
        Assert.That(system.Uninstalled, Is.Empty, "a non-owner must never receive the operation");
    }

    [Test]
    public async Task Uninstall_WithNoOwner_IsUnavailable_AndExecutesNothing()
    {
        var system = new FakeSource("system");
        var service = new InventoryService([system]);

        var result = await service.UninstallAsync(FakeSource.Entry("unknown", "1.0.0"));

        Assert.That(result.Outcome, Is.EqualTo(OperationOutcome.Unavailable));
        Assert.That(system.Uninstalled, Is.Empty);
    }

    [Test]
    public async Task Uninstall_WithTwoClaimants_FailsClosed()
    {
        var a = new FakeSource("a") { OwnsOverride = _ => true };
        var b = new FakeSource("b") { OwnsOverride = _ => true };
        var service = new InventoryService([a, b]);

        var result = await service.UninstallAsync(FakeSource.Entry("a", "1.0.0"));

        Assert.That(result.Outcome, Is.EqualTo(OperationOutcome.Unavailable));
        Assert.That(result.Message, Does.Contain("a").And.Contain("b"));
        Assert.That(a.Uninstalled, Is.Empty, "an ambiguous target must not be deleted by anyone");
        Assert.That(b.Uninstalled, Is.Empty);
    }

    [Test]
    public async Task Uninstall_PropagatesSourceFailure()
    {
        var source = new FakeSource("system")
        {
            UninstallResult = OperationResult.Failure("uninstaller exited with code 1"),
        };
        var service = new InventoryService([source]);

        var result = await service.UninstallAsync(FakeSource.Entry("system", "1.0.0"));

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Message, Is.EqualTo("uninstaller exited with code 1"));
    }

    [Test]
    public async Task Uninstall_ReportsFailureInsteadOfThrowing()
    {
        var source = new ThrowingSource();
        var service = new InventoryService([source]);

        var result = await service.UninstallAsync(FakeSource.Entry("boom", "1.0.0"));

        Assert.That(result.Succeeded, Is.False);
    }

    private sealed class ThrowingSource : IInstallationSource
    {
        public string Id => "boom";

        public string DisplayName => "boom";

        public Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(SourceProbe.Ready());

        public Task<SourceInventory> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SourceInventory([]));

        public bool Owns(DotnetInstallEntry entry) => true;

        public Task<OperationResult> UninstallAsync(
            DotnetInstallEntry entry,
            IProgress<OperationEvent>? progress = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("source blew up");
    }
}
