using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

using static ElegantSeries.Flow.Navigation.NavigationDefaults;

namespace ElegantSeries.Flow.Navigation;

/// <summary>
/// Default <see cref="INavigationService"/> implementation (page-level lifetime scopes).
/// </summary>
/// <remarks>
/// <para>
/// Manages one navigation stack per region, an opt-in KeepAlive page cache, and the full
/// ViewModel lifecycle (activation callbacks and disposal).
/// </para>
/// <para>
/// <b>Lifetime model.</b> Every navigation creates one <see cref="IServiceScope"/>
/// (a "page scope") and resolves the ViewModel from it. When the page leaves the navigation
/// service's ownership, the service disposes the page scope and the DI container releases
/// the ViewModel <i>and its whole dependency graph</i>. Registration lifetimes behave as follows:
/// </para>
/// <list type="table">
/// <item><term>Transient / Scoped</term><description>A fresh instance per page; disposed with the page scope.</description></item>
/// <item><term>Singleton</term><description>Shared instance; never disposed by a page scope (it is owned by the root container).</description></item>
/// </list>
/// <para>
/// Because disposal is delegated to the container, the navigation service never calls
/// <c>Dispose</c> on a ViewModel directly. A ViewModel <i>instance</i> never appears
/// twice on one region's stack, though several instances of the same <i>type</i> may
/// coexist there (a covered instance below a newer one). Navigating to the
/// already-active type with a default (<see cref="NavigationOperation.Push"/> +
/// <see cref="NavigationRetention.Destroy"/>) request is a no-op that returns
/// <see langword="true"/> (or a <i>refresh</i> when requested, which re-invokes the
/// active instance's activation callbacks without creating a new page scope); an
/// explicit operation or retention takes precedence over this shortcut and is
/// always honored. A forward (Push) navigation that
/// recognizes an existing KeepAlive entry — deeper on the stack, or held in the
/// region's cache — as its target, by stored-parameter equality or the entry's
/// <see cref="INavigationTargetAware"/> vote, re-activates that entry with the new
/// parameter instead of creating a new instance; an unrecognized target creates a
/// fresh instance. Only an instance that lives on a <i>different</i> region's stack
/// is rejected with <see cref="InvalidOperationException"/>: a ViewModel has a single
/// navigation reference and cannot be active in two regions at once.
/// </para>
/// <para>
/// Thread safety: every public member is safe to call from any thread. Within
/// each region, transitions are serialized by a per-region pump that executes
/// registered requests one hop at a time; regions proceed independently of
/// one another. All shared state is guarded by a dedicated state lock, and the
/// synchronous cache-clearing and disposal members additionally take a
/// navigation lock bounded by <see cref="NavigationOptions.SyncLockTimeout"/>.
/// Lifecycle callbacks and disposal always run outside every lock.
/// </para>
/// <para>
/// Disposal is best-effort <i>across</i> pages: when several page scopes are disposed together
/// (cache clear or service disposal), every scope is attempted even if one of them throws.
/// Collected exceptions are rethrown afterwards — a single exception is rethrown as-is,
/// several are wrapped in an <see cref="AggregateException"/>. <i>Within</i> one page scope,
/// the DI container stops at the first throwing disposable (platform behavior); this is
/// documented on <see cref="INavigationService.ViewModelReleased"/> and cannot be worked
/// around by the navigation service.
/// </para>
/// </remarks>
/// <param name="serviceProvider">
/// The root service provider page scopes are created from; must expose an
/// <see cref="IServiceScopeFactory"/> (Microsoft.Extensions.DependencyInjection
/// or any container providing one).
/// </param>
/// <param name="options">
/// The navigation options; <see langword="null"/> uses the defaults. The
/// instance is read live on every use, not snapshotted.
/// </param>
public sealed partial class NavigationService(IServiceProvider serviceProvider, NavigationOptions? options = null) : INavigationService, IDisposable, IAsyncDisposable, IDefinitiveCurrentPageQuery
{
    // ────────────────────────────── Fields ──────────────────────────────

