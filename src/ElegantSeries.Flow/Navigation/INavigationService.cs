using System.Diagnostics.CodeAnalysis;
using static ElegantSeries.Flow.Navigation.NavigationDefaults;

namespace ElegantSeries.Flow.Navigation;

/// <summary>
/// Platform-agnostic navigation service that manages region-based navigation stacks,
/// KeepAlive caching, and ViewModel lifecycle.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lifetime model:</b> every page gets its own <c>IServiceScope</c>. The ViewModel
/// is resolved from that scope, and leaving the page disposes the scope — releasing the
/// ViewModel and its whole Transient/Scoped dependency graph via the DI container.
/// </para>
/// <list type="table">
/// <listheader><term>ViewModel lifetime</term><description>Page lifetime</description></listheader>
/// <item><term>Transient</term><description>A new instance per page; disposed with the page scope.</description></item>
/// <item><term>Scoped</term><description>One instance per page; disposed with the page scope.</description></item>
/// <item><term>Singleton</term><description>Shared from the root container; a page scope never disposes it.</description></item>
/// </list>
/// <para>
/// A ViewModel <i>instance</i> never appears twice on one region's stack.
/// Navigating with the default operation and retention (<see cref="NavigationOperation.Push"/>
/// + <see cref="NavigationRetention.Destroy"/>) while a page
/// of the same <i>type</i> is already the active page is a no-op returning
/// <see langword="true"/> (or a <i>refresh</i> when <c>refreshIfActive</c> is set —
/// the active instance's activation callbacks run again with the new parameter,
/// which is also persisted on the stack entry, without creating a new page
/// scope). An explicit operation or retention (<c>Replace</c>,
/// <c>Reset</c>, <c>KeepAlive</c>) takes precedence over this shortcut and
/// is always honored. Navigating to a type whose <i>instance</i> lives deeper
/// on the region's stack <i>pops back to it</i> — the pages above leave the
/// stack and the existing instance is re-activated with the new parameter.
/// This is how <c>Singleton</c> ViewModels and cached <c>KeepAlive</c> pages
/// behave (mainstream behavior, cf. Prism's <c>IsNavigationTarget</c>):
/// navigate away and the instance survives; navigate to its type and it is
/// reused instead of duplicated. The shared page scope is disposed only after
/// its last stack/cache reference disappears.
/// </para>
/// <para>
/// <b>Recognition:</b> when several <see cref="NavigationRetention.KeepAlive"/>
/// instances of the target type may qualify — covered entries on the stack or
/// the entry held in the KeepAlive cache — the navigation is addressed to
/// exactly one of them, decided per candidate, nearest to the stack top
/// first. A candidate implementing <see cref="INavigationTargetAware"/>
/// decides for itself; any other candidate is recognized when the parameter
/// it was last activated with equals the incoming parameter
/// (<see cref="object.Equals(object, object)"/>), which is why recognition
/// works without any code for value-type, <see cref="string"/>, and record
/// parameters. When no candidate is recognized, a new instance is created:
/// an existing instance is never reused — and re-purposed with a foreign
/// parameter — merely because it has the same type. A parameter whose type
/// provides no value equality can therefore never be recognized by
/// parameter; the first time that costs a reuse, the service reports it once
/// per parameter type through <see cref="SubscriberError"/> instead of
/// degrading silently. The same gate applies to the KeepAlive cache for
/// every forward operation, including
/// <see cref="NavigationOperation.Replace"/> and
/// <see cref="NavigationOperation.Reset"/>: an unrecognized cached instance
/// is bypassed rather than adopted and refreshed.
/// Two type notions are at work in all of this: recognition on the stack
/// compares the candidates' ViewModel <i>runtime</i> types — the target is
/// the instance that was actually resolved — while the cache lookup, the
/// self-target shortcut, <c>GoBackTo</c> and <c>Remove</c> address pages by
/// the <i>static</i> type
/// each page was navigated to. When DI resolves a derived implementation
/// for a base registration, the page is therefore keyed under the base type
/// in the cache, yet recognized on the stack as the derived instance it is.
/// </para>
/// <para>
/// <b>Parameters are stored by reference:</b> a navigation parameter is kept on
/// the stack entry as the very object that was passed in — it is what later
/// recognition compares against and what <c>GetCurrentParameter</c> returns.
/// Mutating a mutable parameter object after the navigation therefore changes
/// the identity the entry is recognized by: the page can become unrecognizable,
/// or be claimed by a later navigation it was not created for. Prefer immutable
/// parameters — records, value types, strings — so an entry's identity stays
/// stable for its whole lifetime.
/// </para>
/// <para>
/// Navigating to an instance that lives on a <i>different</i> region's stack throws
/// <see cref="InvalidOperationException"/>: a ViewModel has a single
/// <see cref="INavigationViewModel.Navigation"/> reference and cannot be active in
/// two regions at once.
/// </para>
/// <para>
/// <b>Cancellation:</b> <c>NavigateToAsync</c> / <c>GoBackAsync</c> / <c>GoBackToAsync</c> / <c>SetRootAsync</c> accept a
/// <see cref="CancellationToken"/> that is honored while the request is still
/// pending: cancellation withdraws the request — it never executes — and the
/// awaiting caller throws <see cref="OperationCanceledException"/>. Cancellation
/// during the leave guard still counts as pending (the guard is raced against the
/// token). Once the departing page's <c>OnNavigatedFrom</c> has started, the
/// departure is no longer interrupted: the callback runs to completion. A
/// cancellation that arrives afterwards is still honored where the executing
/// step checks the token (while the target is being resolved and just before
/// the commit); withdrawing there re-activates the departing page — its
/// <c>OnNavigatedTo</c> runs again — instead of completing the departure.
/// (Those checkpoints exist on the <c>NavigateToAsync</c> hop only;
/// <c>GoBackAsync</c> and <c>GoBackToAsync</c> have none — see their parameter documentation.)
/// A target page is constructed only when its request is executed, so a withdrawn
/// request never leaves a page scope behind.
/// </para>
/// <para>
/// <b>Transition order</b> (fixed): <c>OnNavigatedFrom</c> →
/// page-scope disposal → <c>OnNavigatedTo</c> → events. UI hosts should swap views on
/// <see cref="RegionNavigated"/>; the view is not guaranteed to be attached yet when
/// <c>OnNavigatedTo</c> runs. ViewModels that need asynchronous work during the
/// transition should implement <see cref="INavigationAwareAsync"/> instead of
/// <see cref="INavigationAware"/>.
/// </para>
/// <para>
/// <b>Event threading:</b> the events of this interface
/// (<see cref="RegionNavigated"/>, <see cref="ViewModelReleased"/>,
/// <see cref="RegionCacheCleared"/>, <see cref="SubscriberError"/>) are raised
/// synchronously, on whatever thread is executing the work that produces
/// them — the thread of a caller awaiting a navigation, a lifecycle
/// callback's continuation, or a thread-pool thread. A few reports complete
/// in the background after the operation that started them has returned —
/// deferred scope disposals and late-finishing lifecycle callbacks (see
/// "After disposal" below) — and their events arrive on a thread-pool
/// thread at that later time. No thread affinity is guaranteed and no
/// synchronization context is captured on any path: handlers must be
/// thread-safe, must not block the raising thread, and must marshal UI work
/// to the UI thread themselves. The platform <c>NavigationHost</c> controls
/// already marshal their view updates internally, so an application that
/// navigates from background threads needs no additional work when it uses
/// them.
/// </para>
/// <para>
/// Within one page scope the DI container stops disposing remaining services after the
/// first throwing disposable (platform behavior, sync and async alike). Across pages the
/// service still attempts every scope. Where the service's own disposal drives the
/// release, the failures reach that caller — a single failure rethrown as-is, several
/// wrapped in <see cref="AggregateException"/>; where a navigation drives it, each
/// failure is instead reported through <see cref="SubscriberError"/> (see its
/// documentation) and the navigation's own result is unaffected.
/// </para>
/// <para>
/// <b>Region names:</b> every <c>regionName</c> parameter on this interface is
/// normalized the same way — surrounding whitespace is trimmed, and names are
/// compared ordinally (case-sensitive), as befits programmatic identifiers.
/// <c>" MainRegion "</c> and <c>"MainRegion"</c> address the same region;
/// <c>"mainregion"</c> is a different one. Null, empty, and whitespace-only
/// names are rejected with <see cref="ArgumentException"/>.
/// </para>
/// <para>
/// <b>Queries:</b> the query methods (<c>CanGoBack</c>,
/// <c>GetCurrentViewModel</c>, <c>IsActive</c>, <c>GetCurrentRetention</c>,
/// <c>GetCurrentParameter</c>, <c>GetNavigationStack</c>,
/// <c>GetAllNavigationStacks</c>) return the state
/// visible at the moment of the call. A navigation that changes a stack in
/// several steps — <c>GoBackToAsync</c> popping more than one page, for
/// example — commits those steps one at a time, so a query issued
/// concurrently from another thread can observe an intermediate stack
/// rather than the state before or after the whole navigation: each result
/// is a point-in-time reading, not a snapshot spanning a navigation
/// transaction. <c>GetAllNavigationStacks</c> is the one refinement of
/// that rule: it reads every region under a single lock acquisition, so
/// its regions are mutually consistent — a state the service occupied at
/// one instant — where reading regions one by one could stitch together
/// stacks from different moments.
/// </para>
/// <para>
/// <b>After disposal:</b> navigation requests fail — <c>NavigateToAsync</c>,
/// <c>GoBackAsync</c>, <c>GoBackToAsync</c> and <c>SetRootAsync</c> throw <see cref="ObjectDisposedException"/>, except a
/// request registered from within a lifecycle callback after disposal, which
/// completes with <see langword="false"/> instead (see the methods' return
/// documentation). A callback-registered request that was already registered
/// before disposal returned <see langword="true"/> at registration and is
/// discarded silently at disposal, with no observable completion.
/// Query methods never throw for disposal: they report the actual state,
/// which is empty — <c>CanGoBack</c> and <c>IsActive</c> return
/// <see langword="false"/>, <c>GetCurrentViewModel</c>,
/// <c>GetCurrentRetention</c> and <c>GetCurrentParameter</c> return
/// <see langword="null"/>, and
/// <c>GetNavigationStack</c> returns an empty list and
/// <c>GetAllNavigationStacks</c> returns an empty dictionary. The cache-clearing methods
/// are silent no-ops, and <c>Remove</c> returns 0. Event subscriptions remain valid and no new navigation
/// activity is raised, but work already in flight at disposal — a deferred
/// scope disposal, or a guard fault the pump had abandoned — can still
/// deliver its <c>ViewModelReleased</c> or <c>SubscriberError</c>
/// notification afterwards. Deferred scope disposals are waited for by
/// <c>DisposeAsync</c> when they are registered before its final drain
/// check; one registered afterwards by work that was already in flight
/// still completes in the background, exactly once.
/// </para>
/// <para>
/// This interface does not extend <see cref="IDisposable"/> or
/// <see cref="IAsyncDisposable"/>: the service is typically a singleton owned by the
/// DI container, which disposes it. To dispose explicitly (e.g. in tests), cast to
/// the concrete <c>NavigationService</c> or to <see cref="IAsyncDisposable"/>.
/// </para>
/// </remarks>
public interface INavigationService
{
    // ────────────────────────────── Events ──────────────────────────────

