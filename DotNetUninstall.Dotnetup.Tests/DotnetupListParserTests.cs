using DotNetUninstall.Dotnetup;
using DotNetUninstall.Models;
using NUnit.Framework;

namespace DotNetUninstall.Dotnetup.Tests;

/// <summary>
/// The parser must never invent data and must never hide a real installation.
/// </summary>
/// <remarks>
/// The main fixture is a verbatim capture from dotnetup 0.3.0-preview.1.26511.1 on macOS arm64,
/// after <c>dotnetup sdk install lts</c>, <c>dotnetup runtime install aspnetcore@10.0</c> and
/// <c>dotnetup sdk install 11.0.100-rc.2.26504.105</c>. It is the source of truth for property
/// names; the published reference documents only the two top-level arrays.
/// </remarks>
[TestFixture]
public class DotnetupListParserTests
{
    private const string Executable = "/Users/dev/.dotnetup/dotnetup";
    private const string Root = "/Users/lextm/Library/Application Support/dotnetup/dotnet";

    /// <summary>Two SDKs, one runtime, and a channel specification that is ambiguous on its own.</summary>
    private const string Captured = """
        {
          "installSpecs": [
            { "component": "SDK", "versionOrChannel": "lts", "source": "Explicit",
              "globalJsonPath": null, "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64" },
            { "component": "ASPNETCore", "versionOrChannel": "10.0", "source": "Explicit",
              "globalJsonPath": null, "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64" },
            { "component": "SDK", "versionOrChannel": "11.0.100-rc.2.26504.105", "source": "Explicit",
              "globalJsonPath": null, "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64" }
          ],
          "installations": [
            { "component": "SDK", "version": "10.0.402",
              "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64", "isValid": true, "frameworkName": ".NET SDK" },
            { "component": "ASPNETCore", "version": "10.0.13",
              "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64", "isValid": true, "frameworkName": "Microsoft.AspNetCore.App" },
            { "component": "SDK", "version": "11.0.100-rc.2.26504.105",
              "installRoot": "/Users/lextm/Library/Application Support/dotnetup/dotnet",
              "architecture": "arm64", "isValid": true, "frameworkName": ".NET SDK" }
          ]
        }
        """;

    private static DotnetInstallEntry ByVersion(DotnetupListParseResult result, string version)
        => result.Items.Single(i => i.Version == version);

    // ---- every installation is listed ----------------------------------------------------------

    [Test]
    public void EveryEntryIsUserOwnedAndNeedsNoElevation()
    {
        var result = DotnetupListParser.Parse(Captured, Executable);

        Assert.That(result.Items, Is.Not.Empty);
        Assert.That(result.Items.All(i => !i.RequiresElevation), Is.True);
    }

    [Test]
    public void ListsEveryInstalledComponent()
    {
        var result = DotnetupListParser.Parse(Captured, Executable);

        Assert.That(result.Items, Has.Count.EqualTo(3));
        Assert.That(result.Warning, Is.Null);
        Assert.That(result.Items.Select(i => i.Version), Is.EquivalentTo(new[]
        {
            "10.0.402", "10.0.13", "11.0.100-rc.2.26504.105",
        }));
        Assert.That(result.Items.All(i => i.Source == "dotnetup" && i.IsExternalSource), Is.True);
        Assert.That(result.Items.All(i => i.InstallRoot == Root), Is.True);
    }

    [Test]
    public void ExactVersionSpecificationClaimsItsInstallation()
    {
        var result = DotnetupListParser.Parse(Captured, Executable);

        var rc2 = ByVersion(result, "11.0.100-rc.2.26504.105");
        Assert.That(rc2.RequirementTarget!.Spec, Is.EqualTo("11.0.100-rc.2.26504.105"));
        Assert.That(rc2.RequirementTarget.Kind, Is.EqualTo("sdk"));
        Assert.That(rc2.DisplayName, Is.EqualTo("Microsoft .NET Core SDK 11.0.100-rc.2.26504.105 (arm64)"),
            "a dotnetup row is described exactly like a platform install");
    }

