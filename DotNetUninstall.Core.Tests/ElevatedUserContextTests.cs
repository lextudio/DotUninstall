using DotNetUninstall.Core.Accounts;
using NUnit.Framework;

namespace DotNetUninstall.Core.Tests;

/// <summary>
/// Under sudo the app runs as root with root's HOME, so a user-scoped toolchain manager becomes
/// invisible. These tests pin the redirect back to the invoking account.
/// </summary>
[TestFixture]
public class ElevatedUserContextTests
{
    private const string RootHome = "/var/root";
    private const string UserHome = "/Users/dev";

    private static string? Lookup(string name) => name == "dev" ? UserHome : null;

    private static AccountCandidate Sudo(string? user)
        => new(ElevatedUserContext.SudoUserVariable, user);

    private static AccountCandidate Session(string? user) => new("the graphical session", user);

    [Test]
    public void NotElevated_UsesTheProcessHome_AndNeedsNoRedirect()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: false,
            candidates: [Sudo("dev")],
            currentHomeDirectory: UserHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(UserHome));
        Assert.That(context.ChildEnvironment, Is.Null, "nothing to redirect when not elevated");
        Assert.That(context.IsElevated, Is.False);
    }

    [Test]
    public void Elevated_UsesTheInvokingUsersHome()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo("dev")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.IsElevated, Is.True);
        Assert.That(context.OriginalUserName, Is.EqualTo("dev"));
        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(UserHome),
            "root's home would hide every user-scoped installation");
    }

    [Test]
    public void Elevated_RedirectsChildHomeToo()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo("dev")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        // Searching the right directory is not enough: a tool that derives its data directory from
        // HOME would still read root's, and report an empty inventory.
        Assert.That(context.ChildEnvironment, Is.Not.Null);
        Assert.That(context.ChildEnvironment!["HOME"], Is.EqualTo(UserHome));
    }

    // ---- the SUDO_USER fallback -----------------------------------------------------------------

    [Test]
    public void FallsBackToTheSessionOwnerWhenSudoUserIsMissing()
    {
        // Launching through LaunchServices (sudo open -a …) starts the process via launchd, which
        // does not carry SUDO_USER over. Without this fallback the app would look in root's home.
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo(null), Session("dev")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.OriginalUserName, Is.EqualTo("dev"));
        Assert.That(context.ResolutionSource, Is.EqualTo("the graphical session"));
        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(UserHome));
        Assert.That(context.ChildEnvironment!["HOME"], Is.EqualTo(UserHome));
    }

    [Test]
    public void TheFirstResolvableCandidateWins()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo("ghost"), Session("dev")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.OriginalUserName, Is.EqualTo("dev"),
            "an account that cannot be resolved must not stop the search");
        Assert.That(context.ResolutionSource, Is.EqualTo("the graphical session"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void ElevatedWithoutAKnownInvoker_KeepsTheProcessHome(string? sudoUser)
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo(sudoUser)],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.OriginalUserName, Is.Null);
        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(RootHome),
            "better to search the wrong home than to invent one");
        Assert.That(context.ChildEnvironment, Is.Null);
    }

    [Test]
    public void ElevatedWithAnUnresolvableAccount_KeepsTheProcessHome()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo("ghost")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.OriginalUserName, Is.Null);
        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(RootHome));
        Assert.That(context.ChildEnvironment, Is.Null);
    }

    [Test]
    public void UserNameIsTrimmed()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo("  dev  ")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.OriginalUserName, Is.EqualTo("dev"));
        Assert.That(context.EffectiveHomeDirectory, Is.EqualTo(UserHome));
    }

    // ---- diagnostics ----------------------------------------------------------------------------

    [Test]
    public void DescribeNamesTheAccountAndItsSource()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Session("dev")],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.Describe(), Does.Contain("dev").And.Contain("the graphical session"));
    }

    [Test]
    public void DescribeExplainsWhyOnlyRootsLocationsWereSearched()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: true,
            candidates: [Sudo(null)],
            currentHomeDirectory: RootHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.Describe(), Does.Contain("could not be determined"));
    }

    [Test]
    public void DescribeIsSilentWhenNotElevated()
    {
        var context = ElevatedUserContext.Resolve(
            isElevated: false,
            candidates: [],
            currentHomeDirectory: UserHome,
            resolveHomeDirectory: Lookup);

        Assert.That(context.Describe(), Is.Null, "nothing surprising to explain");
    }
}
