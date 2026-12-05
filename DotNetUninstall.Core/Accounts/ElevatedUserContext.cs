namespace DotNetUninstall.Core.Accounts;

/// <summary>A possible account that invoked elevation, and where the name came from.</summary>
/// <param name="Source">Human-readable origin, used in diagnostics, e.g. <c>SUDO_USER</c>.</param>
/// <param name="UserName">The account name, or null when the source had nothing to offer.</param>
public sealed record AccountCandidate(string Source, string? UserName);

/// <summary>
/// Which user's installations the app should be looking at, and what the child processes must be
/// told so they agree.
/// </summary>
/// <remarks>
/// <para>
/// On macOS and Linux, <c>sudo</c> starts the app as root and resets <c>HOME</c> to root's home.
/// A user-scoped toolchain manager then looks for its state in <c>/var/root</c>, finds nothing, and
/// reports "not installed" — even though the user has it installed. Everything derived from the home
/// directory has to be redirected back to the original account.
/// </para>
/// <para>
/// <c>SUDO_USER</c> is not always available: launching through LaunchServices (for example
/// <c>sudo open -a</c>) hands the process to <c>launchd</c>, which does not carry the environment
/// over. Callers therefore pass an ordered list of candidates and the first resolvable one wins.
/// </para>
/// <para>
/// This type is deliberately free of platform calls: the caller supplies the home-directory lookup,
/// which keeps the decision logic testable.
/// </para>
/// </remarks>
public sealed record ElevatedUserContext(
    bool IsElevated,
    string? OriginalUserName,
    string? ResolutionSource,
    string EffectiveHomeDirectory,
    IReadOnlyDictionary<string, string?>? ChildEnvironment)
{
    /// <summary>The environment variable <c>sudo</c> sets to the invoking account.</summary>
    public const string SudoUserVariable = "SUDO_USER";

    /// <summary>
    /// Works out whose home directory to use, trying each candidate in order.
    /// </summary>
    /// <param name="isElevated">Whether the current process is elevated.</param>
    /// <param name="candidates">Possible invoking accounts, most trustworthy first.</param>
    /// <param name="currentHomeDirectory">The process's own home directory.</param>
    /// <param name="resolveHomeDirectory">Looks up an account's home directory. Returns null if unknown.</param>
    public static ElevatedUserContext Resolve(
        bool isElevated,
        IReadOnlyList<AccountCandidate> candidates,
        string currentHomeDirectory,
        Func<string, string?> resolveHomeDirectory)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(resolveHomeDirectory);

        if (!isElevated)
        {
            return new ElevatedUserContext(false, null, null, currentHomeDirectory, null);
        }

        foreach (var candidate in candidates)
        {
            var name = candidate.UserName?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var home = resolveHomeDirectory(name);
            if (string.IsNullOrWhiteSpace(home))
            {
                continue;
            }

            // Both the search locations and the child process have to agree on whose home this is:
            // a tool that derives its data directory from HOME would otherwise still look at root's.
            var childEnvironment = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["HOME"] = home,
            };

            return new ElevatedUserContext(true, name, candidate.Source, home, childEnvironment);
        }

        // Elevated with no way to tell who asked: keep the process's own home rather than invent one.
        return new ElevatedUserContext(true, null, null, currentHomeDirectory, null);
    }

    /// <summary>
    /// One line explaining what was decided, for display when something is not found. Null when the
    /// process is not elevated, because then there is nothing surprising to explain.
    /// </summary>
    public string? Describe()
    {
        if (!IsElevated)
        {
            return null;
        }

        return OriginalUserName is null
            ? "Running with elevated privileges, but the account that started this app could not be " +
              "determined, so only root's locations were searched."
            : $"Running with elevated privileges; using the installations of '{OriginalUserName}' " +
              $"(account taken from {ResolutionSource}).";
    }
}
