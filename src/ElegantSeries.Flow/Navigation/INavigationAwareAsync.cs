namespace ElegantSeries.Flow.Navigation;

/// <summary>
/// Optional asynchronous variant of <see cref="INavigationAware"/> for ViewModels that
/// need to perform asynchronous work during navigation lifecycle transitions
/// (loading data, opening connections, awaiting confirmation).
/// </summary>
/// <remarks>
/// <para>
/// When a ViewModel implements this interface, the navigation service awaits these
/// callbacks <i>instead of</i> the synchronous <see cref="INavigationAware"/> ones.
/// Implement only one of the two interfaces per ViewModel.
/// </para>
/// <para>
/// The callbacks run outside the navigation locks, in transition order:
/// <c>OnNavigatedFromAsync</c> → page-scope disposal → <c>OnNavigatedToAsync</c> → events.
/// A callback that throws does not abort the transition: the exception is collected and
/// rethrown after the transition completes (a single exception as-is, several wrapped
/// in an <see cref="AggregateException"/>).
/// </para>
/// <para>
/// The <see cref="CancellationToken"/> passed to these callbacks is cancelled when the
/// page leaves the active position (covered by another page, popped, replaced, or
/// cleared) — even if the callback is still running. ViewModels must honor the token:
/// stop touching the page's dependencies once it fires. The navigation service waits
/// for an in-flight async callback to complete (up to
/// <see cref="NavigationOptions.DisposalGateTimeout"/>, 5 seconds by default) before
/// releasing the page scope; a callback that ignores cancellation cannot block
/// navigation forever,
/// but the scope <i>will</i> be released while it is still running. If such an abandoned
/// callback throws a non-cancellation exception after the navigation it belonged to
/// has completed, the exception can no longer be delivered to a navigation caller
/// and is reported through <see cref="INavigationService.SubscriberError"/> instead.
/// </para>
/// </remarks>
public interface INavigationAwareAsync
{
    /// <summary>
    /// Called when the ViewModel becomes the active page in its region.
    /// </summary>
    /// <param name="parameter">
    /// The navigation parameter passed by the caller, or <see langword="null"/> if none was provided.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancelled when the page leaves the active position. Honor it: stop using the
    /// page's dependencies once it fires.
    /// </param>
    Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Called when the ViewModel is being navigated away from.
    /// </summary>
    /// <param name="cancellationToken">
    /// Already cancelled (the page is leaving). A well-behaved implementation returns
    /// promptly.
    /// </param>
    Task OnNavigatedFromAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Delivers a navigation parameter to the callback that owns it. This is
    /// the navigation service's dispatch entry point: the default
    /// implementation forwards to <see cref="OnNavigatedToAsync(object?, CancellationToken)"/>,
    /// and <see cref="INavigationAwareAsync{TParam}"/> replaces it with an
    /// implementation that forwards to the strongly-typed callback (or throws
    /// <see cref="ArgumentException"/> on a type mismatch). Routing the
    /// dispatch through this member is what makes the typed contract hold
    /// even when a ViewModel class also declares the untyped callback, which
    /// would shadow the typed interface's default implementation of that
    /// callback.
    /// </summary>
    /// <remarks>
    /// Do not implement or call this method directly; it exists so the
    /// navigation service can dispatch without relying on the untyped
    /// callback's default implementation.
    /// </remarks>
    /// <param name="parameter">
    /// The navigation parameter passed by the caller, or <see langword="null"/> if none was provided.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancelled when the page leaves the active position.
    /// </param>
    Task DeliverNavigationParameterAsync(object? parameter, CancellationToken cancellationToken = default)
        => OnNavigatedToAsync(parameter, cancellationToken);
}

/// <summary>
/// Strongly-typed variant of <see cref="INavigationAwareAsync"/> that provides
/// compile-time type safety for navigation parameters.
/// </summary>
/// <typeparam name="TParam">The expected type of the navigation parameter.</typeparam>
/// <remarks>
/// The navigation service dispatches to this typed callback whenever the
/// ViewModel implements this interface and the navigation parameter matches
/// <typeparamref name="TParam"/> — even when the class also implements the
/// untyped callback, which then does not receive the parameter. A parameter
/// that does not match <typeparamref name="TParam"/> throws
/// <see cref="ArgumentException"/> instead of reaching either callback.
/// </remarks>
public interface INavigationAwareAsync<in TParam> : INavigationAwareAsync
{
    /// <summary>
    /// Called when the ViewModel becomes the active page with a strongly-typed parameter.
    /// </summary>
    /// <param name="parameter">The strongly-typed navigation parameter.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the page leaves the active position. Honor it: stop using the
    /// page's dependencies once it fires.
    /// </param>
    Task OnNavigatedToAsync(TParam parameter, CancellationToken cancellationToken = default);

    /// <inheritdoc />
    async Task INavigationAwareAsync.OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
    {
        if (parameter is TParam typed)
        {
            await OnNavigatedToAsync(typed, cancellationToken).ConfigureAwait(false);
        }
        else if (parameter is null && default(TParam) is null)
        {
            await OnNavigatedToAsync(default!, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException(
                $"Navigation parameter type mismatch: expected {typeof(TParam).Name}, " +
                $"but got {parameter?.GetType().Name ?? "null"}.",
                nameof(parameter));
        }
    }

    /// <inheritdoc />
    async Task INavigationAwareAsync.DeliverNavigationParameterAsync(object? parameter, CancellationToken cancellationToken)
    {
        if (parameter is TParam typed)
        {
            await OnNavigatedToAsync(typed, cancellationToken).ConfigureAwait(false);
        }
        else if (parameter is null && default(TParam) is null)
        {
            await OnNavigatedToAsync(default!, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException(
                $"Navigation parameter type mismatch: expected {typeof(TParam).Name}, " +
                $"but got {parameter?.GetType().Name ?? "null"}.",
                nameof(parameter));
        }
    }
}
