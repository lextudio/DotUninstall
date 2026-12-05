using System.Text.Json;
using DotNetUninstall.Models;

namespace DotNetUninstall.Dotnetup;

/// <summary>Outcome of reading <c>dotnetup list --format json</c>.</summary>
/// <param name="Items">Rows that could be built with certainty. Never contains guesses.</param>
/// <param name="Warning">What was skipped and why, for display in diagnostics.</param>
public sealed record DotnetupListParseResult(
    IReadOnlyList<DotnetInstallEntry> Items,
    string? Warning);

/// <summary>
/// Reads the JSON emitted by <c>dotnetup list --format json</c>.
/// </summary>
/// <remarks>
/// <para>
/// The property names below were captured from real runs of dotnetup
/// <c>0.3.0-preview.1.26511.1</c> on macOS arm64, not inferred from documentation. The published
/// reference documents only the two top-level arrays and gives no example document.
/// </para>
/// <para>
/// Two structural facts drive the design:
/// </para>
/// <list type="number">
/// <item><b>A specification does not carry its resolved version.</b> A spec reports a channel such
/// as <c>lts</c>; the concrete version exists only in the <c>installations</c> array.</item>
/// <item><b>Rows are built from installations, not specifications.</b> Building a row per spec means
/// a channel that resolves ambiguously makes its installation disappear from the list entirely —
/// a version that is really installed would be invisible. Listing what is installed and attaching
/// the requirement where it can be proven keeps every installed component visible.</item>
/// </list>
/// <para>
/// A requirement is attached to an installation only when the mapping is forced:
/// </para>
/// <list type="bullet">
/// <item>an exact-version specification claims the installation with that version;</item>
/// <item>after that, if exactly one specification and one installation remain for the same root and
/// component, they must belong together, because dotnetup garbage-collects installations that no
/// requirement references;</item>
/// <item>otherwise the row is listed read-only, and the ambiguity is reported rather than guessed
/// away by reimplementing dotnetup's channel resolution.</item>
/// </list>
/// </remarks>
public static class DotnetupListParser
{
    /// <summary>Top-level arrays, per Microsoft's <c>dotnetup list</c> reference.</summary>
    public const string InstallSpecsProperty = "installSpecs";
    public const string InstallationsProperty = "installations";

    // Property names as observed in real output.
    private const string ComponentProperty = "component";
    private const string VersionOrChannelProperty = "versionOrChannel";
    private const string SourceProperty = "source";
    private const string GlobalJsonPathProperty = "globalJsonPath";
    private const string InstallRootProperty = "installRoot";
    private const string ArchitectureProperty = "architecture";
    private const string VersionProperty = "version";
    private const string IsValidProperty = "isValid";

    public static DotnetupListParseResult Parse(string json, string executablePath)
    {
        ArgumentNullException.ThrowIfNull(executablePath);

        if (string.IsNullOrWhiteSpace(json))
        {
            return new DotnetupListParseResult([], "dotnetup returned no output.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new DotnetupListParseResult([], $"dotnetup returned malformed JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new DotnetupListParseResult([], "dotnetup returned an unexpected JSON root element.");
            }

            if (!root.TryGetProperty(InstallSpecsProperty, out var specElements) ||
                specElements.ValueKind != JsonValueKind.Array)
            {
                return new DotnetupListParseResult(
                    [],
                    $"dotnetup output has no '{InstallSpecsProperty}' array; this build may not be supported yet.");
            }

            var specs = ReadSpecs(specElements, out var unrecognizedSpecs);
            var installations = ReadInstallations(root);

            var owners = MatchRequirements(specs, installations);

            var items = new List<DotnetInstallEntry>();
            var unverified = 0;
            var readOnly = 0;

            for (var index = 0; index < installations.Count; index++)
            {
                var installation = installations[index];
                var spec = owners[index];

                if (!installation.IsValid)
                {
                    unverified++;
                }

                if (spec is null)
                {
                    readOnly++;
                }

                items.Add(BuildEntry(installation, spec, executablePath));
            }

            return new DotnetupListParseResult(
                items,
                BuildWarning(
                    unrecognizedSpecs,
                    unverified,
                    readOnly,
                    specs.Count - owners.Count(o => o is not null)));
        }
    }