    /// <summary>
    /// Raised when a region's active ViewModel comes to rest as the region's
    /// current page.
    /// </summary>
    /// <remarks>
    /// <para>Parameters: region name, activated ViewModel.</para>
    /// <para>
    /// The event is raised when the page's activation callbacks have completed and
    /// no further navigation request is pending for the region. A page that is
    /// passed through by a redirect chain — its activation immediately produces
    /// another request — does <i>not</i> raise this event: hosts therefore never
    /// build views for intermediate pages of a chain.
    /// </para>
    /// <para>
    /// This is also raised for a <i>refresh</i> navigation (same type already active with
    /// <c>refreshIfActive</c>): the page is not pushed again, but subscribers are notified
    /// that its activation callbacks ran again with a new parameter.
    /// </para>
    /// <para>
    /// Ordering against navigation completion: this event is raised when a page comes
    /// to rest, and a navigation call whose page comes to rest completes only after
    /// this event has been raised for that page — a caller that awaits such a call can
    /// rely on subscribers having been notified. A page does not come to rest while a
    /// further request for the region is already pending: its announcement is deferred
    /// and the landing call completes without it. If the pending request then moves
    /// on, the page was an intermediate and is never announced. If it instead settles
    /// without displacing the page — the leave guard refuses it (veto, cancellation,
    /// or a guard fault), the request is withdrawn, the departure itself faults, or
    /// the request resolves without a departure at all (a no-op request, a back
    /// request at the bottom of the stack, a back-to request whose target is not on
    /// the stack) — the page is announced when the region comes to rest, which may be
    /// after the landing call and any requests that settled without displacing it
    /// have completed (and not at all if the service is disposed first). Do not infer
    /// from any navigation call's completion that the announcement of a page whose
    /// landing was deferred has already been delivered.
    /// </para>
    /// <para>
    /// The navigation service is typically a long-lived singleton: views/hosts that
    /// subscribe must unsubscribe when detached (or dispose their subscription), otherwise
    /// the service keeps the subscriber alive.
    /// </para>
    /// </remarks>
    event Action<string, INavigationViewModel>? RegionNavigated;