    /// <summary>
    /// Creates one child scope per navigated page. Resolved once from the provided
    /// <see cref="IServiceProvider"/>, which must come from Microsoft.Extensions.DependencyInjection
    /// (or any container exposing <see cref="IServiceScopeFactory"/>).
    /// </summary>
    private readonly IServiceScopeFactory _scopeFactory =
        (serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider)))
        .GetRequiredService<IServiceScopeFactory>();

    /// <summary>Navigation stacks keyed by region name. Guarded by <see cref="_stateLock"/>.</summary>
    private readonly Dictionary<string, Stack<NavigationEntry>> _regionStacks = [];

    /// <summary>KeepAlive pages keyed by (region, ViewModel type). Guarded by <see cref="_stateLock"/>.</summary>
    private readonly Dictionary<(string Region, Type ViewModelType), NavigationEntry> _keepAliveCache = [];

    private readonly NavigationOptions _options = options ?? new NavigationOptions();

    /// <summary>
    /// Page scopes removed from the cache while still referenced elsewhere.
    /// They are disposed once their last reference disappears. Guarded by <see cref="_stateLock"/>.
    /// </summary>
    private readonly Dictionary<IServiceScope, PendingDisposal> _pendingScopeDisposals = new(ReferenceEqualityComparer.Instance);

    /// <summary>Serializes navigation transitions and disposal.</summary>
    private readonly SemaphoreSlim _navigationLock = new(1, 1);

    /// <summary>
    /// Acquires <see cref="_navigationLock"/> for a synchronous API, with a timeout.
    /// Sync APIs cannot wait indefinitely: on a UI thread an unbounded wait for a
    /// lock held by a slow navigation would freeze the UI.
    /// </summary>
    /// <param name="caller">Calling method name, for the exception message.</param>
    /// <exception cref="TimeoutException">
    /// Thrown when the lock cannot be acquired within <see cref="NavigationOptions.SyncLockTimeout"/>.
    /// Prefer the async counterpart on UI threads.
    /// </exception>
    private void WaitNavigationLock(string caller) => WaitNavigationLock(caller, hasAsyncCounterpart: true);

    /// <param name="caller">Calling method name, for the exception message.</param>
    /// <param name="hasAsyncCounterpart">Whether an asynchronous counterpart
    /// named <c>{caller}Async</c> exists that the timeout message can point
    /// to. <c>Remove</c> has none; its message must not invent one.</param>
    private void WaitNavigationLock(string caller, bool hasAsyncCounterpart)
    {
        if (!_navigationLock.Wait(_options.SyncLockTimeout))
        {
            var advice = hasAsyncCounterpart
                ? $"Prefer the async counterpart ({caller}Async) on UI threads to avoid blocking."
                : "Call it off the UI thread to avoid blocking.";
            throw new TimeoutException(
                $"{caller} timed out after {_options.SyncLockTimeout.TotalSeconds:F0}s waiting for the navigation lock. " +
                $"Other navigation operations are likely contending for the lock. {advice}");
        }
    }

    /// <summary>
    /// Guards <see cref="_regionStacks"/>, <see cref="_keepAliveCache"/> and
    /// <see cref="_pendingScopeDisposals"/>.
    /// </summary>
    private readonly Lock _stateLock = new();

    /// <summary>
    /// Scopes that have been claimed for disposal (or collected for disposal by
    /// Dispose/DisposeAsync). Ensures exactly-once disposal when deferred tasks race
    /// with Dispose: the first path to claim a scope disposes it, later paths skip it.
    /// Claims are made via <c>TryAdd</c> under <see cref="_stateLock"/>.
    /// </summary>
    /// <remarks>
    /// The table holds its keys weakly and never roots a scope. An entry can only
    /// disappear once the scope is unreachable everywhere — and a scope no path can
    /// reach can never be presented for disposal again — so a vanished entry cannot
    /// let a second disposal through, while a disposed page's scope (and the scoped
    /// service graph its resolved-services table still references) becomes
    /// garbage-collectable as soon as the page itself is forgotten.
    /// </remarks>
    private readonly ConditionalWeakTable<IServiceScope, object> _disposedScopes = new();

    /// <summary>Marker value stored in <see cref="_disposedScopes"/>; only key presence matters.</summary>
    private static readonly object DisposedScopeMarker = new();

    /// <summary>
    /// Tracks deferred scope disposals (from reentrant navigation or sync APIs
    /// that cannot block). Each task waits for its gate then disposes the scope.
    /// Guarded by <see cref="_deferredLock"/>. <see cref="DisposeAsync"/> drains
    /// the tracked set until no incomplete task remains at its final check; a
    /// task registered after that check still completes in the background.
    /// </summary>
    private readonly List<Task> _deferredDisposalTasks = [];
    private readonly Lock _deferredLock = new();

    /// <summary>
    /// The single asynchronous disposal operation, shared by every
    /// <see cref="DisposeAsync"/> caller: the first caller starts it, calls
    /// that arrive while it is in flight join it, and calls that arrive
    /// after it has completed return immediately. Guarded by
    /// <see cref="_disposeTaskLock"/>. Null until the first
    /// <see cref="DisposeAsync"/> call; a synchronous <see cref="Dispose"/>
    /// performs its own cleanup and never sets this.
    /// </summary>
    private Task? _disposeTask;
    private readonly Lock _disposeTaskLock = new();

    /// <summary>
    /// Test seam (always null in production): invoked at the end of
    /// SetEntering, after a hop's entering state has been stored and
    /// before the pump continues, so a test can interpose an action —
    /// such as starting a disposal — at exactly that point of the
    /// window's life.
    /// </summary>
    internal Action? EnteringStoredHook;

    /// <summary>
    /// Defers a scope disposal until the given gate task completes, then disposes
    /// the scope on the thread pool. The returned task is tracked so
    /// <see cref="DisposeAsync"/> can wait for all deferred disposals.
    /// </summary>
    private void TrackDeferredDisposal(Task gateTask, IServiceScope scope, INavigationViewModel viewModel, string regionName, Action<Exception>? errorHandler)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                // Wait for the in-flight callback with the same timeout semantics as
                // other disposal gates: an unresponsive ViewModel must not block
                // disposal forever. On timeout, report and release the scope anyway.
                using var delayCts = new CancellationTokenSource();
                var completed = await Task.WhenAny(gateTask, Task.Delay(DisposalGateTimeout, delayCts.Token)).ConfigureAwait(false);
                if (ReferenceEquals(completed, gateTask))
                {
                    // Gate won: cancel the delay to release its timer early.
                    delayCts.Cancel();
                }
                else
                {
                    try
                    {
                        errorHandler?.Invoke(new TimeoutException(
                            $"Deferred disposal gate timed out after {DisposalGateTimeout.TotalSeconds:F0}s. " +
                            "The page scope is being released anyway; the ViewModel ignored its cancellation token."));
                    }
                    catch { }
                }

                bool shouldDispose;
                using (_stateLock.EnterScope())
                {
                    // Exactly-once: skip if Dispose/DisposeAsync already took it.
                    shouldDispose = _disposedScopes.TryAdd(scope, DisposedScopeMarker);
                }

                if (shouldDispose)
                {
                    try
                    {
                        // Same scope-teardown flow as the funnels in
                        // NavigationService.Scopes: a DisposeAsync call from
                        // inside this teardown must classify as such.
                        await RunInScopeDisposalFlowAsync(async () =>
                        {
                            if (scope is IAsyncDisposable asyncScope)
                            {
                                await asyncScope.DisposeAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                scope.Dispose();
                            }
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Notify subscribers even if disposal threw, matching the
                        // non-deferred paths. Best-effort: never fail the task.
                        try
                        {
                            RaiseViewModelReleased(regionName, viewModel);
                        }
                        catch (Exception ex)
                        {
                            try { errorHandler?.Invoke(ex); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                try { errorHandler?.Invoke(ex); }
                catch { }
            }
        });

        // Register the task BEFORE removing from _pendingScopeDisposals: DisposeAsync
        // drains _deferredDisposalTasks; if the scope becomes invisible first,
        // the drain could miss both the scope and the task.
        lock (_deferredLock)
        {
            _deferredDisposalTasks.Add(task);
            // Prune completed tasks to avoid unbounded growth.
            if (_deferredDisposalTasks.Count > 32)
            {
                _deferredDisposalTasks.RemoveAll(t => t.IsCompleted);
            }
        }

        using (_stateLock.EnterScope())
        {
            // Ownership transfer: remove from _pendingScopeDisposals so TakeAllScopesForDisposal
            // cannot collect it. The deferred task is already tracked above, so DisposeAsync
            // will wait for it. If Dispose already collected it (race), the task's
            // _disposedScopes check skips the second disposal.
            _pendingScopeDisposals.Remove(scope);
        }
    }

    /// <summary>
    /// Waits for all tracked deferred disposals to complete, including any
    /// registered while waiting: the tracked set is drained until a full
    /// snapshot shows no incomplete task left. Registrations can only come
    /// from work already in flight when disposal began (a page disposing
    /// its own scope from within a lifecycle callback); that work stops at
    /// its next phase boundary once the service is disposed, so the drain
    /// converges. A deferral registered only after the final snapshot is
    /// not waited for: it still completes in the background and claims its
    /// scope through the disposed-scope table exactly once.
    /// </summary>
    private async Task WaitForDeferredDisposalsAsync()
    {
        while (true)
        {
            List<Task> incomplete = [];
            lock (_deferredLock)
            {
                foreach (var task in _deferredDisposalTasks)
                {
                    if (!task.IsCompleted)
                    {
                        incomplete.Add(task);
                    }
                }
            }

            if (incomplete.Count == 0)
            {
                return;
            }

            await Task.WhenAll(incomplete).ConfigureAwait(false);
        }
    }

    private volatile bool _disposed;

    // ────────────────────────────── Events ──────────────────────────────

    /// <inheritdoc />
    public event Action<string, INavigationViewModel>? RegionNavigated;

    /// <inheritdoc />
    public event Action<string, INavigationViewModel>? ViewModelReleased;

    /// <inheritdoc />
    public event Action<string>? RegionCacheCleared;

    /// <inheritdoc />
    public event Action<Exception>? SubscriberError;

    /// <inheritdoc />
    public IDisposable SubscribeRegionNavigated(Action<string, INavigationViewModel> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        RegionNavigated += handler;
        return new EventSubscription(() => RegionNavigated -= handler);
    }

    /// <inheritdoc />
    public IDisposable SubscribeViewModelReleased(Action<string, INavigationViewModel> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ViewModelReleased += handler;
        return new EventSubscription(() => ViewModelReleased -= handler);
    }

    /// <inheritdoc />
    public IDisposable SubscribeRegionCacheCleared(Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        RegionCacheCleared += handler;
        return new EventSubscription(() => RegionCacheCleared -= handler);
    }

    /// <inheritdoc />
    public IDisposable SubscribeSubscriberError(Action<Exception> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        SubscriberError += handler;
        return new EventSubscription(() => SubscriberError -= handler);
    }

    private sealed class EventSubscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;

        public void Dispose()
        {
            Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
    }

    // ──────────────────────── Navigation (async) ────────────────────────

    /// <inheritdoc />
    public Task<bool> NavigateToAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel>(
        string regionName = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,
        NavigationRetention retention = NavigationRetention.Destroy,
        bool refreshIfActive = false,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => NavigateIntentAsync<TViewModel>(regionName, null, operation, retention, refreshIfActive, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NavigateToAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,
        NavigationRetention retention = NavigationRetention.Destroy,
        bool refreshIfActive = false,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => NavigateIntentAsync<TViewModel>(regionName, parameter, operation, retention, refreshIfActive, cancellationToken);

    /// <inheritdoc />
    public Task<bool> GoBackAsync(string regionName = DefaultRegionName, CancellationToken cancellationToken = default)
        => GoBackIntentAsync(regionName, cancellationToken);

    /// <inheritdoc />
    public Task<bool> GoBackToAsync<TViewModel>(
        string regionName = DefaultRegionName,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => GoBackToIntentAsync<TViewModel>(regionName, hasParameter: false, parameter: null, cancellationToken);

    /// <inheritdoc />
    public Task<bool> GoBackToAsync<TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => GoBackToIntentAsync<TViewModel>(regionName, hasParameter: true, parameter, cancellationToken);

    /// <inheritdoc />
    public Task<bool> SetRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel>(
        string regionName = DefaultRegionName,
        NavigationRetention retention = NavigationRetention.Destroy,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => NavigateIntentAsync<TViewModel>(regionName, null, NavigationOperation.Reset, retention, refreshIfActive: false, cancellationToken);

    /// <inheritdoc />
    public Task<bool> SetRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        NavigationRetention retention = NavigationRetention.Destroy,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel
        => NavigateIntentAsync<TViewModel>(regionName, parameter, NavigationOperation.Reset, retention, refreshIfActive: false, cancellationToken);

    /// <inheritdoc />
    public int Remove<TViewModel>(string regionName = DefaultRegionName)
        where TViewModel : INavigationViewModel
        => RemoveCore(regionName, typeof(TViewModel), hasParameter: false, parameter: null);

    /// <inheritdoc />
    public int Remove<TViewModel, TParam>(TParam parameter, string regionName = DefaultRegionName)
        where TViewModel : INavigationViewModel
        => RemoveCore(regionName, typeof(TViewModel), hasParameter: true, parameter);

    /// <summary>
    /// The shared implementation of the <c>Remove</c> overloads: synchronous
    /// stack surgery in the shape of <see cref="ClearCache(string)"/> —
    /// classify outside the locks, mutate the stack under both locks,
    /// deactivate the removed entries through the same plans a pop uses,
    /// dispose scopes outside the navigation lock.
    /// </summary>
    private int RemoveCore(string regionName, Type targetType, bool hasParameter, object? parameter)
    {
        regionName = NormalizeRegionName(regionName);
        if (_disposed) return 0;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "Remove cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        // Snapshot and classify with no locks held: classification invokes
        // user code (recognition votes, parameter equality). The commit
        // below re-validates every matched entry by reference, so a stale
        // snapshot can only shrink the removal set, never corrupt it.
        List<NavigationEntry> snapshot;
        using (_stateLock.EnterScope())
        {
            snapshot = _regionStacks.TryGetValue(regionName, out var s) ? [.. s] : [];
        }

        // The snapshot is top-first: index 0 is the active page, which is
        // never removed.
        var classificationErrors = new List<Exception>();
        var matched = new List<NavigationEntry>();
        for (var i = 1; i < snapshot.Count; i++)
        {
            var entry = snapshot[i];
            if (entry.CacheKeyType != targetType)
            {
                continue;
            }

            if (!hasParameter
                || ClassifyCandidate(entry, parameter, classificationErrors) == RecognitionVerdict.Recognized)
            {
                matched.Add(entry);
            }
        }

        foreach (var ex in classificationErrors)
        {
            ReportSubscriberError(ex);
        }

        if (matched.Count == 0)
        {
            return 0;
        }

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();
        var targets = new List<ScopeDisposalTarget>();
        var disposedEntries = new List<NavigationEntry>();
        var removedCount = 0;

        // Serialized with navigation transitions (see ClearCache): a
        // concurrent hop could otherwise resurrect or double-dispose an
        // entry this call is removing.
        WaitNavigationLock("Remove", hasAsyncCounterpart: false);
        try
        {
            if (_disposed)
            {
                return 0;
            }

            List<NavigationEntry> removed;
            using (_stateLock.EnterScope())
            {
                if (!_regionStacks.TryGetValue(regionName, out var stack))
                {
                    return 0;
                }

                var matchedSet = new HashSet<NavigationEntry>(matched, ReferenceEqualityComparer.Instance);
                // The active page is never removed — re-checked against the
                // live stack, because a concurrent navigation may have
                // changed which entry is on top since the snapshot.
                var top = stack.Count > 0 ? stack.Peek() : null;
                removed = [];
                var remaining = new List<NavigationEntry>(stack.Count);
                foreach (var entry in stack)
                {
                    if (!ReferenceEquals(entry, top) && matchedSet.Contains(entry))
                    {
                        removed.Add(entry);
                    }
                    else
                    {
                        remaining.Add(entry);
                    }
                }

                if (removed.Count == 0)
                {
                    return 0;
                }

                stack.Clear();
                for (var i = remaining.Count - 1; i >= 0; i--)
                {
                    stack.Push(remaining[i]);
                }
            }

            removedCount = removed.Count;

            foreach (var entry in removed)
            {
                // Deactivation exactly as for a popped entry: detach the
                // navigation reference (silently; the notification is raised
                // after the lock is released), then run the deactivation
                // plan — Destroy entries dispose, KeepAlive entries move
                // into the cache (evicting as a pop would). A throwing
                // detach is collected and must not abort the batch: the
                // stack is already rewritten, so every removed entry's
                // plan must still be built and executed.
                try
                {
                    entry.ViewModel.SetNavigationSilent(null);
                }
                catch (Exception ex)
                {
                    CollectError(errors, ex);
                }
                var detachedViewModel = entry.ViewModel;
                pendingEvents.Add(() => RaiseNavigationChangedNotification(detachedViewModel));

                var plan = BuildDeactivatePlan(entry, destroy: entry.Retention != NavigationRetention.KeepAlive);
                if (plan.ShouldDispose)
                {
                    targets.Add(new ScopeDisposalTarget(entry.Scope, entry.ViewModel, plan.RegionsToNotify));
                    disposedEntries.Add(entry);
                }

                if (plan.EvictedDisposals is not null)
                {
                    foreach (var (evictedEntry, evictedRegions) in plan.EvictedDisposals)
                    {
                        targets.Add(new ScopeDisposalTarget(evictedEntry.Scope, evictedEntry.ViewModel, evictedRegions));
                        disposedEntries.Add(evictedEntry);
                    }
                }
            }
        }
        finally
        {
            _navigationLock.Release();
        }

        DisposeScopesSync(targets, pendingEvents, errors);

        // The same tail the queued disposal path runs: drop the disposed
        // scopes' deferred-disposal records and release the entries'
        // lifecycle sources.
        using (_stateLock.EnterScope())
        {
            foreach (var entry in disposedEntries)
            {
                _pendingScopeDisposals.Remove(entry.Scope);
            }
        }

        DisposeLifecycleSources(disposedEntries);
        RaiseEvents(pendingEvents, ReportSubscriberError);
        ThrowCollectedErrors(errors);
        return removedCount;
    }

    /// <summary>
    /// Normalizes a caller-supplied region name at the API boundary:
    /// surrounding whitespace is trimmed, and the name is then compared
    /// ordinally (case-sensitive) everywhere — region names are
    /// programmatic identifiers, following the .NET convention for
    /// identifier strings. Null, empty, and whitespace-only names are
    /// rejected. Every public entry point that accepts a region name
    /// funnels through here, so all spellings of the same trimmed name
    /// address the same region.
    /// </summary>
    private static string NormalizeRegionName(string regionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(regionName);
        return regionName.Trim();
    }

    // ───────────────────────── Queries (sync) ─────────────────────────

    /// <inheritdoc />
    public bool CanGoBack(string regionName = DefaultRegionName)
    {
        regionName = NormalizeRegionName(regionName);
        using (_stateLock.EnterScope())
        {
            return _regionStacks.TryGetValue(regionName, out var stack) && stack.Count > 1;
        }
    }

    /// <inheritdoc />
    public bool IsInLifecycleCallback => CurrentOwnLifecycleEntry is not null;

    /// <inheritdoc />
    public bool IsInScopeDisposal => IsInOwnScopeDisposal;

    /// <inheritdoc />
    public INavigationViewModel? GetCurrentViewModel(string regionName = DefaultRegionName)
    {
        regionName = NormalizeRegionName(regionName);
        using (_stateLock.EnterScope())
        {
            return _regionStacks.TryGetValue(regionName, out var stack) && stack.Count > 0
                ? stack.Peek().ViewModel
                : null;
        }
    }

    // This service's answer is definitive (see the interface): the stacks
    // are the whole truth — an empty or unknown region has no current page,
    // and disposal clears every stack, so a disposed service answers null
    // for every region rather than leaving the question open.
    INavigationViewModel? IDefinitiveCurrentPageQuery.GetDefinitiveCurrentViewModel(string regionName)
        => GetCurrentViewModel(regionName);

    /// <inheritdoc />
    public bool IsActive<TViewModel>(string regionName = DefaultRegionName) where TViewModel : INavigationViewModel
    {
        regionName = NormalizeRegionName(regionName);
        return GetCurrentViewModel(regionName) is TViewModel;
    }

    /// <inheritdoc />
    public NavigationRetention? GetCurrentRetention(string regionName = DefaultRegionName)
    {
        regionName = NormalizeRegionName(regionName);
        using (_stateLock.EnterScope())
        {
            return _regionStacks.TryGetValue(regionName, out var stack) && stack.Count > 0
                ? stack.Peek().Retention
                : null;
        }
    }

    /// <inheritdoc />
    public object? GetCurrentParameter(INavigationViewModel viewModel, string regionName = DefaultRegionName)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        regionName = NormalizeRegionName(regionName);
        using (_stateLock.EnterScope())
        {
            if (!_regionStacks.TryGetValue(regionName, out var stack))
            {
                return null;
            }

            // Stack enumeration is top-first: the first match is the
            // instance's most recent activation in this region.
            foreach (var entry in stack)
            {
                if (ReferenceEquals(entry.ViewModel, viewModel))
                {
                    return entry.Parameter;
                }
            }

            return null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<INavigationViewModel> GetNavigationStack(string regionName = DefaultRegionName)
    {
        regionName = NormalizeRegionName(regionName);
        using (_stateLock.EnterScope())
        {
            if (!_regionStacks.TryGetValue(regionName, out var stack) || stack.Count == 0)
            {
                return [];
            }

            // Stack enumeration is top-first; the snapshot reports
            // bottom-to-top (navigation order).
            var snapshot = new INavigationViewModel[stack.Count];
            var index = stack.Count;
            foreach (var entry in stack)
            {
                snapshot[--index] = entry.ViewModel;
            }

            return snapshot;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<INavigationViewModel>> GetAllNavigationStacks()
    {
        using (_stateLock.EnterScope())
        {
            var result = new Dictionary<string, IReadOnlyList<INavigationViewModel>>(_regionStacks.Count);
            foreach (var (regionName, stack) in _regionStacks)
            {
                // Stack enumeration is top-first; each region's snapshot
                // reports bottom-to-top (navigation order), exactly as
                // GetNavigationStack projects a single region.
                var snapshot = new INavigationViewModel[stack.Count];
                var index = stack.Count;
                foreach (var entry in stack)
                {
                    snapshot[--index] = entry.ViewModel;
                }

                result[regionName] = snapshot;
            }

            return result;
        }
    }

    // ───────────────────── Cache management (sync) ─────────────────────

    /// <inheritdoc />
    public void ClearCache(string regionName)
    {
        regionName = NormalizeRegionName(regionName);
        if (_disposed) return;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "ClearCache cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();
        List<ScopeDisposalTarget> targets;
        var ctsToCancel = new List<CancellationTokenSource>();
        List<NavigationEntry> cancelledEntries = [];
        bool cacheHadEntries = false;

        // Serialized with navigation transitions: otherwise a concurrent navigation
        // could adopt a cache entry whose scope this call is about to dispose.
        WaitNavigationLock("ClearCache");
        try
        {
            if (_disposed)
            {
                return;
            }

            using (_stateLock.EnterScope())
            {
                var removed = RemoveRegionCacheEntriesLocked(regionName);
                cacheHadEntries = removed.Count > 0;
                // Mutual exclusion: cache entries are never on a stack, so no
                // self-dispose guard is needed; a reentrant call from within a
                // lifecycle callback was already rejected above.
                // Signal in-flight callbacks to stop. Sync ClearCache cannot wait
                // for async callbacks without risking deadlock, but it must cancel
                // their tokens before the scopes are released below.
                // CTSs are cancelled after the lock is released (see below).
                // Only entries no longer referenced by the stack: clearing the cache
                // must not cancel an active page's lifecycle token.
                cancelledEntries = FilterUnreferencedEntries(removed.Select(kv => kv.Value));
                CancelAndCollectGates(cancelledEntries, ctsToCancel);
                targets = TakeCacheEntriesForDisposalLocked(removed);
            }
        }
        finally
        {
            _navigationLock.Release();
        }

        // Cancel outside the lock: Cancel() invokes user callbacks synchronously.
        foreach (var cts in ctsToCancel)
        {
            NavigationEntry.CancelOutsideLocks(cts);
        }

        // Scope disposal runs outside the lock; the entries are already detached above.
        DisposeScopesSync(targets, pendingEvents, errors);
        DisposeLifecycleSources(cancelledEntries);
        if (cacheHadEntries)
        {
            pendingEvents.Add(() => RaiseRegionCacheCleared(regionName));
        }

        RaiseEvents(pendingEvents, ReportSubscriberError);
        ThrowCollectedErrors(errors);
    }

    /// <inheritdoc />
    public void ClearAllCache()
    {
        if (_disposed) return;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "ClearAllCache cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();

        // Serialized with navigation transitions (see ClearCache).
        WaitNavigationLock("ClearAllCache");
        List<ScopeDisposalTarget> targets;
        var ctsToCancel = new List<CancellationTokenSource>();
        List<NavigationEntry> unreferencedEntries = [];
        List<string> affectedRegions = [];
        try
        {
            if (_disposed)
            {
                return;
            }

            targets = TakeAllCacheEntriesLocked(out affectedRegions, out var removedEntries, out unreferencedEntries);
            // Signal in-flight callbacks to stop (sync path cannot wait).
            // Cancelled after lock release (see below).
            // Only unreferenced entries: must not cancel an active page's token.
            CancelAndCollectGates(unreferencedEntries, ctsToCancel);
        }
        finally
        {
            _navigationLock.Release();
        }

        // Cancel outside the lock.
        foreach (var cts in ctsToCancel)
        {
            NavigationEntry.CancelOutsideLocks(cts);
        }

        DisposeScopesSync(targets, pendingEvents, errors);
        DisposeLifecycleSources(unreferencedEntries);
        // Queued after disposal, so RegionCacheCleared follows the
        // ViewModelReleased events of the entries this call removed —
        // the same order ClearCache produces.
        foreach (var region in affectedRegions)
        {
            var capturedRegion = region;
            pendingEvents.Add(() => RaiseRegionCacheCleared(capturedRegion));
        }

        RaiseEvents(pendingEvents, ReportSubscriberError);
        ThrowCollectedErrors(errors);
    }

    // ───────────────────── Cache management (async) ─────────────────────

    /// <inheritdoc />
    public async ValueTask ClearCacheAsync(string regionName)
    {
        regionName = NormalizeRegionName(regionName);
        if (_disposed) return;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "ClearCacheAsync cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();
        List<ScopeDisposalTarget> targets;
        List<Task> gates;
        var ctsToCancel = new List<CancellationTokenSource>();
        List<NavigationEntry> cancelledEntries = [];
        bool cacheHadEntries = false;

        // Serialized with navigation transitions: otherwise a concurrent navigation
        // could adopt a cache entry whose scope this call is about to dispose.
        await _navigationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            using (_stateLock.EnterScope())
            {
                var removed = RemoveRegionCacheEntriesLocked(regionName);
                cacheHadEntries = removed.Count > 0;
                // Mutual exclusion: cache entries are never on a stack, so no
                // self-dispose guard is needed (see ClearCache).
                // Only unreferenced entries: must not cancel an active page's token.
                cancelledEntries = FilterUnreferencedEntries(removed.Select(kv => kv.Value));
                gates = CancelAndCollectGates(cancelledEntries, ctsToCancel);
                targets = TakeCacheEntriesForDisposalLocked(removed);
            }
        }
        finally
        {
            _navigationLock.Release();
        }

        // Cancel outside the lock: Cancel() invokes user callbacks synchronously.
        foreach (var cts in ctsToCancel)
        {
            NavigationEntry.CancelOutsideLocks(cts);
        }

        // Wait for in-flight lifecycle callbacks (with timeout) before releasing
        // their scopes. A ViewModel that ignores cancellation cannot block cache
        // clearing forever; on timeout the scope is released anyway and the hang
        // is reported via SubscriberError.
        if (gates.Count > 0)
        {
            var allGates = Task.WhenAll(gates);
            using var delayCts = new CancellationTokenSource();
            var completed = await Task.WhenAny(allGates, Task.Delay(DisposalGateTimeout, delayCts.Token)).ConfigureAwait(false);
            if (ReferenceEquals(completed, allGates))
            {
                delayCts.Cancel();
            }
            else
            {
                ReportSubscriberError(new TimeoutException(
                    $"ClearCacheAsync timed out after {DisposalGateTimeout.TotalSeconds:F0}s waiting for " +
                        "cached page async lifecycle to complete. The scopes are being released anyway."));
            }
        }

        // Scope disposal runs outside the lock; the entries are already detached above.
        await DisposeScopesAsync(targets, pendingEvents, errors).ConfigureAwait(false);
        DisposeLifecycleSources(cancelledEntries);
        if (cacheHadEntries)
        {
            pendingEvents.Add(() => RaiseRegionCacheCleared(regionName));
        }

        RaiseEvents(pendingEvents, ReportSubscriberError);
        ThrowCollectedErrors(errors);
    }

    /// <inheritdoc />
    public async ValueTask ClearAllCacheAsync()
    {
        if (_disposed) return;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "ClearAllCacheAsync cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();

        // Serialized with navigation transitions (see ClearCacheAsync).
        await _navigationLock.WaitAsync().ConfigureAwait(false);
        List<ScopeDisposalTarget> targets;
        List<Task> gates;
        var ctsToCancel = new List<CancellationTokenSource>();
        List<NavigationEntry> unreferencedEntries = [];
        List<string> affectedRegions = [];
        try
        {
            if (_disposed)
            {
                return;
            }

            targets = TakeAllCacheEntriesLocked(out affectedRegions, out var removedEntries, out unreferencedEntries);
            // Only unreferenced entries: must not cancel an active page's token.
            gates = CancelAndCollectGates(unreferencedEntries, ctsToCancel);
        }
        finally
        {
            _navigationLock.Release();
        }

        // Cancel outside the lock.
        foreach (var cts in ctsToCancel)
        {
            NavigationEntry.CancelOutsideLocks(cts);
        }

        // Wait for in-flight callbacks (with timeout) before releasing scopes.
        if (gates.Count > 0)
        {
            var allGates = Task.WhenAll(gates);
            using var delayCts = new CancellationTokenSource();
            var completed = await Task.WhenAny(allGates, Task.Delay(DisposalGateTimeout, delayCts.Token)).ConfigureAwait(false);
            if (ReferenceEquals(completed, allGates))
            {
                delayCts.Cancel();
            }
            else
            {
                ReportSubscriberError(new TimeoutException(
                    $"ClearAllCacheAsync timed out after {DisposalGateTimeout.TotalSeconds:F0}s waiting for " +
                        "cached page async lifecycle to complete. The scopes are being released anyway."));
            }
        }

        await DisposeScopesAsync(targets, pendingEvents, errors).ConfigureAwait(false);
        DisposeLifecycleSources(unreferencedEntries);
        // Queued after disposal, so RegionCacheCleared follows the
        // ViewModelReleased events of the entries this call removed —
        // the same order ClearCacheAsync produces.
        foreach (var region in affectedRegions)
        {
            var capturedRegion = region;
            pendingEvents.Add(() => RaiseRegionCacheCleared(capturedRegion));
        }

        RaiseEvents(pendingEvents, ReportSubscriberError);
        ThrowCollectedErrors(errors);
    }

    // ───────────────────────── Disposal ─────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Best-effort: every page scope is attempted even if one of them throws.
    /// Collected exceptions are rethrown after cleanup and events.
    /// <para>
    /// Lifecycle contract: all page lifecycle tokens are cancelled before scopes
    /// are released, but this method does NOT wait for in-flight async lifecycle
    /// callbacks to complete (blocking would risk deadlock on UI threads).
    /// Callers must ensure their <c>INavigationAwareAsync</c> callbacks observe
    /// cancellation promptly and stop touching page dependencies once cancelled.
    /// For a guaranteed wait, use <see cref="DisposeAsync"/> instead. This
    /// method also does not join an asynchronous disposal already in flight:
    /// it returns as soon as the service is marked disposed, without
    /// waiting for it — and if it wins the race to the scopes, it takes
    /// over the cleanup from the asynchronous operation (see the
    /// concurrency remarks on <see cref="DisposeAsync"/>).
    /// </para>
    /// <para>
    /// Lock timeout: this method waits up to
    /// <see cref="NavigationOptions.SyncLockTimeout"/> (default 2 seconds) for the
    /// navigation lock. The lock is only ever held for operations' internal
    /// bookkeeping — lifecycle callbacks, leave guards and page-scope disposal
    /// all run outside it — so a timeout means sustained contention for the
    /// lock. When the wait expires, a <see cref="TimeoutException"/> is thrown
    /// and the service is NOT disposed. Prefer <see cref="DisposeAsync"/> on
    /// UI threads.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback. Call it outside the callback instead.
    /// Exception: once the service has been disposed, a call from within a
    /// callback returns silently instead of throwing, like any repeated
    /// <see cref="Dispose"/> call — the disposed check runs first.
    /// </para>
    /// <para>
    /// Async-only pages: a page scope whose view model (or another scoped
    /// service) implements only <see cref="IAsyncDisposable"/> cannot be
    /// released synchronously — the dependency injection container throws
    /// for such a scope, that failure is collected and rethrown aggregated
    /// like any other scope failure, and the page's asynchronous disposal
    /// never runs. Use <see cref="DisposeAsync"/> when pages may be
    /// async-only.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        if (CurrentOwnLifecycleEntry is not null)
            throw new InvalidOperationException(
                "Dispose cannot be called from within a page lifecycle callback. " +
                "Call it outside the callback instead.");

        List<Action> pendingEvents = [];
        var errors = new List<Exception>();
        List<ScopeDisposalTarget> targets;
        List<CancellationTokenSource> ctsToCancel = [];
        List<NavigationEntry> allEntries = [];

        WaitNavigationLock("Dispose");
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // Collect CTSs BEFORE taking scopes: TakeAllScopesForDisposal
            // clears the stacks, after which the entries are no longer findable.
            // They are cancelled after the lock is released (see below): Cancel()
            // invokes user callbacks synchronously and must not run while holding
            // locks. Sync Dispose cannot wait for async callbacks (blocking would
            // risk deadlock on UI threads), but it must signal them to stop before
            // their scopes are released below.
            allEntries = CollectAllEntriesLocked();

            targets = TakeAllScopesForDisposal(out var pendingEntries);
            foreach (var pendingEntry in pendingEntries)
            {
                // Entries recorded against pending scopes are on no stack or
                // cache anymore, but their callbacks may still be in flight:
                // signal them too, like every collected entry.
                AddPendingEntry(allEntries, pendingEntry);
            }

            ctsToCancel = allEntries.Select(e => e.LifecycleCts).ToList();
            foreach (var target in targets)
            {
                // Terminal shutdown: set silently, no PropertyChanged notification needed.
                // A throwing detach is collected and must not abort the
                // shutdown: the service is already marked disposed, so no
                // later call would retry the skipped cancellations and
                // scope disposals below.
                try
                {
                    target.ViewModel.SetNavigationSilent(null);
                }
                catch (Exception ex)
                {
                    CollectError(errors, ex);
                }
            }
        }
        finally
        {
            _navigationLock.Release();
        }

        // Pending navigation intents will never execute: complete them as false.
        // A running pump observes _disposed at its next phase boundary and stops.
        DrainWindowIntents();

        // Cancel outside the lock.
        foreach (var cts in ctsToCancel)
        {
            NavigationEntry.CancelOutsideLocks(cts);
        }

        // Page-scope disposal executes arbitrary user code, so it runs outside
        // _navigationLock: concurrent callers fail fast on _disposed instead of
        // blocking on another page's disposal.
        //
        // The lock itself is intentionally not disposed: in-flight waiters release it
        // in their finally blocks, and disposing it under them would surface
        // ObjectDisposedException. The _disposed flag already makes it unusable.
        DisposeScopesSync(targets, pendingEvents, errors);
        DisposeLifecycleSources(allEntries);
        QueueCacheClearedEvents(targets, pendingEvents);
        RaiseEvents(pendingEvents, ReportSubscriberError);

        // Note: _disposedScopes needs no clearing here. Deferred disposal
        // tasks (from reentrant navigation) continue running in the background and
        // still claim scopes through it for exactly-once coordination; the table
        // holds scopes weakly, so leaving it in place roots nothing.

        ThrowCollectedErrors(errors);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Best-effort: every page scope is attempted even if one of them throws.
    /// Collected exceptions are rethrown after cleanup and events.
    /// <para>
    /// Completion: when the returned task completes, every page scope
    /// collected at disposal has been released, and every deferred scope
    /// disposal registered before the final drain check has finished. A
    /// deferred disposal registered after that check by work that was
    /// already in flight — only possible for a page disposing its own scope
    /// from within a lifecycle callback — is not waited for; it still runs
    /// to completion in the background, exactly once, and its
    /// <see cref="INavigationService.ViewModelReleased"/> notification may
    /// arrive after disposal.
    /// </para>
    /// <para>
    /// Concurrency: concurrent calls join a single disposal — the first
    /// call performs the cleanup, every call that arrives while it is in
    /// flight awaits the same operation (and observes the same collected
    /// errors), and calls that arrive after it has completed return
    /// immediately. That includes a completion with collected errors: the
    /// errors are observed only by the callers that awaited the operation
    /// while it ran and are not presented again to later calls. The one
    /// exception is a call from within a page
    /// lifecycle callback after cleanup has begun, which returns silently
    /// instead of joining (see Reentrancy). The synchronous
    /// <see cref="Dispose"/> never joins an
    /// asynchronous disposal and is never joined by one: it returns as
    /// soon as the service is marked disposed. If a synchronous
    /// <see cref="Dispose"/> races an asynchronous disposal, the
    /// synchronous path takes over the cleanup with its weaker callback
    /// guarantee, and the asynchronous operation then completes once the
    /// synchronous path has claimed the scopes — awaiting it no longer
    /// means every scope has been released. A <see cref="DisposeAsync"/>
    /// call that arrives while a synchronous <see cref="Dispose"/> is
    /// still cleaning up, or after it, likewise returns immediately,
    /// without waiting for the synchronous cleanup.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback. Call it outside the callback instead.
    /// Exception: once cleanup has begun, a call from within a callback
    /// returns silently instead of throwing — the disposal is already
    /// waiting on that callback's gate, so throwing into the callback, or
    /// awaiting the operation that waits on it, would stall the cleanup.
    /// A call made while a page scope's teardown is running on the same
    /// flow — from a service's <see cref="IDisposable.Dispose"/> or
    /// <see cref="IAsyncDisposable.DisposeAsync"/> inside a page scope —
    /// likewise returns silently, whether or not a disposal is in flight:
    /// during cleanup the operation is inline-waiting for that teardown
    /// to return, and outside cleanup a whole-service disposal started
    /// from inside one page's teardown has nowhere sensible to land. The
    /// call neither joins nor starts a disposal.
    /// </para>
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (IsInOwnScopeDisposal)
        {
            // A page scope teardown is running on this flow — the container
            // is disposing the services of one of this service's own page
            // scopes. The teardown is part of the disposal machinery
            // itself: during this service's cleanup, the disposal operation
            // is inline-waiting for that teardown to return, so joining it
            // here would deadlock; outside a cleanup (a deferred or cache
            // teardown), starting a whole-service disposal from inside one
            // page's teardown has nowhere sensible to land. Return
            // silently, exactly as a call from a lifecycle callback does
            // once cleanup has begun.
            return default;
        }

        TaskCompletionSource? starter = null;
        Task shared;
        lock (_disposeTaskLock)
        {
            if (_disposeTask is { IsCompleted: true } || (_disposeTask is null && _disposed))
            {
                // Disposal already completed — asynchronously, or through a
                // synchronous Dispose, which never starts this task. Nothing
                // is left to wait for.
                return default;
            }

            if (_disposeTask is { IsCompleted: false } inFlight)
            {
                if (CurrentOwnLifecycleEntry is null)
                {
                    // A disposal is already in flight: join it instead of
                    // returning early, so this caller's completion means the
                    // cleanup has actually finished.
                    return new ValueTask(inFlight);
                }

                if (!_disposed)
                {
                    // The first caller has not begun cleaning up yet (it is
                    // still waiting for the navigation lock): the reentrancy
                    // rule applies exactly as if no disposal was requested.
                    return ReentrancyFault();
                }

                // Cleanup has begun, so the disposal is already waiting on
                // this callback's gate among others: throwing into the
                // callback, or awaiting the operation that is waiting on
                // it, would punish the cleanup for the callback's own call.
                // Return silently, as every call did once the disposed flag
                // was set before concurrent calls learned to join.
                return default;
            }

            if (CurrentOwnLifecycleEntry is not null)
                return ReentrancyFault();

            starter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = starter.Task;
            shared = starter.Task;
        }

        // The core starts OUTSIDE the lock: its synchronous prologue runs
        // user code (cancellation callbacks, scope disposal, event
        // subscribers) and must never hold the join lock while doing so —
        // a joining caller would block on it for the whole cleanup.
        _ = RunDisposalAsync(starter!);
        return new ValueTask(shared);
    }

    // The reentrancy failure travels in the returned ValueTask rather than
    // throwing synchronously — the same shape this method had when it was
    // an async method, so a caller that discards the result without
    // awaiting it is not faulted at the call site.
    private static ValueTask ReentrancyFault() => new(Task.FromException(new InvalidOperationException(
        "DisposeAsync cannot be called from within a page lifecycle callback. " +
        "Call it outside the callback instead.")));

    private async Task RunDisposalAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task DisposeAsyncCore()
    {
        List<Action> pendingEvents = [];
        var errors = new List<Exception>();
        List<ScopeDisposalTarget> targets;
        List<NavigationEntry> entriesToCancel;

        await _navigationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // Collect entries to cancel AFTER the lock is released: Cancel()
            // invokes user callbacks synchronously and must not run while
            // holding locks (deadlock risk).
            entriesToCancel = CollectAllEntriesLocked();

            targets = TakeAllScopesForDisposal(out var pendingEntries);
            foreach (var pendingEntry in pendingEntries)
            {
                // Entries recorded against pending scopes are on no stack or
                // cache anymore, but their scopes are being taken below: their
                // in-flight callbacks must be cancelled and waited for exactly
                // like stacked and cached entries, or their scope could be
                // released while a callback still uses it.
                AddPendingEntry(entriesToCancel, pendingEntry);
            }
            foreach (var target in targets)
            {
                // Terminal shutdown: set silently, no PropertyChanged notification needed.
                // A throwing detach is collected and must not abort the
                // shutdown: the service is already marked disposed, so no
                // later call would retry the skipped cancellations, gate
                // waits and scope disposals below.
                try
                {
                    target.ViewModel.SetNavigationSilent(null);
                }
                catch (Exception ex)
                {
                    CollectError(errors, ex);
                }
            }
        }
        finally
        {
            _navigationLock.Release();
        }

        // Pending navigation intents will never execute: complete them as false.
        // A running pump observes _disposed at its next phase boundary and stops.
        DrainWindowIntents();

        // Cancel tokens outside the lock (see above). This is a terminal navigation —
        // no page will become active again. In-flight callbacks observe the
        // cancellation and should stop touching their scopes.
        foreach (var entry in entriesToCancel)
        {
            NavigationEntry.CancelOutsideLocks(entry.LifecycleCts);
        }

        // Wait for in-flight lifecycle callbacks to finish (with timeout) before
        // releasing scopes: a callback may still touch its scope's services.
        // This mirrors the disposal gating in normal navigation transitions.
        var gateTasks = new List<Task>();
        foreach (var entry in entriesToCancel)
        {
            var gate = entry.InFlightGateTask;
            // A gate a waiter already timed out on (and reported) is
            // not waited on again: the entry's scope is released as
            // after any gate timeout.
            if (gate is not null && !gate.IsCompleted && !entry.IsGateAbandoned(gate))
            {
                gateTasks.Add(gate);
            }
        }

        if (gateTasks.Count > 0)
        {
            var allGates = Task.WhenAll(gateTasks);
            using var delayCts = new CancellationTokenSource();
            var completed = await Task.WhenAny(allGates, Task.Delay(DisposalGateTimeout, delayCts.Token)).ConfigureAwait(false);
            if (ReferenceEquals(completed, allGates))
            {
                delayCts.Cancel();
            }
            else
            {
                ReportSubscriberError(new TimeoutException(
                    $"DisposeAsync timed out after {DisposalGateTimeout.TotalSeconds:F0}s waiting for " +
                        "in-flight lifecycle callbacks. Scopes are being released anyway."));
            }
        }

        // Page-scope disposal executes arbitrary user code (and awaits it), so it runs
        // outside _navigationLock: concurrent callers fail fast on _disposed instead of
        // blocking on another page's disposal. See Dispose() for why the lock itself
        // is not disposed.
        await DisposeScopesAsync(targets, pendingEvents, errors).ConfigureAwait(false);

        // Wait for deferred disposals (e.g. from reentrant navigation): their scopes
        // were not in the targets above because the entries were already detached.
        await WaitForDeferredDisposalsAsync().ConfigureAwait(false);

        DisposeLifecycleSources(entriesToCancel);

        // Note: _disposedScopes needs no clearing. A navigation that was
        // in-flight during DisposeAsync may call TrackDeferredDisposal while
        // the drain above is running; the drain waits for registrations that
        // land before its final snapshot. One registered only afterwards
        // still claims its scope through the table for exactly-once
        // coordination. The table holds scopes weakly and is released with
        // the service itself.

        QueueCacheClearedEvents(targets, pendingEvents);
        RaiseEvents(pendingEvents, ReportSubscriberError);

        ThrowCollectedErrors(errors);
    }
}