    private static DotnetInstallEntry BuildEntry(
        DotnetupInstallation installation,
        DotnetupSpec? spec,
        string executablePath)
    {
        var removable = spec is not null && DotnetupSource.AllowRequirementRemoval;

        var reason = spec is null
            ? "No single tracked requirement maps to this installation."
            : DotnetupSource.AllowRequirementRemoval
                ? null
                : DotnetupSource.RemovalDisabledReason;

        return new DotnetInstallEntry(
            installation.Type,
            installation.Type,
            installation.Version,
            installation.Architecture ?? "unknown",
            CanUninstall: removable,
            Reason: reason)
        {
            Source = DotnetupSource.SourceId,
            // dotnetup installs live in a user-owned directory and are removed by the user's own
            // dotnetup, so no administrator rights are needed.
            RequiresElevation = false,
            InstallRoot = installation.InstallRoot,
            SubType = installation.SubType,
            // Named exactly like a platform install so a row reads the same whichever source it came
            // from; the tracked requirement is carried on the target, not in the visible text.
            DisplayName = FormatDisplayName(installation.Type, installation.Version, installation.Architecture),
            RequirementTarget = spec is null
                ? null
                : new DotnetupRequirementTarget(
                    executablePath,
                    spec.Type,
                    spec.VersionOrChannel,
                    spec.RuntimeFlavor,
                    spec.SourceKind,
                    spec.InstallRoot,
                    spec.SourcePath),
        };
    }

    /// <summary>
    /// Builds the same descriptive text the platform installer source produces.
    /// </summary>
    /// <remarks>
    /// Mirrors cli-lab's <c>MacOsBundleDisplayNameFormat</c> (<c>Microsoft .NET Core {0} {1} ({2})</c>)
    /// so that rows from different sources are described identically. The component kind is the only
    /// variable: <c>SDK</c> or <c>Runtime</c>, matching what the platform source emits for every
    /// runtime flavor.
    /// </remarks>
    internal static string FormatDisplayName(string type, string version, string? architecture)
    {
        var kind = string.Equals(type, "sdk", StringComparison.OrdinalIgnoreCase) ? "SDK" : "Runtime";
        var arch = string.IsNullOrWhiteSpace(architecture) ? "unknown" : architecture;
        return $"Microsoft .NET Core {kind} {version} ({arch})";
    }

    /// <summary>
    /// Maps each installation to the requirement that owns it, or null when that cannot be proven.
    /// </summary>
    private static DotnetupSpec?[] MatchRequirements(
        IReadOnlyList<DotnetupSpec> specs,
        IReadOnlyList<DotnetupInstallation> installations)
    {
        var owners = new DotnetupSpec?[installations.Count];
        var claimedSpecs = new HashSet<int>();

        // Pass 1: an exact-version specification identifies its installation beyond doubt.
        for (var installationIndex = 0; installationIndex < installations.Count; installationIndex++)
        {
            var installation = installations[installationIndex];

            for (var specIndex = 0; specIndex < specs.Count; specIndex++)
            {
                if (claimedSpecs.Contains(specIndex))
                {
                    continue;
                }

                var spec = specs[specIndex];
                if (SameComponent(spec, installation)
                    && string.Equals(spec.VersionOrChannel, installation.Version, StringComparison.OrdinalIgnoreCase))
                {
                    owners[installationIndex] = spec;
                    claimedSpecs.Add(specIndex);
                    break;
                }
            }
        }

        // Pass 2: within a root/component, one leftover specification and one leftover installation
        // can only belong together — dotnetup removes installations that nothing references.
        foreach (var group in installations
                     .Select((installation, index) => (installation, index))
                     .GroupBy(x => x.installation.GroupKey))
        {
            var freeInstallations = group.Where(x => owners[x.index] is null).Select(x => x.index).ToList();
            var freeSpecs = specs
                .Select((spec, index) => (spec, index))
                .Where(x => !claimedSpecs.Contains(x.index) && x.spec.GroupKey == group.Key)
                .Select(x => x.index)
                .ToList();

            if (freeInstallations.Count == 1 && freeSpecs.Count == 1)
            {
                owners[freeInstallations[0]] = specs[freeSpecs[0]];
                claimedSpecs.Add(freeSpecs[0]);
            }
        }

        return owners;
    }

