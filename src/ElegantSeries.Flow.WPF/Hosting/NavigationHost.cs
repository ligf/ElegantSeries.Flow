using System.Windows;
using System.Windows.Controls;
using ElegantSeries.Flow.Hosting;
using ElegantSeries.Flow.Locating;
using ElegantSeries.Flow.Navigation;
using ElegantSeries.Flow.WPF.Locating;
using ElegantSeries.Flow.WPF.Threading;

using static ElegantSeries.Flow.Navigation.NavigationDefaults;

namespace ElegantSeries.Flow.WPF.Hosting;

/// <summary>
/// A <see cref="ContentControl"/> that displays the active view for a navigation region.
/// </summary>
/// <remarks>
/// <para>
/// Set <see cref="RegionName"/>, <see cref="NavigationService"/>, and
/// <see cref="ViewLocator"/> (in XAML or code), then navigate with the core
/// <see cref="INavigationService"/>: the host listens to
/// <see cref="INavigationService.RegionNavigated"/>, creates the registered view
/// via the <see cref="ViewLocator"/>, assigns the ViewModel as
/// <see cref="FrameworkElement.DataContext"/>, and shows it as <see cref="ContentControl.Content"/>.
/// </para>
/// <para>
/// The navigation service may raise events on a thread-pool thread; all UI work
/// is marshaled to the UI thread automatically.
/// </para>
/// <para>
/// View caching: views are cached per ViewModel instance with a weak reference to
/// the ViewModel, so KeepAlive navigation reuses the existing view for free and
/// non-KeepAlive views become collectible together with their ViewModel. No
/// manual cache cleanup is needed.
/// </para>
/// <para>
/// Failure handling: if creating or displaying a view fails (the <see cref="ViewLocator"/> is not
/// set, the ViewModel type is not registered, or the view factory throws; showing a
/// view runs its own initialization, and clearing runs the outgoing view's code), the host
/// keeps showing the previous content and calls <see cref="OnViewCreationFailed"/>
/// (except a clear failure when no page has been shown, which has no page to
/// attribute it to and is swallowed unreported).
/// Override it to log or surface the error.
/// </para>
/// <para>
/// Lifetime: the navigation service is typically a singleton while the host is a
/// view. Call <see cref="Dispose"/> (e.g. when the containing window closes) to
/// unsubscribe from the service; otherwise the event subscription keeps the host
/// alive. Unlike the Avalonia host, this host does not unsubscribe when it is
/// removed from the visual tree — there is no detach handling, so a host that is
/// removed without being disposed stays subscribed (and alive).
/// </para>
/// </remarks>
public class NavigationHost : ContentControl, IDisposable
{
    /// <summary>
    /// Identifies the <see cref="RegionName"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty RegionNameProperty =
        DependencyProperty.Register(
            nameof(RegionName),
            typeof(string),
            typeof(NavigationHost),
            new PropertyMetadata(DefaultRegionName, OnRegionNameChanged));

    /// <summary>
    /// Identifies the <see cref="NavigationService"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty NavigationServiceProperty =
        DependencyProperty.Register(
            nameof(NavigationService),
            typeof(INavigationService),
            typeof(NavigationHost),
            new PropertyMetadata(null, OnNavigationServiceChanged));

    /// <summary>
    /// Identifies the <see cref="ViewLocator"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ViewLocatorProperty =
        DependencyProperty.Register(
            nameof(ViewLocator),
            typeof(IViewLocator),
            typeof(NavigationHost),
            new PropertyMetadata(null, OnViewLocatorChanged));

    private readonly NavigationHostController<FrameworkElement> _controller;
    private volatile bool _disposed;

    // Mirrors RegionNameProperty in a plain field: the navigation service may raise
    // events on a thread-pool thread, and DependencyObject.GetValue must only be
    // called on the UI thread. The callback below runs on the UI thread; volatile
    // keeps the write visible to event threads.
    private volatile string _regionName = DefaultRegionName;

    /// <summary>
    /// Initializes a new instance of the <see cref="NavigationHost"/> class
    /// using the WPF dispatcher.
    /// </summary>
    public NavigationHost()
        : this(new WpfDispatcher())
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NavigationHost"/> class
    /// using the specified dispatcher. For subclasses (e.g. tests).
    /// </summary>
    /// <param name="dispatcher">The dispatcher used to marshal UI updates.</param>
    /// <exception cref="ArgumentNullException"><paramref name="dispatcher"/> is <see langword="null"/>.</exception>
    protected NavigationHost(ElegantSeries.Flow.Threading.IDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        _controller = new NavigationHostController<FrameworkElement>(
            dispatcher,
            regionNameProvider: () => _regionName,
            viewFactory: CreateView,
            showView: (view, viewModel) =>
            {
                view.DataContext = viewModel;
                Content = view;
            },
            clearView: () => Content = null,
            onViewCreationFailed: (viewModel, exception) => OnViewCreationFailed(viewModel, exception));
    }

