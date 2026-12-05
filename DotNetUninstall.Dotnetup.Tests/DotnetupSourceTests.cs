using DotNetUninstall.Core.Providers;
using DotNetUninstall.Models;
using NUnit.Framework;

namespace DotNetUninstall.Dotnetup.Tests;

internal sealed class FakeCliRunner : ICliRunner
{
    public List<CliInvocation> Invocations { get; } = [];

    public Func<CliInvocation, CliResult>? Handler { get; set; }

    public Task<CliResult> RunAsync(
        CliInvocation invocation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Invocations.Add(invocation);
        return Task.FromResult(Handler?.Invoke(invocation) ?? new CliResult(0, string.Empty, string.Empty, false));
    }
}

/// <summary>
/// Detection must be quiet and harmless: a machine without dotnetup is the normal case, and no
/// failure of this source may disturb the rest of the inventory.
/// </summary>
[TestFixture]
public class DotnetupSourceTests
{
    private string _sandbox = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), "dotuninstall-dotnetup-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_sandbox);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_sandbox, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    private DotnetupSource CreateSource(FakeCliRunner runner, bool createExecutable)
    {
        if (createExecutable)
        {
            File.WriteAllText(Path.Combine(_sandbox, "dotnetup"), "#!/bin/sh\nexit 0\n");
        }

        return new DotnetupSource(
            new DotnetupExecutableLocator(searchPaths: [_sandbox]),
            runner);
    }

    [Test]
    public async Task NotInstalled_IsNotFound_WithAnExplanation()
    {
        var source = CreateSource(new FakeCliRunner(), createExecutable: false);

        var probe = await source.ProbeAsync();

        Assert.That(probe.Availability, Is.EqualTo(SourceAvailability.NotFound));
        Assert.That(probe.Message, Does.Contain("not installed"));
    }

    [Test]
    public async Task NotInstalled_DiscoveryContributesNothingAndExplains()
    {
        var source = CreateSource(new FakeCliRunner(), createExecutable: false);

        var inventory = await source.DiscoverAsync();

        Assert.That(inventory.Items, Is.Empty);
        Assert.That(inventory.Diagnostic, Is.Not.Null);
        Assert.That(inventory.Diagnostic!.Availability, Is.EqualTo(SourceAvailability.NotFound));
    }

    [Test]
    public async Task NotInstalled_DoesNotRunAnything()
    {
        var runner = new FakeCliRunner();
        var source = CreateSource(runner, createExecutable: false);

        await source.ProbeAsync();

        Assert.That(runner.Invocations, Is.Empty, "nothing should be executed when dotnetup is absent");
    }

    [Test]
    public async Task DiscoveryDoesNotDependOnProbeBeingCalledFirst()
    {
        var runner = new FakeCliRunner
        {
            Handler = _ => new CliResult(0, """
                { "installSpecs": [],
                  "installations": [
                    { "component": "SDK", "version": "10.0.402", "installRoot": "/root", "isValid": true } ] }
                """, string.Empty, false),
        };
        var source = CreateSource(runner, createExecutable: true);

        // Deliberately no ProbeAsync first: reporting "not installed" here would hide every entry.
        var inventory = await source.DiscoverAsync();

        Assert.That(inventory.Items, Has.Count.EqualTo(1),
            "reporting 'not installed' because of call ordering would hide every entry the source owns");
        Assert.That(inventory.Items[0].Version, Is.EqualTo("10.0.402"));
    }

    [Test]
    public async Task InstalledAndRunnable_IsReady()
    {
        var runner = new FakeCliRunner
        {
            Handler = _ => new CliResult(0, "0.1.0-preview.1", string.Empty, false),
        };
        var source = CreateSource(runner, createExecutable: true);

        var probe = await source.ProbeAsync();

        Assert.That(probe.Availability, Is.EqualTo(SourceAvailability.Ready));
        Assert.That(probe.ExecutablePath, Is.EqualTo(Path.Combine(_sandbox, "dotnetup")));
        Assert.That(runner.Invocations.Single().Arguments, Is.EqualTo(new[] { "--version" }));
    }

    [Test]
    public async Task InstalledButFailing_IsBroken()
    {
        var runner = new FakeCliRunner
        {
            Handler = _ => new CliResult(1, string.Empty, "boom\nsecond line", false),
        };
        var source = CreateSource(runner, createExecutable: true);

        var probe = await source.ProbeAsync();

        Assert.That(probe.Availability, Is.EqualTo(SourceAvailability.BrokenOrUntrusted));
        Assert.That(probe.Message, Does.Contain("boom"));
    }

    [Test]
    public async Task DiscoveryReadsJsonSurroundedByOtherOutput()
    {
        var runner = new FakeCliRunner
        {
            Handler = invocation => invocation.Arguments.Contains("--version")
                ? new CliResult(0, "0.1.0", string.Empty, false)
                : new CliResult(0, "Checking installations...\n" + """
                    { "installSpecs": [
                        { "component": "SDK", "versionOrChannel": "lts", "source": "Explicit", "installRoot": "/tmp/root" } ],
                      "installations": [
                        { "component": "SDK", "version": "10.0.402", "installRoot": "/tmp/root", "isValid": true } ] }
                    """, string.Empty, false),
        };
        var source = CreateSource(runner, createExecutable: true);
        await source.ProbeAsync();

        var inventory = await source.DiscoverAsync();

        Assert.That(inventory.Items, Has.Count.EqualTo(1));
        Assert.That(inventory.Items[0].Version, Is.EqualTo("10.0.402"));
    }

    [Test]
    public async Task FailureDetailIsReadFromStandardOutput()
    {
        // dotnetup writes errors to stdout, so an empty stderr must not produce a blank message.
        var runner = new FakeCliRunner
        {
            Handler = invocation => invocation.Arguments.Contains("--version")
                ? new CliResult(0, "0.1.0", string.Empty, false)
                : new CliResult(1, "Error: No tracked installations matched component=SDK.", string.Empty, false),
        };
        var source = CreateSource(runner, createExecutable: true);
        await source.ProbeAsync();

        var inventory = await source.DiscoverAsync();

        Assert.That(inventory.Diagnostic!.Message, Does.Contain("No tracked installations matched"));
    }

    [Test]
    public async Task DiscoveryTimeoutIsReportedAsADiagnostic()
    {
        var runner = new FakeCliRunner
        {
            Handler = invocation => invocation.Arguments.Contains("--version")
                ? new CliResult(0, "0.1.0", string.Empty, false)
                : new CliResult(-1, string.Empty, string.Empty, TimedOut: true),
        };
        var source = CreateSource(runner, createExecutable: true);
        await source.ProbeAsync();

        var inventory = await source.DiscoverAsync();

        Assert.That(inventory.Items, Is.Empty);
        Assert.That(inventory.Diagnostic!.Message, Does.Contain("did not respond"));
    }

    [Test]
    public async Task DiscoveryNeverUsesAShellAndKeepsArgumentsSeparate()
    {
        var runner = new FakeCliRunner();
        var source = CreateSource(runner, createExecutable: true);
        await source.ProbeAsync();

        await source.DiscoverAsync();

        var invocation = runner.Invocations.Last();
        Assert.That(invocation.Arguments, Is.EqualTo(new[] { "list", "--format", "json" }));
    }

    [Test]
    public void OwnershipIsBySourceTagOnly()    {
        var source = CreateSource(new FakeCliRunner(), createExecutable: false);

        var dotnetupEntry = new DotnetInstallEntry("sdk", "sdk", "10.0.100", "arm64", false, null)
        {
            Source = "dotnetup",
        };
        var systemEntry = new DotnetInstallEntry("sdk", "sdk", "10.0.100", "arm64", true, null);

        Assert.That(source.Owns(dotnetupEntry), Is.True);
        Assert.That(source.Owns(systemEntry), Is.False);
    }

    [Test]
    public async Task RemovalIsRefusedWhileDisabled()
    {
        var source = CreateSource(new FakeCliRunner(), createExecutable: false);
        var entry = new DotnetInstallEntry("sdk", "sdk", "10.0.100", "arm64", true, null)
        {
            Source = "dotnetup",
            RequirementTarget = new DotnetupRequirementTarget(
                "/tmp/dotnetup", "sdk", "latest", null, "Explicit", "/tmp/root"),
        };

        var result = await source.UninstallAsync(entry);

        Assert.That(result.Outcome, Is.EqualTo(OperationOutcome.Unavailable));
        Assert.That(result.Message, Is.EqualTo(DotnetupSource.RemovalDisabledReason));
    }

    [Test]
    public async Task RemovalWithoutATargetIsRefused()
    {
        var source = CreateSource(new FakeCliRunner(), createExecutable: false);
        var entry = new DotnetInstallEntry("sdk", "sdk", "10.0.100", "arm64", true, null)
        {
            Source = "dotnetup",
        };

        var result = await source.UninstallAsync(entry);

        Assert.That(result.Outcome, Is.EqualTo(OperationOutcome.Unavailable));
    }

    // ---- command construction ------------------------------------------------------------------

    [Test]
    public void RemovalCommandUsesTheStoredSpecification_NotTheVersion()
    {
        var target = new DotnetupRequirementTarget(
            "/tmp/dotnetup", "sdk", "10.0.1xx", null, "Explicit", "/tmp/root");

        var arguments = DotnetupSource.BuildRemovalArguments(target);

        Assert.That(arguments, Is.EqualTo(new[]
        {
            "sdk", "uninstall", "10.0.1xx", "--source", "Explicit", "--install-path", "/tmp/root",
        }));
        Assert.That(arguments, Does.Not.Contain("10.0.103"),
            "an installed version must never be substituted for the tracked specification");
    }

    [Test]
    public void RemovalCommandComposesRuntimeFlavorIntoTheSpecification()
    {
        var target = new DotnetupRequirementTarget(
            "/tmp/dotnetup", "runtime", "10.0", "aspnetcore", null, "/tmp/root");

        var arguments = DotnetupSource.BuildRemovalArguments(target);

        Assert.That(arguments, Is.EqualTo(new[]
        {
            "runtime", "uninstall", "aspnetcore@10.0", "--install-path", "/tmp/root",
        }));
        Assert.That(arguments, Does.Not.Contain("--source"),
            "a source filter is only added when the tool reported one");
    }

    [Test]
    public void RemovalCommandPreservesPathsWithSpacesAsASingleArgument()
    {
        var target = new DotnetupRequirementTarget(
            "/tmp/dotnetup", "sdk", "latest", null, null, "/Users/dev/My Projects/.dotnet");

        var arguments = DotnetupSource.BuildRemovalArguments(target);

        Assert.That(arguments, Does.Contain("/Users/dev/My Projects/.dotnet"));
        Assert.That(arguments.Count(a => a.Contains("My Projects")), Is.EqualTo(1));
    }
}
