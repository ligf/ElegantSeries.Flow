namespace ElegantSeries.Flow.Journal;

/// <summary>
/// The read/restore side of the navigation journal, resolved from the
/// container after <c>AddElegantSeriesFlowJournal</c>. Recording happens
/// automatically through the decorated <c>INavigationService</c>; this
/// facade reads entries, captures stack snapshots, and restores them.
/// </summary>
/// <remarks>
/// Restore is not transactional: while a restore runs, other navigations
/// on the same service interleave with the restored pages. Restore into a
/// quiet service (typically at startup, before the first window
/// navigates).
/// </remarks>
public interface INavigationJournal
{
    /// <summary>Returns the retained history entries, oldest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The retained entries in append order; empty when none are retained.</returns>
    Task<IReadOnlyList<JournalEntry>> GetEntriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures the current stacks of all regions in a single atomic
    /// read and saves the snapshot to the store (replacing the
    /// previously saved one). Pages carry the parameter snapshot and
    /// retention they were navigated with; the KeepAlive cache is not
    /// captured.
    /// </summary>
    /// <param name="cancellationToken">Cancels the capture and the save.</param>
    /// <returns>The captured snapshot, as saved to the store.</returns>
    Task<JournalSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the snapshot most recently saved through
    /// <see cref="CaptureSnapshotAsync"/> (or by a previous process, for
    /// persistent stores), or null when none exists.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The saved snapshot, or <see langword="null"/> when none exists.</returns>
    Task<JournalSnapshot?> LoadSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores a snapshot region by region: for each region the delegate
    /// is called once per page — <see cref="JournalRestoreOperation.Root"/>
    /// for the first page, <see cref="JournalRestoreOperation.Push"/> for
    /// the rest — and performs that page's navigation, returning the
    /// navigation's fate. When a page fails (the delegate returns false
    /// or throws, the page's serialized parameter has no registered
    /// deserializer, or the registered deserializer throws), restoration
    /// of that region stops at the failed page
    /// — pages already restored stay — and the remaining regions are
    /// still restored. Per-region outcomes are reported in the returned
    /// <see cref="JournalRestoreResult"/>; a page failure never makes this
    /// method throw.
    /// </summary>
    /// <param name="snapshot">The snapshot to restore.</param>
    /// <param name="navigatePage">
    /// Performs one page's navigation and returns its fate
    /// (<see langword="true"/> when the navigation was executed).
    /// </param>
    /// <param name="cancellationToken">Cancels the restore between pages.</param>
    /// <returns>The per-region restore outcomes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/>
    /// or <paramref name="navigatePage"/> is null.</exception>
    /// <exception cref="ArgumentException">The snapshot is structurally
    /// malformed: its regions list, a region, a region's pages list,
    /// or a page is null — or its <see cref="JournalSnapshot.FormatVersion"/>
    /// is less than 1, a version no snapshot writer produces.</exception>
    /// <exception cref="NotSupportedException">The snapshot's
    /// <see cref="JournalSnapshot.FormatVersion"/> is higher than this
    /// build supports.</exception>
    Task<JournalRestoreResult> RestoreAsync(
        JournalSnapshot snapshot,
        Func<JournalPageRestore, Task<bool>> navigatePage,
        CancellationToken cancellationToken = default);

    /// <summary>Removes all history entries and the saved snapshot from
    /// the store.</summary>
    /// <param name="cancellationToken">Cancels the clear.</param>
    /// <remarks>
    /// The clear is linearized against recording: every entry whose
    /// recording was decided before this call — including entries still
    /// queued for, or in the middle of, their background append — is
    /// appended and removed as part of this operation, and none of them
    /// is present, or appears, after the call returns. Entries recorded
    /// by navigations whose recording is decided after the clear's
    /// linearization point inside the operation are unaffected.
    /// </remarks>
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="INavigationJournal"/> implementation, bound to one
/// decorated navigation service (same lifetime).
/// </summary>
/// <remarks>
/// Entry sequence numbers are assigned per journal instance — one
/// decorated navigation service — starting at 1 and strictly increasing
/// in append order. They are not coordinated across instances: when
/// several journal instances share one store (for example scoped
/// journals in several windows writing to a singleton store), each
/// instance numbers its own entries from 1, so the store can hold the
/// same sequence number on entries from different instances; across
/// instances, only the store's arrival order is meaningful.
/// </remarks>
public sealed class NavigationJournal : INavigationJournal
{
    private const int SupportedFormatVersion = 1;

    private readonly JournalNavigationService _navigation;
    private readonly INavigationJournalStore _store;