    /// <summary>
    /// Gets or sets the navigation region this host displays. Defaults to <c>"MainRegion"</c>.
    /// Only <see cref="INavigationService.RegionNavigated"/> events for this region are handled.
    /// Changing the value immediately re-displays the new region's current page
    /// (or clears the host when the region is empty), so it can be data-bound.
    /// </summary>
    /// <exception cref="ArgumentNullException">The assigned value is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The host has been disposed.</exception>
    public string RegionName
    {
        get => ((string?)GetValue(RegionNameProperty) ?? DefaultRegionName).Trim();
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetValue(RegionNameProperty, value ?? throw new ArgumentNullException(nameof(value)));
        }
    }

    /// <summary>
    /// Gets or sets the navigation service to observe. Setting a new service
    /// unsubscribes from the previous one; setting <see langword="null"/> detaches.
    /// This is a dependency property, so it can be data-bound.
    /// </summary>
    /// <remarks>
    /// Detaching (setting <see langword="null"/>) keeps the last presented
    /// content — the host is not cleared. Attaching a service whose region
    /// currently has no page clears the host.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The host has been disposed.</exception>
    public INavigationService? NavigationService
    {
        get => (INavigationService?)GetValue(NavigationServiceProperty);
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetValue(NavigationServiceProperty, value);
        }
    }

    /// <summary>
    /// Gets or sets the view locator used to create views for navigated ViewModels.
    /// This is a dependency property, so it can be data-bound.
    /// </summary>
    /// <remarks>
    /// Must be set before navigation occurs. If a navigation event arrives while
    /// this is <see langword="null"/>, the failure is reported through
    /// <see cref="OnViewCreationFailed"/> as an <see cref="InvalidOperationException"/>.
    /// (It cannot be thrown to the caller: the navigation service isolates event
    /// subscribers and swallows their exceptions by design, so the hook is the
    /// observable channel.)
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The host has been disposed.</exception>
    public IViewLocator? ViewLocator
    {
        get => (IViewLocator?)GetValue(ViewLocatorProperty);
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetValue(ViewLocatorProperty, value);
        }
    }

    /// <summary>
    /// Called when creating or displaying a view fails for a page: view
    /// creation failed (the ViewModel type is not registered, or the view
    /// factory threw), showing the view threw (assigning its DataContext runs
    /// the view's own initialization), or clearing the previous view threw.
    /// The host keeps showing the previous content. A clear failure when no
    /// page has been shown is not reported: there is no page to attribute
    /// it to.
    /// </summary>
    /// <param name="viewModel">The ViewModel the failure belongs to: the page no view could be created or shown for, or — for a clear failure — the page the host most recently showed.</param>
    /// <param name="exception">
    /// The failure. An <see cref="InvalidOperationException"/> whose message names
    /// <see cref="ViewLocator"/> indicates missing host configuration; any other
    /// exception comes from the view factory or the view's own code.
    /// </param>
    /// <remarks>
    /// Runs on the UI thread. The default implementation does nothing. Override to
    /// log or record the error. Exceptions thrown by an override are swallowed by
    /// design — this hook is the terminal failure channel — so record the failure
    /// inside the override instead of rethrowing it.
    /// </remarks>
    protected virtual void OnViewCreationFailed(INavigationViewModel viewModel, Exception exception)
    {
    }

    /// <summary>
    /// Unsubscribes from the navigation service. Safe to call multiple times,
    /// from any thread: it never touches the dependency-property system, and
    /// property values are left as they are. Setting any host property after
    /// disposal throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Close (not Detach): a property change already in flight on the UI
        // thread may still call Attach after this returns, and it must not
        // re-subscribe a disposed host.
        _controller.Close();
    }

    private FrameworkElement CreateView(ViewCreationContext context)
    {
        if (ViewLocator is null)
        {
            throw new InvalidOperationException(
                $"NavigationHost for region '{_regionName}' cannot display a page because {nameof(ViewLocator)} is not set. " +
                $"Assign an {nameof(IViewLocator)} (for example via services.AddElegantSeriesFlowViews()) before navigating.");
        }

        return ViewLocator.CreateView(context);
    }

    private static void OnRegionNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Runs on the UI thread (dependency properties have thread affinity).
        var host = (NavigationHost)d;
        // Mirror the service's region-name normalization (trimmed, ordinal)
        // so the event filter compares the same spelling the service uses.
        host._regionName = ((string?)e.NewValue ?? DefaultRegionName).Trim();
        host._controller.Refresh();
    }

    private static void OnNavigationServiceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Runs on the UI thread (dependency properties have thread affinity).
        // Post-dispose changes (e.g. a stale binding update) are ignored;
        // explicit code-behind sets after dispose still fail fast via the
        // CLR setter's ObjectDisposedException.
        var host = (NavigationHost)d;
        if (host._disposed)
        {
            return;
        }

        host._controller.Detach();
        if (e.NewValue is INavigationService service)
        {
            host._controller.Attach(service);
        }

        // The host reflects its region: show the current page immediately
        // instead of waiting for the next navigation event.
        host._controller.Refresh();
    }

    private static void OnViewLocatorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Runs on the UI thread (dependency properties have thread affinity).
        // Views can now be created (or can no longer be created): re-display
        // the region's current page.
        ((NavigationHost)d)._controller.Refresh();
    }
}
