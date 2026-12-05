using DotNetUninstall.Core.Accounts;
using DotNetUninstall.Dotnetup;
using NUnit.Framework;

namespace DotNetUninstall.Dotnetup.Tests;

/// <summary>
/// The locator must search the home directory it is given rather than the process's own, because an
/// elevated app has root's home while the installation belongs to the invoking user.
/// </summary>
[TestFixture]
public class DotnetupExecutableLocatorTests
{
    private string _sandbox = null!;
    private string _otherHome = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), "dotuninstall-locator-tests", Guid.NewGuid().ToString("n"));
        _otherHome = Path.Combine(_sandbox, "Users", "dev");
        Directory.CreateDirectory(Path.Combine(_otherHome, ".dotnetup"));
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

    private string CreateExecutable()
    {
        var path = Path.Combine(_otherHome, ".dotnetup", "dotnetup");
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        return path;
    }

    [Test]
    public void FindsTheExecutableUnderTheGivenHome()
    {
        var expected = CreateExecutable();

        var found = new DotnetupExecutableLocator(homeDirectory: _otherHome).FindSingle();

        Assert.That(found, Is.Not.Null);
        Assert.That(found!.Path, Is.EqualTo(expected));
    }

    [Test]
    public void ReportsNothingWhenTheGivenHomeHasNoInstallation()
    {
        var found = new DotnetupExecutableLocator(homeDirectory: _otherHome).FindSingle();

        Assert.That(found, Is.Null);
    }

    [Test]
    public void DoesNotFallBackToTheProcessHomeWhenAnotherHomeIsGiven()
    {
        CreateExecutable();

        // Simulates the elevated case: the installation exists, but not under the home we were told
        // to search. Falling back would silently read the wrong account's state.
        var elsewhere = Path.Combine(_sandbox, "Users", "someone-else");
        Directory.CreateDirectory(Path.Combine(elsewhere, ".dotnetup"));

        var found = new DotnetupExecutableLocator(homeDirectory: elsewhere).FindSingle();

        Assert.That(found, Is.Null);
    }

    [Test]
    public void ConfiguredPathWinsOverTheWellKnownLocations()
    {
        CreateExecutable();
        var configured = Path.Combine(_sandbox, "custom", "dotnetup");
        Directory.CreateDirectory(Path.GetDirectoryName(configured)!);
        File.WriteAllText(configured, "#!/bin/sh\nexit 0\n");

        var candidates = new DotnetupExecutableLocator(
            configuredPath: configured,
            homeDirectory: _otherHome).FindAll();

        Assert.That(candidates, Is.Not.Empty);
        Assert.That(candidates[0].Path, Is.EqualTo(configured));
        Assert.That(candidates[0].Origin, Is.EqualTo("configured path"));
    }

    /// <summary>
    /// End-to-end of the elevation fix: the context decides whose home to use, and the locator built
    /// from it must find that account's installation rather than root's.
    /// </summary>
    [Test]
    public void ElevatedContextRedirectsTheSearchToTheInvokingUser()
    {
        var expected = CreateExecutable();

        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [new AccountCandidate(ElevatedUserContext.SudoUserVariable, "dev")],
            currentHomeDirectory: Path.Combine(_sandbox, "var", "root"),
            resolveHomeDirectory: name => name == "dev" ? _otherHome : null);

        var found = new DotnetupExecutableLocator(homeDirectory: context.EffectiveHomeDirectory).FindSingle();

        Assert.That(found, Is.Not.Null,
            "root's home would make the user's installation invisible");
        Assert.That(found!.Path, Is.EqualTo(expected));
        Assert.That(context.ChildEnvironment!["HOME"], Is.EqualTo(_otherHome),
            "the child process must agree, or it would read root's state and report an empty inventory");
    }
}