    /// <summary>
    /// Raised when the navigation service releases ownership of a page's ViewModel
    /// (end of page ownership — not necessarily "the instance was disposed"; see remarks).
    /// </summary>
    /// <remarks>
    /// <para>Parameters: region name, released ViewModel.</para>
    /// <para>
    /// Ownership-released means the ViewModel was removed from navigation state and its
    /// page scope is being disposed. The event fires even if the scope disposal threw
    /// (the error is still reported — through <see cref="SubscriberError"/> when the
    /// release was driven by a navigation); it does <i>not</i> mean every
    /// disposable inside the scope was released — the DI container stops a scope at the
    /// first throwing disposable. The event also fires for Singleton ViewModels when
    /// their page is torn down: the page scope is disposed, but the shared instance
    /// itself survives because it is owned by the root container.
    /// </para>
    /// <para>
    /// The navigation service is typically a long-lived singleton: views/hosts that
    /// subscribe must unsubscribe when detached (or dispose their subscription), otherwise
    /// the service keeps the subscriber alive.
    /// </para>
    /// </remarks>
    event Action<string, INavigationViewModel>? ViewModelReleased;

    /// <summary>
    /// Raised when a region's KeepAlive cache is cleared and at least one cached
    /// entry was actually removed. Clearing a cache that holds no entries for the
    /// region does not raise this event. When the service itself is disposed,
    /// the event is also raised for every region that still held stack, cache
    /// or pending entries at shutdown.
    /// </summary>
    /// <remarks>
    /// Parameter: region name.
    /// <para>
    /// When raised by a cache-clearing call (<see cref="ClearCache(string)"/>,
    /// <see cref="ClearAllCache"/>, or their asynchronous forms), the event
    /// follows the <see cref="ViewModelReleased"/> events that the call
    /// itself raises for the entries it removed: a region is announced
    /// cleared only once the entries the call disposed have been released.
    /// This order is the same for the single-region and all-region forms.
    /// An entry whose release is deferred — its scope is still in use by
    /// an in-flight lifecycle callback — raises its
    /// <see cref="ViewModelReleased"/> when the deferred disposal
    /// completes, which may be after this event.
    /// </para>
    /// </remarks>
    event Action<string>? RegionCacheCleared;

    /// <summary>
    /// Raised when a navigation event subscriber (<see cref="RegionNavigated"/>,
    /// <see cref="ViewModelReleased"/>, <see cref="RegionCacheCleared"/>) throws,
    /// and for navigation failures that have no awaiting caller to throw to:
    /// a leave guard that faults after its caller has withdrawn, a disposal-gate
    /// timeout, or a callback chain stopped by
    /// <see cref="NavigationOptions.MaxNavigationChainLength"/>. It also
    /// reports failures of the page-scope disposals a navigation performs on
    /// its way out (a departing <see cref="NavigationRetention.Destroy"/> page,
    /// or a cached page evicted by the departing page taking its cache slot):
    /// those disposals run after the navigation has committed, so their
    /// failures are reported here — exactly once each — and never fault the
    /// navigation task, whose result reports the navigation's own outcome.
    /// It also reports the errors a completed navigation hop collected
    /// (such as a departing page's <c>OnNavigatedFrom</c> failure) when its
    /// entering step never runs — the service is disposed after the hop
    /// landed, or the navigation pump stops before the step could settle
    /// those errors into the navigation task: the task completes
    /// <see langword="false"/> instead of faulting, and the errors are
    /// reported here, exactly once each.
    /// The exception is swallowed to protect navigation state; subscribe to
    /// this event for diagnostics.
    /// </summary>
    /// <remarks>Parameter: the reported exception.</remarks>
    event Action<Exception>? SubscriberError;

    /// <summary>
    /// Subscribes to <see cref="RegionNavigated"/>. Dispose the returned object
    /// to unsubscribe — safer than manual <c>-=</c> for hosts with complex lifetimes.
    /// </summary>
    /// <param name="handler">The handler invoked for each <see cref="RegionNavigated"/> notification.</param>
    /// <returns>A subscription handle; disposing it unsubscribes <paramref name="handler"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    IDisposable SubscribeRegionNavigated(Action<string, INavigationViewModel> handler);

    /// <summary>
    /// Subscribes to <see cref="ViewModelReleased"/>. Dispose the returned object
    /// to unsubscribe.
    /// </summary>
    /// <param name="handler">The handler invoked for each <see cref="ViewModelReleased"/> notification.</param>
    /// <returns>A subscription handle; disposing it unsubscribes <paramref name="handler"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    IDisposable SubscribeViewModelReleased(Action<string, INavigationViewModel> handler);

    /// <summary>
    /// Subscribes to <see cref="RegionCacheCleared"/>. Dispose the returned object
    /// to unsubscribe.
    /// </summary>
    /// <param name="handler">The handler invoked for each <see cref="RegionCacheCleared"/> notification.</param>
    /// <returns>A subscription handle; disposing it unsubscribes <paramref name="handler"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    IDisposable SubscribeRegionCacheCleared(Action<string> handler);

    /// <summary>
    /// Subscribes to <see cref="SubscriberError"/>. Dispose the returned object
    /// to unsubscribe.
    /// </summary>
    /// <param name="handler">The handler invoked for each reported error.</param>
    /// <returns>A subscription handle; disposing it unsubscribes <paramref name="handler"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    IDisposable SubscribeSubscriberError(Action<Exception> handler);

    // ──────────────────────── Query Methods (Sync) ────────────────────────

    /// <summary>
    /// Determines whether back navigation is possible in the specified region.
    /// </summary>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns><see langword="true"/> if the region stack contains more than one page.</returns>
    /// <remarks>After the service is disposed, returns <see langword="false"/> (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    bool CanGoBack(string regionName = DefaultRegionName);

