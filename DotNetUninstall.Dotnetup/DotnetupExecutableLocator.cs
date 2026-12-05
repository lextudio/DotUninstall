namespace DotNetUninstall.Dotnetup;

/// <summary>A located <c>dotnetup</c> executable and where it came from.</summary>
/// <param name="Path">Absolute path to the executable.</param>
/// <param name="Origin">Human-readable description of how it was found, for diagnostics.</param>
public sealed record DotnetupExecutableCandidate(string Path, string Origin);

/// <summary>
/// Finds <c>dotnetup</c> executables without running them.
/// </summary>
/// <remarks>
/// Search order follows the integration plan: an explicitly configured path wins, then the current
/// <c>PATH</c>, then well-known per-user and system locations. All matches are returned rather than
/// silently collapsing to one, so a caller can tell the user when several installations compete.
/// </remarks>
public sealed class DotnetupExecutableLocator
{
    private readonly string? _configuredPath;
    private readonly IReadOnlyList<string> _searchPaths;

    /// <param name="configuredPath">User-chosen path from settings, if any.</param>
    /// <param name="searchPaths">Override for the well-known locations, used by tests.</param>
    /// <param name="homeDirectory">
    /// Home directory whose per-user locations should be searched. Must be the *original* user's home
    /// when the app was elevated, otherwise a user-scoped install is invisible.
    /// </param>
    public DotnetupExecutableLocator(
        string? configuredPath = null,
        IReadOnlyList<string>? searchPaths = null,
        string? homeDirectory = null)
    {
        _configuredPath = string.IsNullOrWhiteSpace(configuredPath) ? null : configuredPath;
        _searchPaths = searchPaths ?? DefaultSearchPaths(
            string.IsNullOrWhiteSpace(homeDirectory)
                ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)
                : homeDirectory);
    }

    /// <summary>All candidates, most authoritative first. Empty when dotnetup is not present.</summary>
    public IReadOnlyList<DotnetupExecutableCandidate> FindAll()    {
        var found = new List<DotnetupExecutableCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? path, string origin)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            var full = Path.GetFullPath(path);
            if (seen.Add(full))
            {
                found.Add(new DotnetupExecutableCandidate(full, origin));
            }
        }

        Add(_configuredPath, "configured path");

        foreach (var directory in PathDirectories())
        {
            Add(Combine(directory), $"PATH ({directory})");
        }

        foreach (var directory in _searchPaths)
        {
            Add(Combine(directory), $"well-known location ({directory})");
        }

        return found;
    }

    /// <summary>Highest-priority candidate, or null when dotnetup is not installed.</summary>
    public DotnetupExecutableCandidate? FindSingle() => FindAll().FirstOrDefault();

    /// <summary>
    /// The well-known directories this locator looks in, for diagnostics. PATH is searched as well
    /// but is not listed, because it is long and not what usually explains a miss.
    /// </summary>
    public IReadOnlyList<string> SearchLocations => _searchPaths;

    private static string Combine(string directory)
        => Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnetup.exe" : "dotnetup");

    private static IEnumerable<string> PathDirectories()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            yield break;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return directory;
        }
    }

    /// <summary>
    /// Per-user and system locations a bootstrapped dotnetup is commonly installed into.
    /// </summary>
    private static IReadOnlyList<string> DefaultSearchPaths(string homeDirectory)
    {
        var locations = new List<string>();

        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            locations.Add(Path.Combine(homeDirectory, ".dotnetup"));
            locations.Add(Path.Combine(homeDirectory, ".local", "bin"));
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                locations.Add(Path.Combine(localAppData, "dotnetup"));
            }
        }
        else
        {
            locations.Add("/usr/local/bin");
            locations.Add("/opt/homebrew/bin");
        }

        return locations;
    }
}