    // Serializes one capture together with its save (see
    // CaptureSnapshotAsync).
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    /// <summary>Creates the facade over one decorated navigation service
    /// and its store. Normally resolved from the container after
    /// <c>AddElegantSeriesFlowJournal</c>.</summary>
    /// <param name="navigation">The decorated navigation service whose journal this facade reads.</param>
    /// <param name="store">The store the journal persists to.</param>
    /// <exception cref="ArgumentNullException"><paramref name="navigation"/>
    /// or <paramref name="store"/> is <see langword="null"/>.</exception>
    public NavigationJournal(JournalNavigationService navigation, INavigationJournalStore store)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(store);
        _navigation = navigation;
        _store = store;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JournalEntry>> GetEntriesAsync(CancellationToken cancellationToken = default) =>
        await _store.ReadEntriesAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<JournalSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        // Capture and save are one serialized unit: the core capture is
        // serialized inside the decorator, but the save is not, so two
        // overlapping captures could save out of order and leave the
        // older picture as the stored snapshot. Holding this gate across
        // both makes the stored snapshot always the latest capture's.
        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await _navigation.CaptureSnapshotCoreAsync(cancellationToken).ConfigureAwait(false);
            await _store.SaveSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return snapshot;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<JournalSnapshot?> LoadSnapshotAsync(CancellationToken cancellationToken = default) =>
        await _store.LoadSnapshotAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<JournalRestoreResult> RestoreAsync(
        JournalSnapshot snapshot,
        Func<JournalPageRestore, Task<bool>> navigatePage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(navigatePage);
        if (snapshot.FormatVersion < 1)
            throw new ArgumentException(
                $"The snapshot is malformed: format version {snapshot.FormatVersion} does not exist; " +
                $"snapshots written by this library carry version {SupportedFormatVersion}.",
                nameof(snapshot));
        if (snapshot.FormatVersion > SupportedFormatVersion)
            throw new NotSupportedException(
                $"Journal snapshot format version {snapshot.FormatVersion} is not supported by this build " +
                $"(maximum supported: {SupportedFormatVersion}).");

        // A structurally incomplete snapshot — a hand-built instance
        // with null Regions/Pages, or a persisted file that deserialized
        // into one — is malformed input, not a per-page restore
        // failure: the shared structural validation rejects it here
        // instead of escaping with a NullReferenceException from the
        // loops below.
        JournalSnapshotValidation.ThrowIfMalformed(snapshot);

        var serializers = _navigation.Serializers;
        var regionResults = new List<JournalRegionRestoreResult>();
        foreach (var region in snapshot.Regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            regionResults.Add(await RestoreRegionAsync(region, navigatePage, serializers, cancellationToken).ConfigureAwait(false));
        }
        return new JournalRestoreResult { Regions = regionResults };
    }

    /// <inheritdoc/>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        // Serialized with CaptureSnapshotAsync: an in-flight capture
        // saves its snapshot before the wipe, or starts after it — a
        // saved snapshot must not land after the clear either.
        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _navigation.ClearHistoryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private static async Task<JournalRegionRestoreResult> RestoreRegionAsync(
        JournalRegionSnapshot region,
        Func<JournalPageRestore, Task<bool>> navigatePage,
        JournalParameterSerializers serializers,
        CancellationToken cancellationToken)
    {
        var restored = 0;
        foreach (var (page, index) in region.Pages.Select((page, index) => (page, index)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool fate;
            try
            {
                object? parameter = null;
                if (page.Parameter is not null)
                {
                    // A serialized parameter with no registered deserializer
                    // (or an unnamed type) is a page failure, not a throw.
                    if (page.ParameterType is null ||
                        !serializers.TryDeserialize(page.ParameterType, page.Parameter, out parameter))
                    {
                        return Failure(region, restored, page, error: null);
                    }
                }

                fate = await navigatePage(new JournalPageRestore
                {
                    Region = region.Region,
                    ViewModelType = page.ViewModelType,
                    Operation = index == 0 ? JournalRestoreOperation.Root : JournalRestoreOperation.Push,
                    Parameter = parameter,
                    Retention = page.Retention,
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Failure(region, restored, page, ex);
            }

            if (!fate)
                return Failure(region, restored, page, error: null);
            restored++;
        }
        return new JournalRegionRestoreResult
        {
            Region = region.Region,
            RestoredPages = restored,
            TotalPages = region.Pages.Count,
        };
    }

    private static JournalRegionRestoreResult Failure(
        JournalRegionSnapshot region, int restored, JournalPageSnapshot failedPage, Exception? error) =>
        new()
        {
            Region = region.Region,
            RestoredPages = restored,
            TotalPages = region.Pages.Count,
            FailedPage = failedPage,
            Error = error,
        };
}