    /// <summary>
    /// Gets the currently active ViewModel in the specified region.
    /// </summary>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>The active ViewModel, or <see langword="null"/> if the region is empty.</returns>
    /// <remarks>After the service is disposed, returns <see langword="null"/> (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    INavigationViewModel? GetCurrentViewModel(string regionName = DefaultRegionName);

    /// <summary>
    /// Checks whether the active ViewModel in the specified region is of the given type.
    /// </summary>
    /// <typeparam name="TViewModel">The ViewModel type to check.</typeparam>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns><see langword="true"/> if the region's active ViewModel is a <typeparamref name="TViewModel"/>; otherwise <see langword="false"/>.</returns>
    /// <remarks>After the service is disposed, returns <see langword="false"/> (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    bool IsActive<TViewModel>(string regionName = DefaultRegionName) where TViewModel : INavigationViewModel;

    /// <summary>
    /// Gets the <see cref="NavigationRetention"/> the current page in the specified
    /// region was recorded with.
    /// </summary>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>The current page's retention, or <see langword="null"/> if the region is empty.</returns>
    /// <remarks>After the service is disposed, returns <see langword="null"/> (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    NavigationRetention? GetCurrentRetention(string regionName = DefaultRegionName);

    /// <summary>
    /// Gets the parameter the specified page was most recently activated with
    /// in the specified region.
    /// </summary>
    /// <param name="viewModel">The page instance to look up.</param>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>
    /// The parameter of the page instance's most recent activation — updated
    /// on every activation, including a refresh and a pop-to-existing
    /// reactivation — or <see langword="null"/> if the instance is not on the
    /// region's stack (any more) or was activated without a parameter.
    /// Because the lookup is keyed by the instance, the returned parameter
    /// always belongs to that page, never to whichever page is currently on
    /// top of the stack.
    /// </returns>
    /// <remarks>After the service is disposed, returns <see langword="null"/> (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="viewModel"/> is <see langword="null"/>.</exception>
    object? GetCurrentParameter(INavigationViewModel viewModel, string regionName = DefaultRegionName);

    /// <summary>
    /// Gets a snapshot of the specified region's navigation stack: the
    /// ViewModels of the pages on the stack, ordered bottom-to-top (the
    /// first page navigated to first, the current page last).
    /// </summary>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>
    /// A new list on every call; later navigations do not affect a
    /// snapshot already returned. Empty when the region has no pages.
    /// Only the stack is reported — a page that was popped into the
    /// KeepAlive cache is not part of the stack and is not included.
    /// Intended for breadcrumbs, diagnostics, and state inspection;
    /// the framework's internal stack entries are never exposed.
    /// </returns>
    /// <remarks>After the service is disposed, returns an empty list (the stacks are empty); query methods never throw <see cref="ObjectDisposedException"/>.</remarks>
    IReadOnlyList<INavigationViewModel> GetNavigationStack(string regionName = DefaultRegionName);

    /// <summary>
    /// Gets a snapshot of every region's navigation stack, read at a
    /// single instant.
    /// </summary>
    /// <returns>
    /// One entry per region the service knows, keyed by the region name;
    /// each value is that region's stack ordered bottom-to-top, as in
    /// <see cref="GetNavigationStack(string)"/>. The order of the entries
    /// is unspecified. A new dictionary with new lists on every call;
    /// later navigations do not affect a snapshot already returned.
    /// </returns>
    /// <remarks>
    /// All regions are read under a single lock acquisition, so the
    /// stacks are mutually consistent — unlike reading regions one by
    /// one through <see cref="GetNavigationStack(string)"/>, which can
    /// stitch together stacks from different moments. A navigation that
    /// changes a stack in several steps commits those steps one at a
    /// time, so the picture can still catch such a navigation between
    /// steps; it is always a state the service actually occupied. After
    /// the service is disposed, returns an empty dictionary; query
    /// methods never throw <see cref="ObjectDisposedException"/>.
    /// </remarks>
    IReadOnlyDictionary<string, IReadOnlyList<INavigationViewModel>> GetAllNavigationStacks();

    /// <summary>
    /// Gets whether the calling execution flow is currently inside a page
    /// lifecycle callback of this service.
    /// </summary>
    /// <value>
    /// <see langword="true"/> while this service is invoking a page's navigation
    /// guard, <c>OnNavigatedTo</c> or <c>OnNavigatedFrom</c> on the calling flow
    /// and that invocation has not yet returned; otherwise <see langword="false"/>.
    /// </value>
    /// <remarks>
    /// <para>
    /// This is the same classification the service itself applies: a navigation
    /// call made while this property is <see langword="true"/> is registered as
    /// a callback-originated request instead of executing immediately, and
    /// calling the service's <c>DisposeAsync</c> while it is
    /// <see langword="true"/> is refused with an
    /// <see cref="InvalidOperationException"/> unless disposal cleanup has
    /// already begun, in which case the call returns silently. The answer is a
    /// point-in-time fact about the calling flow only — another flow, or the
    /// same flow after the callback has returned, reads its own answer — so
    /// read it synchronously at the point of decision: a read deferred to
    /// another thread or a later moment describes that flow and moment instead.
    /// </para>
    /// <para>
    /// Event subscribers and property-change notification handlers are not
    /// lifecycle callbacks: the service clears the classification while raising
    /// them, so they read <see langword="false"/>. Unlike the region queries
    /// above, this property reports the calling flow rather than service state;
    /// it never throws, including after the service is disposed.
    /// </para>
    /// </remarks>
    bool IsInLifecycleCallback { get; }

    /// <summary>
    /// Gets whether the calling execution flow is currently inside the
    /// teardown of one of this service's page scopes.
    /// </summary>
    /// <value>
    /// <see langword="true"/> while the container disposal of a page scope
    /// belonging to this service is running on the calling flow — that is,
    /// while a service resolved from a page scope is being disposed through
    /// its <see cref="IDisposable.Dispose"/> or
    /// <see cref="IAsyncDisposable.DisposeAsync"/> by the navigation
    /// service's disposal machinery (a page leaving, a cache clear, or the
    /// service's own cleanup) — and that teardown has not yet returned;
    /// otherwise <see langword="false"/>.
    /// </value>
    /// <remarks>
    /// This is the same classification the service itself applies: calling
    /// the service's <c>DisposeAsync</c> while this property is
    /// <see langword="true"/> returns silently — the call neither joins nor
    /// starts a disposal, because during the service's own cleanup the
    /// disposal operation is inline-waiting for that teardown to return,
    /// and outside a cleanup a whole-service disposal started from inside
    /// one page's teardown has nowhere sensible to land. Like
    /// <see cref="IsInLifecycleCallback"/>, the answer is a point-in-time
    /// fact about the calling flow only, so read it synchronously at the
    /// point of decision; it never throws, including after the service is
    /// disposed.
    /// </remarks>
    bool IsInScopeDisposal { get; }

