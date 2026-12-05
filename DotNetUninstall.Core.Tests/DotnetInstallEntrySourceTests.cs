using DotNetUninstall.Models;
using NUnit.Framework;

namespace DotNetUninstall.Core.Tests;

/// <summary>
/// The source tag on an entry is what keeps identically-versioned installs apart and what drives the
/// "external source" styling, so it must be explicit and default to the platform installer.
/// </summary>
[TestFixture]
public class DotnetInstallEntrySourceTests
{
    [Test]
    public void DefaultsToSystemSource()
    {
        var entry = new DotnetInstallEntry("sdk", "sdk", "9.0.100", "arm64", true, null);

        Assert.That(entry.Source, Is.EqualTo("system"));
        Assert.That(entry.IsExternalSource, Is.False);
        Assert.That(entry.InstallRoot, Is.Null);
    }

    [Test]
    public void SourceBadgeNamesTheOrigin()
    {
        var system = new DotnetInstallEntry("sdk", "sdk", "9.0.100", "arm64", true, null);
        var external = system with { Source = "dotnetup", InstallRoot = "/Users/dev/dnup" };

        Assert.That(system.SourceLabel, Is.EqualTo("Installer"));
        Assert.That(system.SourceBadgeTooltip, Is.Not.Empty);
        Assert.That(external.SourceLabel, Is.EqualTo("dotnetup"));
        Assert.That(external.SourceBadgeTooltip, Does.Contain("/Users/dev/dnup"));
    }

    [Test]
    public void RowNotesOnlyAppearForExceptions()
    {
        var plain = new DotnetInstallEntry("runtime", "runtime", "9.0.9", "arm64", true, null) { PreviewKind = "ga" };
        var rc = plain with { PreviewKind = "rc", PreviewNumber = 2 };
        var patch = plain with { SecurityStatus = SecurityStatus.SecurityPatch };
        var old = plain with { SecurityStatus = SecurityStatus.Unpatched };

        Assert.That(plain.StageNote, Is.Null);
        Assert.That(plain.SecurityPatchNote, Is.Null);
        Assert.That(plain.UnpatchedNote, Is.Null);
        Assert.That(rc.StageNote, Is.EqualTo("RC 2"));
        Assert.That(patch.SecurityPatchNote, Is.EqualTo("Security patch"));
        Assert.That(old.UnpatchedNote, Is.EqualTo("Unpatched"));
    }

    [Test]
    public void KindSummaryPrefersSubTypeAndSkipsBlanks()
    {
        var entry = new DotnetInstallEntry("runtime", "runtime", "10.0.13", "arm64", true, null) { SubType = "aspnet-runtime" };

        Assert.That(entry.KindSummary, Is.EqualTo("aspnet-runtime · arm64"));
        Assert.That((entry with { SubType = null }).KindSummary, Is.EqualTo("runtime · arm64"));
        Assert.That((entry with { Architecture = "" }).KindSummary, Is.EqualTo("aspnet-runtime"));
    }

    [Test]
    public void RequiresElevationByDefault()
    {
        // Platform installs are root-owned; a source must opt out explicitly.
        var entry = new DotnetInstallEntry("sdk", "sdk", "9.0.100", "arm64", true, null);

        Assert.That(entry.RequiresElevation, Is.True);
        Assert.That((entry with { RequiresElevation = false }).RequiresElevation, Is.False);
    }

    [Test]
    public void NonSystemSourceIsExternal()
    {
        var entry = new DotnetInstallEntry("sdk", "sdk", "10.0.100", "arm64", false, "Managed by dotnetup")
        {
            Source = "dotnetup",
            InstallRoot = "/Users/dev/.dotnet",
        };

        Assert.That(entry.IsExternalSource, Is.True);
        Assert.That(entry.InstallRoot, Is.EqualTo("/Users/dev/.dotnet"));
    }
}