    [Test]
    public void LeftoverChannelSpecificationClaimsTheLeftoverInstallation()
    {
        // `lts` alone cannot be resolved against two SDKs, but once the exact-version spec has claimed
        // the RC2 installation only one pairing remains — and dotnetup would have garbage-collected
        // an installation that nothing references.
        var result = DotnetupListParser.Parse(Captured, Executable);

        var lts = ByVersion(result, "10.0.402");
        Assert.That(lts.RequirementTarget!.Spec, Is.EqualTo("lts"));
        Assert.That(lts.RequirementTarget.SourceKind, Is.EqualTo("Explicit"));
        Assert.That(lts.RequirementTarget.InstallPath, Is.EqualTo(Root));
    }

    [Test]
    public void RuntimeFlavorIsRecomposedIntoTheSpecification()
    {
        var result = DotnetupListParser.Parse(Captured, Executable);

        var aspnet = ByVersion(result, "10.0.13");
        Assert.That(aspnet.Type, Is.EqualTo("runtime"));
        Assert.That(aspnet.SubType, Is.EqualTo("aspnet-runtime"));
        Assert.That(DotnetupListParser.FormatRequirement(
                aspnet.RequirementTarget!.Component, aspnet.RequirementTarget.Spec),
            Is.EqualTo("aspnetcore@10.0"),
            "dotnetup reports a bare channel, so the flavor has to be composed back on");
        Assert.That(aspnet.RequirementTarget.Component, Is.EqualTo("aspnetcore"));
        Assert.That(aspnet.RequirementTarget.Spec, Is.EqualTo("10.0"),
            "the raw specification must be preserved untouched");
    }

    [Test]
    public void EntriesWithATrackedRequirementAreRemovable()
    {
        var result = DotnetupListParser.Parse(Captured, Executable);

        Assert.That(result.Items.Where(i => i.RequirementTarget is not null).All(i => i.CanUninstall && i.Reason is null), Is.True);
        Assert.That(result.Items.Where(i => i.RequirementTarget is null).All(i => !i.CanUninstall), Is.True);
    }

    // ---- refusing to guess ---------------------------------------------------------------------