    // ─────────────────── Navigation Methods (Async) ───────────────────

    /// <summary>
    /// Navigates to the specified ViewModel type.
    /// </summary>
    /// <typeparam name="TViewModel">The target ViewModel type.</typeparam>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="operation">The stack operation. Defaults to <see cref="NavigationOperation.Push"/>.</param>
    /// <param name="retention">What happens to the page when it later leaves. Defaults to <see cref="NavigationRetention.Destroy"/>.</param>
    /// <param name="refreshIfActive">
    /// When <see langword="true"/> and a page of type <typeparamref name="TViewModel"/> is
    /// already the active page, the page is <i>refreshed</i> instead of being a silent
    /// no-op: nothing is pushed and no new page scope is created — the active instance's
    /// activation callbacks run again with the new parameter and
    /// <see cref="RegionNavigated"/> is raised. When the target type is not active this
    /// flag has no effect. This shortcut applies only to a default (<see cref="NavigationOperation.Push"/> + <see cref="NavigationRetention.Destroy"/>) request; an explicit <paramref name="operation"/> or <paramref name="retention"/> takes precedence over it and is always honored. Defaults to <see langword="false"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cooperative cancellation: while this request is still pending, cancellation
    /// withdraws it and throws <see cref="OperationCanceledException"/>. Once the
    /// departing page's <c>OnNavigatedFrom</c> has started, the callback runs to
    /// completion and the departure is no longer interrupted; a cancellation that
    /// arrives afterwards is honored only where the executing step still checks
    /// the token (target resolution, just before the commit), and withdrawing
    /// there re-activates the departing page instead of completing the departure.
    /// </param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the same
    /// page window, vetoed by the current page's leave guard, or discarded because
    /// the service was disposed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="operation"/> or <paramref name="retention"/> is not a
    /// defined <see cref="NavigationOperation"/> / <see cref="NavigationRetention"/> value.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter supplied
    /// for the navigation is not of the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the resolved ViewModel instance already lives on another
    /// region's stack.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <b>Window model.</b> A navigation call registers a <i>request</i>; it does not
    /// execute immediately. A page's lifecycle window runs from its activation until
    /// its <c>OnNavigatedFrom</c> callback completes. Requests registered while a
    /// window is open — from the page's own <c>OnNavigatedTo</c>/<c>OnNavigatedFrom</c>
    /// callbacks, from page code such as button handlers, or from anywhere else —
    /// supersede one another: only the last request registered before the window
    /// closes is executed, and superseded requests never construct a ViewModel.
    /// The executed request's target page is always constructed and runs its full
    /// lifecycle, so callback redirect chains advance one constructed page at a
    /// time. A request registered while the region rests on a page starts that
    /// page's departure immediately.
    /// </para>
    /// <para>
    /// Calls made from within a lifecycle callback return immediately: with
    /// <see langword="true"/> when the request was registered, or with
    /// <see langword="false"/> when the service has already been disposed and
    /// the request was discarded. Their outcome is observable through
    /// <see cref="RegionNavigated"/>. Calls made from anywhere else complete
    /// with the request's own fate as described above.
    /// </para>
    /// <para>
    /// Keep ViewModel constructors lightweight: a page is constructed only when its
    /// request is actually executed. Put initialization work in
    /// <c>OnNavigatedToAsync</c> instead, where the page is guaranteed to be active.
    /// </para>
    /// <para>
    /// Consecutive hops driven by callback-registered requests are bounded by
    /// <see cref="NavigationOptions.MaxNavigationChainLength"/>: a chain that
    /// exceeds it is stopped (the current page stays active) and the stop is
    /// reported through <see cref="SubscriberError"/>, since the requests that
    /// drive such a chain have no awaiting caller to throw to.
    /// </para>
    /// </remarks>
    Task<bool> NavigateToAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel>(
        string regionName = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,

        NavigationRetention retention = NavigationRetention.Destroy,
        bool refreshIfActive = false,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Navigates to the specified ViewModel type with a strongly-typed parameter.
    /// </summary>
    /// <typeparam name="TViewModel">The target ViewModel type.</typeparam>
    /// <typeparam name="TParam">The parameter type.</typeparam>
    /// <param name="parameter">The navigation parameter.</param>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="operation">The stack operation. Defaults to <see cref="NavigationOperation.Push"/>.</param>
    /// <param name="retention">What happens to the page when it later leaves. Defaults to <see cref="NavigationRetention.Destroy"/>.</param>
    /// <param name="refreshIfActive">
    /// When <see langword="true"/> and a page of type <typeparamref name="TViewModel"/> is
    /// already the active page, the page is <i>refreshed</i> with
    /// <paramref name="parameter"/> instead of being a silent no-op: nothing is pushed and
    /// no new page scope is created — the active instance's activation callbacks run again
    /// and <see cref="RegionNavigated"/> is raised. When the target type is not active this
    /// flag has no effect. This shortcut applies only to a default (<see cref="NavigationOperation.Push"/> + <see cref="NavigationRetention.Destroy"/>) request; an explicit <paramref name="operation"/> or <paramref name="retention"/> takes precedence over it and is always honored. Defaults to <see langword="false"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cooperative cancellation: while this request is still pending, cancellation
    /// withdraws it and throws <see cref="OperationCanceledException"/>. Once the
    /// departing page's <c>OnNavigatedFrom</c> has started, the callback runs to
    /// completion and the departure is no longer interrupted; a cancellation that
    /// arrives afterwards is honored only where the executing step still checks
    /// the token (target resolution, just before the commit), and withdrawing
    /// there re-activates the departing page instead of completing the departure.
    /// </param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the same
    /// page window, vetoed by the current page's leave guard, or discarded because
    /// the service was disposed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="operation"/> or <paramref name="retention"/> is not a
    /// defined <see cref="NavigationOperation"/> / <see cref="NavigationRetention"/> value.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter supplied
    /// for the navigation is not of the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the resolved ViewModel instance already lives on another
    /// region's stack.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// See the window-model remarks on
    /// <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>.
    /// </remarks>
    Task<bool> NavigateToAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,

        NavigationRetention retention = NavigationRetention.Destroy,
        bool refreshIfActive = false,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Navigates back to the previous page in the specified region.
    /// </summary>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="cancellationToken">
    /// Cooperative cancellation: while this request is still pending, cancellation
    /// withdraws it and throws <see cref="OperationCanceledException"/>. Once the
    /// departing page's <c>OnNavigatedFrom</c> has started, the token no longer
    /// withdraws the request: a back navigation has no resolution or pre-commit
    /// checkpoint, so the callback runs to completion and the back navigation is
    /// carried out (the awaiting caller still observes
    /// <see cref="OperationCanceledException"/> from its own token). This is
    /// narrower than <c>NavigateToAsync</c>, whose executing hop keeps honoring
    /// the token until it commits.
    /// </param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the same
    /// page window, vetoed by the current page's leave guard, the stack has one or
    /// fewer pages, or the service was disposed.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the page being returned to consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter it was
    /// last activated with — the one this re-activation delivers — is not of
    /// the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// A back request participates in the same window model as
    /// <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>:
    /// a <c>NavigateToAsync</c> request registered later in the same page window
    /// supersedes it, and a back request registered during the current page's
    /// <c>OnNavigatedFrom</c> supersedes the request that started the departure.
    /// </remarks>
    Task<bool> GoBackAsync(string regionName = DefaultRegionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Navigates back to the nearest page of the specified type on the
    /// region's stack, removing every page above it.
    /// </summary>
    /// <typeparam name="TViewModel">The ViewModel type of the target page.</typeparam>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="cancellationToken">
    /// Cooperative cancellation, with the same semantics as
    /// <see cref="GoBackAsync(string, CancellationToken)"/>: cancellation while
    /// the request is still pending withdraws it and throws
    /// <see cref="OperationCanceledException"/>; once the departing page's
    /// <c>OnNavigatedFrom</c> has started, the back navigation is carried out.
    /// </param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the
    /// same page window, vetoed by the current page's leave guard, no page of
    /// the type is on the stack, the nearest such page already is the active
    /// page, or the service was disposed.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter it was
    /// last activated with — the one this re-activation delivers — is not of
    /// the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// <para>
    /// "Nearest" is measured from the top of the stack and the type is the
    /// static type the page was navigated to (the same key the KeepAlive
    /// cache uses), not the ViewModel's runtime type. The pages above the
    /// target leave the stack without running their lifecycle callbacks:
    /// each is deactivated under its own
    /// <see cref="NavigationRetention"/> — a removed page's scope is disposed
    /// (raising <see cref="ViewModelReleased"/>), a <c>KeepAlive</c> page is
    /// moved into the KeepAlive cache. Only the departing page's leave guard
    /// runs, once, before the move; its context describes the target page.
    /// The target page is re-activated under its own stored parameter.
    /// </para>
    /// <para>
    /// Only the stack is searched: an instance sitting in the KeepAlive cache
    /// is not a target. Like <see cref="GoBackAsync(string, CancellationToken)"/>,
    /// the request participates in the same window model as
    /// <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>.
    /// </para>
    /// </remarks>
    Task<bool> GoBackToAsync<TViewModel>(
        string regionName = DefaultRegionName,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Navigates back to the page of the specified type on the region's stack
    /// that the recognition gate claims for the specified parameter,
    /// removing every page above it.
    /// </summary>
    /// <typeparam name="TViewModel">The ViewModel type of the target page.</typeparam>
    /// <typeparam name="TParam">The type of the identifying parameter.</typeparam>
    /// <param name="parameter">
    /// The parameter identifying the target page, through the same
    /// recognition gate as a forward navigation: a page implementing
    /// <see cref="INavigationTargetAware"/> has the final say for its own
    /// entry; any other page is compared by the parameter it was last
    /// activated with.
    /// </param>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="cancellationToken">
    /// Cooperative cancellation, with the same semantics as
    /// <see cref="GoBackAsync(string, CancellationToken)"/>.
    /// </param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded, vetoed by the current
    /// page's leave guard, no page of the type is claimed for the parameter,
    /// the claimed page already is the active page, or the service was
    /// disposed.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter supplied
    /// for the re-activation is not of the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// Candidates are considered from the top of the stack down, without the
    /// <see cref="NavigationRetention.KeepAlive"/> restriction the forward
    /// parameter recognition applies: any page of the type on the stack can
    /// be the target. Unlike a forward navigation, an unrecognized parameter
    /// never creates a page — the request simply completes with
    /// <see langword="false"/>. The target page is re-activated with
    /// <paramref name="parameter"/>, which also becomes its stored parameter.
    /// In every other respect the semantics match
    /// <see cref="GoBackToAsync{TViewModel}(string, CancellationToken)"/>.
    /// </remarks>
    Task<bool> GoBackToAsync<TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Makes the specified page the region's root: every page currently on
    /// the stack is replaced by the target page.
    /// </summary>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="retention">
    /// The <see cref="NavigationRetention"/> the new root page itself is
    /// created with; it takes effect when the root later leaves the stack.
    /// Pages being replaced are deactivated under their own retention.
    /// </param>
    /// <param name="cancellationToken">Cooperative cancellation, with the same semantics as <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>.</param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the
    /// same page window, vetoed by the current page's leave guard, or the
    /// service was disposed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="retention"/> is not a defined
    /// <see cref="NavigationRetention"/> value.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) whose parameter type
    /// does not accept the <see langword="null"/> parameter this overload
    /// navigates with.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the resolved ViewModel instance already lives on another
    /// region's stack.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// Equivalent to <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>
    /// with <see cref="NavigationOperation.Reset"/> and no refresh: the
    /// recognition gate still applies, so when a <c>KeepAlive</c> instance of
    /// the page sits in the cache and is claimed for the (absent) parameter,
    /// it is adopted as the new root instead of constructing a new page.
    /// A request for the page type that is already active is not a no-op:
    /// the stack is still reset around it.
    /// </remarks>
    Task<bool> SetRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel>(
        string regionName = DefaultRegionName,
        NavigationRetention retention = NavigationRetention.Destroy,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Makes the page identified by the specified parameter the region's
    /// root: every page currently on the stack is replaced by it.
    /// </summary>
    /// <param name="parameter">The navigation parameter for the new root page; also drives the KeepAlive recognition gate, exactly as on <see cref="NavigateToAsync{TViewModel, TParam}(TParam, string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>.</param>
    /// <param name="regionName">The target region. Defaults to <c>"MainRegion"</c>.</param>
    /// <param name="retention">
    /// The <see cref="NavigationRetention"/> the new root page itself is
    /// created with; it takes effect when the root later leaves the stack.
    /// Pages being replaced are deactivated under their own retention.
    /// </param>
    /// <param name="cancellationToken">Cooperative cancellation, with the same semantics as <see cref="NavigateToAsync{TViewModel}(string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>.</param>
    /// <returns>
    /// The fate of this request: <see langword="true"/> if it was executed;
    /// <see langword="false"/> if it was superseded by a later request in the
    /// same page window, vetoed by the current page's leave guard, or the
    /// service was disposed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="retention"/> is not a defined
    /// <see cref="NavigationRetention"/> value.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the target ViewModel consumes its parameter through a
    /// strongly-typed lifecycle interface (<see cref="INavigationAware{TParam}"/>
    /// or <see cref="INavigationAwareAsync{TParam}"/>) and the parameter supplied
    /// for the navigation is not of the expected type.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before this
    /// call completes; cancellation while the request is still pending also
    /// withdraws the request.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the resolved ViewModel instance already lives on another
    /// region's stack.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when the service has been disposed.
    /// </exception>
    /// <remarks>
    /// Equivalent to <see cref="NavigateToAsync{TViewModel, TParam}(TParam, string, NavigationOperation, NavigationRetention, bool, CancellationToken)"/>
    /// with <see cref="NavigationOperation.Reset"/> and no refresh.
    /// </remarks>
    Task<bool> SetRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel, TParam>(
        TParam parameter,
        string regionName = DefaultRegionName,
        NavigationRetention retention = NavigationRetention.Destroy,
        CancellationToken cancellationToken = default)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Synchronously removes every covered page of the specified type from
    /// the region's stack.
    /// </summary>
    /// <typeparam name="TViewModel">The ViewModel type of the pages to remove.</typeparam>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>The number of pages removed.</returns>
    /// <exception cref="TimeoutException">
    /// Thrown when the navigation lock cannot be acquired within
    /// <see cref="NavigationOptions.SyncLockTimeout"/> (default 2 seconds).
    /// </exception>
    /// <remarks>
    /// <para>
    /// Only covered pages are removed: the active page is never removed, even
    /// when it matches, and pages above a removed page keep their positions.
    /// Removal is immediate stack surgery, not a navigation: no page's
    /// lifecycle callbacks or leave guard run. Each removed page is
    /// deactivated under its own <see cref="NavigationRetention"/> — a
    /// <see cref="NavigationRetention.Destroy"/> page's scope is disposed
    /// (raising <see cref="ViewModelReleased"/>), a
    /// <see cref="NavigationRetention.KeepAlive"/> page is moved into the
    /// KeepAlive cache, evicting and disposing any previous entry under its
    /// cache key. The KeepAlive cache itself is never searched or modified
    /// beyond such an eviction.
    /// </para>
    /// <para>
    /// The type is the static type the page was navigated to (the same key
    /// the KeepAlive cache uses), not the ViewModel's runtime type.
    /// </para>
    /// <para>
    /// The synchronous disposal path has the same limits as
    /// <see cref="ClearCache(string)"/>: a removed page whose scope contains
    /// a service that only implements <see cref="IAsyncDisposable"/> makes
    /// the DI container throw <see cref="InvalidOperationException"/>
    /// directing the caller to the asynchronous APIs.
    /// </para>
    /// <para>
    /// Serialization: the removal is serialized with navigation state
    /// transitions, but a navigation still in its departure phase (leave
    /// guard consultation, <c>OnNavigatedFrom</c>) does not hold the
    /// navigation lock, so covered pages can be removed while a departure
    /// is in flight; the in-flight navigation then commits against the
    /// stack as it stands at that moment.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called
    /// from within a page lifecycle callback. Call it outside the callback
    /// instead. After the service is disposed, returns 0 without doing
    /// anything; the disposed check runs before the reentrancy check, so
    /// a call from within a callback after disposal has begun returns 0
    /// instead of throwing. (The region name is validated before both, so
    /// an invalid name throws even after disposal.)
    /// </para>
    /// </remarks>
    int Remove<TViewModel>(string regionName = DefaultRegionName)
        where TViewModel : INavigationViewModel;

    /// <summary>
    /// Synchronously removes the covered pages of the specified type that the
    /// recognition gate claims for the specified parameter from the region's
    /// stack.
    /// </summary>
    /// <typeparam name="TViewModel">The ViewModel type of the pages to remove.</typeparam>
    /// <typeparam name="TParam">The type of the identifying parameter.</typeparam>
    /// <param name="parameter">
    /// The parameter identifying the pages to remove, through the same
    /// recognition gate as a forward navigation: a page implementing
    /// <see cref="INavigationTargetAware"/> has the final say for its own
    /// entry; any other page is compared by the parameter it was last
    /// activated with.
    /// </param>
    /// <param name="regionName">The navigation region. Defaults to <c>"MainRegion"</c>.</param>
    /// <returns>The number of pages removed.</returns>
    /// <exception cref="TimeoutException">
    /// Thrown when the navigation lock cannot be acquired within
    /// <see cref="NavigationOptions.SyncLockTimeout"/> (default 2 seconds).
    /// </exception>
    /// <remarks>
    /// Every claimed page is removed (recognition here selects a set, not a
    /// single target). In every other respect the semantics match
    /// <see cref="Remove{TViewModel}(string)"/>.
    /// </remarks>
    int Remove<TViewModel, TParam>(TParam parameter, string regionName = DefaultRegionName)
        where TViewModel : INavigationViewModel;

    // ──────────────── Cache Management (Sync then Async) ────────────────

    /// <summary>
    /// Synchronously clears the KeepAlive cache for the specified region.
    /// </summary>
    /// <param name="regionName">The navigation region to clear.</param>
    /// <exception cref="TimeoutException">
    /// Thrown when the navigation lock cannot be acquired within
    /// <see cref="NavigationOptions.SyncLockTimeout"/> (default 2 seconds).
    /// </exception>
    /// <remarks>
    /// <para>
    /// Page scopes still referenced by a navigation stack are deferred for disposal
    /// until their last reference is removed.
    /// </para>
    /// <para>
    /// The synchronous path disposes page scopes via <see cref="IDisposable.Dispose"/>.
    /// If a page scope contains a service that only implements
    /// <see cref="IAsyncDisposable"/>, the DI container throws
    /// <see cref="InvalidOperationException"/> directing the caller to the asynchronous
    /// APIs. Use <see cref="ClearCacheAsync"/> when pages need asynchronous cleanup.
    /// </para>
    /// <para>
    /// Lifecycle contract: only cached pages no longer referenced by the navigation
    /// stack have their lifecycle tokens cancelled; the token of a still-active page
    /// is left untouched. This method does NOT wait for in-flight async lifecycle
    /// callbacks (e.g. a running <c>OnNavigatedFromAsync</c>) to complete. Callers
    /// must ensure their callbacks observe cancellation promptly. Use
    /// <see cref="ClearCacheAsync"/> to wait for in-flight callbacks with a timeout.
    /// </para>
    /// <para>
    /// This method blocks until any in-flight navigation transition releases the
    /// navigation lock, for at most <see cref="NavigationOptions.SyncLockTimeout"/>.
    /// Prefer <see cref="ClearCacheAsync"/> on UI threads to avoid
    /// stalling the interface.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback (e.g. <c>OnNavigatedToAsync</c> or
    /// <c>OnNavigatedFromAsync</c>). Call it outside the callback instead.
    /// </para>
    /// <para>
    /// After the service is disposed, this is a silent no-op; the disposed
    /// check runs before the reentrancy check, so a call from within a
    /// page lifecycle callback after disposal has begun is a silent no-op
    /// instead of throwing. (The region name is validated before both, so
    /// an invalid name throws even after disposal.)
    /// </para>
    /// </remarks>
    void ClearCache(string regionName);

    /// <summary>
    /// Synchronously clears the KeepAlive cache for all regions.
    /// </summary>
    /// <exception cref="TimeoutException">
    /// Thrown when the navigation lock cannot be acquired within
    /// <see cref="NavigationOptions.SyncLockTimeout"/> (default 2 seconds).
    /// </exception>
    /// <remarks>
    /// <para>
    /// Page scopes still referenced by navigation stacks are deferred for disposal
    /// until their last reference is removed.
    /// </para>
    /// <para>
    /// The synchronous path disposes page scopes via <see cref="IDisposable.Dispose"/>.
    /// If a page scope contains a service that only implements
    /// <see cref="IAsyncDisposable"/>, the DI container throws
    /// <see cref="InvalidOperationException"/> directing the caller to the asynchronous
    /// APIs. Use <see cref="ClearAllCacheAsync"/> when pages need asynchronous cleanup.
    /// </para>
    /// <para>
    /// This method blocks until any in-flight navigation transition releases the
    /// navigation lock, for at most <see cref="NavigationOptions.SyncLockTimeout"/>.
    /// Prefer <see cref="ClearAllCacheAsync"/> on UI threads to avoid
    /// stalling the interface.
    /// </para>
    /// <para>
    /// Lifecycle contract: only cached pages no longer referenced by the navigation
    /// stack have their lifecycle tokens cancelled; the token of a still-active page
    /// is left untouched. This method does NOT wait for in-flight async lifecycle
    /// callbacks to complete. Use <see cref="ClearAllCacheAsync"/> to wait for
    /// in-flight callbacks with a timeout.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback. Call it outside the callback instead.
    /// </para>
    /// <para>
    /// After the service is disposed, this is a silent no-op; the disposed
    /// check runs first, so a call from within a page lifecycle callback
    /// after disposal has begun is a silent no-op instead of throwing.
    /// </para>
    /// </remarks>
    void ClearAllCache();

    /// <summary>
    /// Asynchronously clears the KeepAlive cache for the specified region,
    /// preferring <see cref="IAsyncDisposable.DisposeAsync"/> when available.
    /// </summary>
    /// <param name="regionName">The navigation region to clear.</param>
    /// <remarks>
    /// <para>
    /// Behavior: the region's cached entries are removed first. The lifecycle
    /// tokens of removed pages that are no longer referenced by a navigation
    /// stack are cancelled, and the method waits for their in-flight async
    /// lifecycle callbacks to complete — up to
    /// <see cref="NavigationOptions.DisposalGateTimeout"/> (default 5 seconds) —
    /// before releasing their page scopes. A page whose in-flight gate
    /// already timed out once during navigation is not waited on again:
    /// its scope is released as after any gate timeout. A callback that ignores cancellation
    /// cannot block the clearing: on timeout, a <see cref="TimeoutException"/>
    /// is reported through <see cref="SubscriberError"/> and the scopes are
    /// released anyway. Page scopes still referenced by a navigation stack are
    /// deferred for disposal until their last reference is removed. Scope
    /// disposal failures are collected and rethrown to the caller (a single
    /// failure as-is, several wrapped in an <see cref="AggregateException"/>).
    /// <see cref="RegionCacheCleared"/> is raised only when at least one entry
    /// was actually removed.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback (e.g. <c>OnNavigatedFromAsync</c>).
    /// Call it outside the callback instead.
    /// </para>
    /// <para>
    /// After the service is disposed, this is a silent no-op; the disposed
    /// check runs before the reentrancy check, so a call from within a
    /// page lifecycle callback after disposal has begun is a silent no-op
    /// instead of throwing. (The region name is validated before both, so
    /// an invalid name throws even after disposal.)
    /// </para>
    /// </remarks>
    ValueTask ClearCacheAsync(string regionName);

    /// <summary>
    /// Asynchronously clears the KeepAlive cache for all regions,
    /// preferring <see cref="IAsyncDisposable.DisposeAsync"/> when available.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Behavior: as <see cref="ClearCacheAsync(string)"/>, applied to every
    /// region: the cached entries are removed first, the method waits for the
    /// removed pages' in-flight async lifecycle callbacks (up to
    /// <see cref="NavigationOptions.DisposalGateTimeout"/>, default 5 seconds)
    /// before releasing their page scopes, a gate timeout is reported through
    /// <see cref="SubscriberError"/> and the scopes are released anyway, and
    /// scope disposal failures are collected and rethrown to the caller. A page
    /// whose in-flight gate already timed out once during navigation is not
    /// waited on again: its scope is released as after any gate timeout.
    /// <see cref="RegionCacheCleared"/> is raised for each region from which at
    /// least one entry was actually removed.
    /// </para>
    /// <para>
    /// Reentrancy: throws <see cref="InvalidOperationException"/> if called from
    /// within a page lifecycle callback. Call it outside the callback instead.
    /// </para>
    /// <para>
    /// After the service is disposed, this is a silent no-op; the disposed
    /// check runs first, so a call from within a page lifecycle callback
    /// after disposal has begun is a silent no-op instead of throwing.
    /// </para>
    /// </remarks>
    ValueTask ClearAllCacheAsync();
}