    private static bool SameComponent(DotnetupSpec spec, DotnetupInstallation installation)
        => string.Equals(spec.GroupKey, installation.GroupKey, StringComparison.Ordinal);

    /// <summary>
    /// Builds the human-readable requirement label, e.g. <c>aspnetcore@10.0</c>. Runtime
    /// specifications are reported as a bare channel, so the flavor has to be composed back on to
    /// form the specification that the CLI accepts.
    /// </summary>
    internal static string FormatRequirement(string? runtimeFlavor, string specification)
        => runtimeFlavor is null || specification.Contains('@', StringComparison.Ordinal)
            ? specification
            : $"{runtimeFlavor}@{specification}";

    private static string? BuildWarning(
        int unrecognizedSpecs,
        int unverified,
        int readOnly,
        int unclaimedSpecs)
    {
        var parts = new List<string>();

        if (unrecognizedSpecs > 0)
        {
            parts.Add($"{unrecognizedSpecs} requirement(s) used an unrecognized component name");
        }

        if (unverified > 0)
        {
            parts.Add($"{unverified} installation(s) failed dotnetup's on-disk verification");
        }

        if (readOnly > 0)
        {
            parts.Add($"{readOnly} installation(s) could not be matched to a single tracked requirement and are listed read-only");
        }

        if (unclaimedSpecs > 0)
        {
            parts.Add($"{unclaimedSpecs} requirement(s) matched no installation");
        }

        return parts.Count == 0
            ? null
            : "Some dotnetup entries need attention: " + string.Join("; ", parts) + ".";
    }

    private static List<DotnetupSpec> ReadSpecs(JsonElement specs, out int unrecognized)
    {
        unrecognized = 0;
        var result = new List<DotnetupSpec>();

        foreach (var spec in specs.EnumerateArray())
        {
            if (spec.ValueKind != JsonValueKind.Object)
            {
                unrecognized++;
                continue;
            }

            var component = ReadString(spec, ComponentProperty);
            var versionOrChannel = ReadString(spec, VersionOrChannelProperty);
            var installRoot = ReadString(spec, InstallRootProperty);

            if (!DotnetupComponentKind.TryNormalize(component, out var normalized))
            {
                unrecognized++;
                continue;
            }

            if (versionOrChannel is null || installRoot is null)
            {
                unrecognized++;
                continue;
            }

            result.Add(new DotnetupSpec(
                normalized.Type,
                normalized.SubType,
                normalized.RuntimeFlavor,
                versionOrChannel,
                installRoot,
                ReadString(spec, SourceProperty),
                ReadString(spec, GlobalJsonPathProperty)));
        }

        return result;
    }

    private static List<DotnetupInstallation> ReadInstallations(JsonElement root)
    {
        var result = new List<DotnetupInstallation>();

        if (!root.TryGetProperty(InstallationsProperty, out var installations) ||
            installations.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var installation in installations.EnumerateArray())
        {
            if (installation.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var component = ReadString(installation, ComponentProperty);
            var version = ReadString(installation, VersionProperty);
            var installRoot = ReadString(installation, InstallRootProperty);

            if (version is null || installRoot is null ||
                !DotnetupComponentKind.TryNormalize(component, out var normalized))
            {
                continue;
            }

            result.Add(new DotnetupInstallation(
                normalized.Type,
                normalized.SubType,
                version,
                installRoot,
                ReadString(installation, ArchitectureProperty),
                ReadBool(installation, IsValidProperty) ?? true));
        }

        return result;
    }

    /// <summary>One entry of the <c>installSpecs</c> array.</summary>
    private sealed record DotnetupSpec(
        string Type,
        string SubType,
        string? RuntimeFlavor,
        string VersionOrChannel,
        string InstallRoot,
        string? SourceKind,
        string? SourcePath)
    {
        public string GroupKey => $"{InstallRoot}\u001f{Type}\u001f{SubType}";
    }

    /// <summary>One entry of the <c>installations</c> array.</summary>
    private sealed record DotnetupInstallation(
        string Type,
        string SubType,
        string Version,
        string InstallRoot,
        string? Architecture,
        bool IsValid)
    {
        public string GroupKey => $"{InstallRoot}\u001f{Type}\u001f{SubType}";
    }

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() is { Length: > 0 } text ? text : null
            : null;

    private static bool? ReadBool(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
}
