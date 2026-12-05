using DotNetUninstall.Models;

namespace DotNetUninstall.Core.Providers;

/// <summary>A merged, read-only view of every available installation source.</summary>
public sealed record InventorySnapshot(
    IReadOnlyList<DotnetInstallEntry> Items,
    IReadOnlyList<SourceDiagnostic> Diagnostics)
{
    public static InventorySnapshot Empty { get; } = new([], []);
}

/// <summary>
/// Facade over all <see cref="IInstallationSource"/>s. View models talk to this instead of any
/// concrete source, so adding a source never changes the UI and never adds branches to it.
/// </summary>
/// <remarks>
/// Failure policy:
/// <list type="bullet">
/// <item>A source that cannot be probed or discovered is skipped and reported as a diagnostic;
/// it never affects the entries contributed by other sources.</item>
/// <item>Writes are routed to the single source that claims ownership. Zero owners and multiple
/// owners both refuse to act, so an ambiguous target can never be deleted by accident.</item>
/// </list>
/// </remarks>
public sealed class InventoryService
{
    private readonly IReadOnlyList<IInstallationSource> _sources;

    public InventoryService(IEnumerable<IInstallationSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToList();
    }

    /// <summary>Sources in registration order.</summary>
    public IReadOnlyList<IInstallationSource> Sources => _sources;

    /// <summary>
    /// Probes and discovers every source, then concatenates their entries.
    /// </summary>
    /// <remarks>
    /// Source order and the order of entries within a source are preserved, and duplicates are
    /// removed keeping the first occurrence. Deliberately no re-sorting happens here: presentation
    /// ordering (channel grouping, version order) is the UI's concern, so this stays
    /// behaviour-preserving when a source is added.
    /// </remarks>
    public async Task<InventorySnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<DotnetInstallEntry>();
        var diagnostics = new List<SourceDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SourceProbe probe;
            try
            {
                probe = await source.ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.Add(new SourceDiagnostic(source.Id, SourceAvailability.BrokenOrUntrusted, ex.Message));
                continue;
            }

            if (!probe.IsReady)
            {
                diagnostics.Add(new SourceDiagnostic(
                    source.Id,
                    probe.Availability,
                    probe.Message ?? $"{source.DisplayName} is not available ({probe.Availability})."));
                continue;
            }

            try
            {
                var inventory = await source.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                if (inventory.Diagnostic is not null)
                {
                    diagnostics.Add(inventory.Diagnostic);
                }

                foreach (var item in inventory.Items)
                {
                    if (seen.Add(IdentityKey(item)))
                    {
                        items.Add(item);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.Add(new SourceDiagnostic(source.Id, SourceAvailability.BrokenOrUntrusted, ex.Message));
            }
        }

        return new InventorySnapshot(items, diagnostics);
    }

    /// <summary>
    /// Routes an uninstall to the one source that owns <paramref name="entry"/>.
    /// </summary>
    public async Task<OperationResult> UninstallAsync(
        DotnetInstallEntry entry,
        IProgress<OperationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var owners = _sources.Where(source => source.Owns(entry)).ToList();

        if (owners.Count == 0)
        {
            return OperationResult.Unavailable(
                $"No installation source owns {entry.Type} {entry.Version} ({entry.Source}).");
        }

        if (owners.Count > 1)
        {
            // Fail closed: an entry claimed by two sources must never be deleted by either.
            return OperationResult.Unavailable(
                $"Multiple sources claim {entry.Type} {entry.Version}: " +
                $"{string.Join(", ", owners.Select(o => o.Id))}. Refusing to uninstall.");
        }

        // A source that throws is a source that failed; callers get data, not an exception.
        try
        {
            return await owners[0].UninstallAsync(entry, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return OperationResult.Failure(ex.Message);
        }
    }
    /// <summary>
    /// Identity of an entry across sources. Includes the source and its root so that the same version
    /// installed by two different sources is never collapsed into one row.
    /// </summary>
    private static string IdentityKey(DotnetInstallEntry entry)
        => string.Join(
            '\u001f',
            entry.Source ?? string.Empty,
            entry.InstallRoot ?? string.Empty,
            entry.Type,
            entry.SubType ?? string.Empty,
            entry.Version,
            entry.Architecture);
}
