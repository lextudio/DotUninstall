using System.Diagnostics;
using DotNetUninstall.Core.Providers;
using NUnit.Framework;

namespace DotNetUninstall.Core.Tests;

/// <summary>
/// The runner drives .NET tooling on the user's behalf, so it must not relay usage data to a third
/// party as a side effect of a background refresh.
/// </summary>
[TestFixture]
public class CliRunnerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private string? _originalOptOut;

    [SetUp]
    public void SetUp()
    {
        // The default only applies when the variable is absent, so the tests control it explicitly.
        _originalOptOut = Environment.GetEnvironmentVariable(CliRunner.TelemetryOptOutVariable);
        Environment.SetEnvironmentVariable(CliRunner.TelemetryOptOutVariable, null);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CliRunner.TelemetryOptOutVariable, _originalOptOut);
    }

    /// <summary>Echoes the telemetry variable back so the child's environment can be inspected.</summary>
    private static CliInvocation EchoOptOut(IReadOnlyDictionary<string, string?>? overrides = null)
        => new(
            "/bin/sh",
            ["-c", $"printf %s \"${CliRunner.TelemetryOptOutVariable}\""],
            WorkingDirectory: null,
            Environment: overrides);

    [Test]
    public async Task TelemetryIsOptedOutByDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        var result = await new CliRunner().RunAsync(EchoOptOut(), Timeout);

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.StandardOutput, Is.EqualTo("1"),
            "a background inventory refresh must not cause third-party usage data to be sent");
    }

    [Test]
    public async Task AnExplicitChoiceInTheEnvironmentIsHonoured()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        Environment.SetEnvironmentVariable(CliRunner.TelemetryOptOutVariable, "0");

        var result = await new CliRunner().RunAsync(EchoOptOut(), Timeout);

        Assert.That(result.StandardOutput, Is.EqualTo("0"),
            "a user who deliberately opted in keeps that choice");
    }

    [Test]
    public async Task PerInvocationEnvironmentOverridesTheDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        var overrides = new Dictionary<string, string?> { [CliRunner.TelemetryOptOutVariable] = "0" };

        var result = await new CliRunner().RunAsync(EchoOptOut(overrides), Timeout);

        Assert.That(result.StandardOutput, Is.EqualTo("0"));
    }

    [Test]
    public async Task ArgumentsWithSpacesReachTheProcessUnchanged()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        var invocation = new CliInvocation("/bin/sh", ["-c", "printf %s \"$1\"", "sh", "/tmp/My Projects/.dotnet"]);

        var result = await new CliRunner().RunAsync(invocation, Timeout);

        Assert.That(result.StandardOutput, Is.EqualTo("/tmp/My Projects/.dotnet"));
    }

    [Test]
    public async Task ATimeoutIsReportedAsData_NotAnException()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        var invocation = new CliInvocation("/bin/sh", ["-c", "sleep 30"]);

        var stopwatch = Stopwatch.StartNew();
        var result = await new CliRunner().RunAsync(invocation, TimeSpan.FromSeconds(2));
        stopwatch.Stop();

        Assert.That(result.TimedOut, Is.True);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)),
            "the process tree must be killed rather than waited on");
    }

    [Test]
    public async Task OutputIsStrippedOfTerminalControlSequences()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        var invocation = new CliInvocation("/bin/sh", ["-c", "printf '\\033[31mred\\033[0m\\n'"]);

        var result = await new CliRunner().RunAsync(invocation, Timeout);

        Assert.That(result.StandardOutput.Trim(), Is.EqualTo("red"));
    }

    [Test]
    public async Task LargeOutputOnBothStreamsDoesNotDeadlock()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The /bin/sh probe is POSIX-only.");
        }

        // Fills both pipes well past their buffer size; reading them in sequence would deadlock.
        var invocation = new CliInvocation(
            "/bin/sh",
            ["-c", "yes 0123456789012345678901234567890123456789 | head -c 200000; yes err | head -c 200000 1>&2"]);

        var result = await new CliRunner().RunAsync(invocation, Timeout);

        Assert.That(result.StandardOutput.Length, Is.GreaterThan(100_000));
        Assert.That(result.StandardError.Length, Is.GreaterThan(100_000));
    }
}
