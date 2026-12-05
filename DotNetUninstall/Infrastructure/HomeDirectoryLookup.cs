using Mono.Unix.Native;

namespace DotNetUninstall.Infrastructure;

/// <summary>
/// Resolves an account's home directory, and works out who was using the machine when the app was
/// started.
/// </summary>
/// <remarks>
/// Used when the app is elevated and has to find the invoking user's user-scoped installations.
/// The system account database is the only reliable source for the home directory: deriving the
/// path from the name (<c>/Users/name</c>) breaks for accounts with a relocated home.
/// </remarks>
internal static class HomeDirectoryLookup
{
    /// <summary>Returns the account's home directory, or null when the account cannot be resolved.</summary>
    public static string? Resolve(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var entry = Syscall.getpwnam(userName);
                if (entry?.pw_dir is { Length: > 0 } home)
                {
                    return home;
                }
            }
        }
        catch
        {
            // Fall through to the conventional locations below.
        }

        // Conventional fallbacks, only for names that are safe to turn into a path segment.
        if (userName.Contains('/') || userName.Contains('\\') || userName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var candidate = OperatingSystem.IsWindows()
            ? Path.Combine(@"C:\Users", userName)
            : OperatingSystem.IsMacOS()
                ? Path.Combine("/Users", userName)
                : Path.Combine("/home", userName);

        return Directory.Exists(candidate) ? candidate : null;
    }

}
