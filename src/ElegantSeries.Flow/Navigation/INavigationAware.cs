namespace ElegantSeries.Flow.Navigation;

/// <summary>
/// Implement this interface on a ViewModel to receive navigation lifecycle callbacks.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle callbacks are invoked synchronously during the navigation transition.
/// Implementations should return quickly and avoid throwing: a throwing callback
/// does not interrupt the other callbacks of the same phase, but its exception is
/// collected and rethrown after the phase completes — a single exception as-is,
/// multiple exceptions as an <see cref="AggregateException"/>.
/// </para>
/// <para>
/// When a ViewModel implements <see cref="INavigationAwareAsync"/>, the asynchronous
/// callbacks are used <i>instead of</i> these: implement only one of the two interfaces.
/// </para>
/// <para>
/// Do not perform dialogs, I/O, long-running computations, or synchronously wait
/// for async operations inside these callbacks. Schedule such work after the
/// navigation completes and handle any exceptions independently.
/// </para>
/// </remarks>
public interface INavigationAware
{
    /// <summary>
    /// Called when the ViewModel becomes the active page in its region.
    /// </summary>
    /// <param name="parameter">
    /// The navigation parameter passed by the caller, or <see langword="null"/> if none was provided.
    /// </param>
    void OnNavigatedTo(object? parameter);

    /// <summary>
    /// Called when the ViewModel is being navigated away from.
    /// </summary>
    /// <remarks>
    /// To perform async confirmation before leaving (e.g., "save changes?"),
    /// implement <see cref="INavigationGuard"/> instead.
    /// </remarks>
    void OnNavigatedFrom();

    /// <summary>
    /// Delivers a navigation parameter to the callback that owns it. This is
    /// the navigation service's dispatch entry point: the default
    /// implementation forwards to <see cref="OnNavigatedTo(object?)"/>, and
    /// <see cref="INavigationAware{TParam}"/> replaces it with an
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
    void DeliverNavigationParameter(object? parameter)
        => OnNavigatedTo(parameter);
}

/// <summary>
/// Strongly-typed variant of <see cref="INavigationAware"/> that provides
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
public interface INavigationAware<in TParam> : INavigationAware
{
    /// <summary>
    /// Called when the ViewModel becomes the active page with a strongly-typed parameter.
    /// </summary>
    /// <param name="parameter">The strongly-typed navigation parameter.</param>
    void OnNavigatedTo(TParam parameter);

    /// <inheritdoc />
    void INavigationAware.OnNavigatedTo(object? parameter)
    {
        if (parameter is TParam typed)
        {
            OnNavigatedTo(typed);
        }
        else if (parameter is null && default(TParam) is null)
        {
            OnNavigatedTo(default!);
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
    void INavigationAware.DeliverNavigationParameter(object? parameter)
    {
        if (parameter is TParam typed)
        {
            OnNavigatedTo(typed);
        }
        else if (parameter is null && default(TParam) is null)
        {
            OnNavigatedTo(default!);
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