    [Test]
    public void GenuinelyAmbiguousChannelLeavesInstallationVisibleButReadOnly()
    {
        // Two channel specs and two SDKs: neither pairing is forced, so neither is invented.
        const string json = """
            {
              "installSpecs": [
                { "component": "SDK", "versionOrChannel": "lts", "installRoot": "/root" },
                { "component": "SDK", "versionOrChannel": "latest", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SDK", "version": "10.0.402", "installRoot": "/root", "isValid": true, "frameworkName": ".NET SDK" },
                { "component": "SDK", "version": "11.0.100", "installRoot": "/root", "isValid": true, "frameworkName": ".NET SDK" }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        Assert.That(result.Items, Has.Count.EqualTo(2),
            "an unresolvable requirement must never make an installed SDK disappear");
        Assert.That(result.Items.All(i => i.RequirementTarget is null), Is.True);
        Assert.That(result.Items.All(i => !i.CanUninstall), Is.True);
        Assert.That(result.Items.All(i => (i.DisplayName ?? string.Empty).StartsWith("Microsoft .NET Core SDK ")), Is.True,
            "the descriptive text never depends on whether a requirement was proven");
        Assert.That(result.Warning, Does.Contain("read-only"));
    }

    [Test]
    public void InstallationInAnotherRootIsNotMatched()
    {
        const string json = """
            {
              "installSpecs": [
                { "component": "SDK", "versionOrChannel": "lts", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SDK", "version": "10.0.402", "installRoot": "/other", "isValid": true, "frameworkName": ".NET SDK" }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        Assert.That(result.Items.Single().RequirementTarget, Is.Null,
            "a requirement in one root must never claim an installation in another");
        Assert.That(result.Warning, Does.Contain("read-only"));
    }

    [Test]
    public void UnrecognizedComponentIsRejectedRatherThanGuessed()
    {
        const string json = """
            {
              "installSpecs": [
                { "component": "SomethingNew", "versionOrChannel": "1.0", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SomethingNew", "version": "1.0.0", "installRoot": "/root", "isValid": true }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        Assert.That(result.Items, Is.Empty,
            "an unrecognized component must never look like a removable SDK");
        Assert.That(result.Warning, Does.Contain("unrecognized component"));
    }

    [Test]
    public void InvalidInstallationIsStillListedAndReported()
    {
        const string json = """
            {
              "installSpecs": [
                { "component": "SDK", "versionOrChannel": "lts", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SDK", "version": "10.0.402", "installRoot": "/root", "isValid": false, "frameworkName": ".NET SDK" }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        Assert.That(result.Items, Has.Count.EqualTo(1));
        Assert.That(result.Warning, Does.Contain("verification"));
    }

    [Test]
    public void RequirementMatchingNoInstallationIsReported()
    {
        const string json = """
            {
              "installSpecs": [
                { "component": "SDK", "versionOrChannel": "lts", "installRoot": "/root" },
                { "component": "SDK", "versionOrChannel": "9.0.1xx", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SDK", "version": "10.0.402", "installRoot": "/root", "isValid": true, "frameworkName": ".NET SDK" }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        Assert.That(result.Items, Has.Count.EqualTo(1));
        Assert.That(result.Warning, Does.Contain("matched no installation"));
    }

    [Test]
    public void GlobalJsonSourceIsCarriedThrough()
    {
        const string json = """
            {
              "installSpecs": [
                { "component": "SDK", "versionOrChannel": "10.0.1xx", "source": "GlobalJson",
                  "globalJsonPath": "/Users/dev/repo/global.json", "installRoot": "/root" }
              ],
              "installations": [
                { "component": "SDK", "version": "10.0.402", "installRoot": "/root", "isValid": true, "frameworkName": ".NET SDK" }
              ]
            }
            """;

        var result = DotnetupListParser.Parse(json, Executable);

        var target = result.Items.Single().RequirementTarget!;
        Assert.That(target.SourceKind, Is.EqualTo("GlobalJson"));
        Assert.That(target.SourcePath, Is.EqualTo("/Users/dev/repo/global.json"));
    }

    // ---- malformed input -----------------------------------------------------------------------

    [Test]
    public void MissingInstallSpecsArrayIsReportedNotSilentlyEmpty()
    {
        var result = DotnetupListParser.Parse("""{ "installations": [] }""", Executable);

        Assert.That(result.Items, Is.Empty);
        Assert.That(result.Warning, Does.Contain("installSpecs"));
    }

    [Test]
    public void MalformedJsonIsReported()
    {
        var result = DotnetupListParser.Parse("{ not json", Executable);

        Assert.That(result.Items, Is.Empty);
        Assert.That(result.Warning, Does.Contain("malformed JSON"));
    }

    [Test]
    public void EmptyInstallSpecsAndInstallationsYieldNoWarning()
    {
        var result = DotnetupListParser.Parse("""{ "installSpecs": [], "installations": [] }""", Executable);

        Assert.That(result.Items, Is.Empty);
        Assert.That(result.Warning, Is.Null, "an empty list is a normal state, not a problem");
    }

    [TestCase("aspnetcore", "10.0", "aspnetcore@10.0")]
    [TestCase("aspnetcore", "aspnetcore@10.0", "aspnetcore@10.0")]
    [TestCase(null, "lts", "lts")]
    public void FormatRequirement(string? flavor, string spec, string expected)
    {
        Assert.That(DotnetupListParser.FormatRequirement(flavor, spec), Is.EqualTo(expected));
    }

    /// <summary>
    /// The descriptive text must be indistinguishable from what the platform installer source emits,
    /// which is cli-lab's <c>Microsoft .NET Core {type} {version} ({arch})</c> format.
    /// </summary>
    [TestCase("sdk", "10.0.402", "arm64", "Microsoft .NET Core SDK 10.0.402 (arm64)")]
    [TestCase("runtime", "10.0.13", "arm64", "Microsoft .NET Core Runtime 10.0.13 (arm64)")]
    [TestCase("runtime", "11.0.0-rc.2.26504.105", "x64", "Microsoft .NET Core Runtime 11.0.0-rc.2.26504.105 (x64)")]
    [TestCase("sdk", "10.0.402", null, "Microsoft .NET Core SDK 10.0.402 (unknown)")]
    public void FormatDisplayName(string type, string version, string? arch, string expected)
    {
        Assert.That(DotnetupListParser.FormatDisplayName(type, version, arch), Is.EqualTo(expected));
    }
}
