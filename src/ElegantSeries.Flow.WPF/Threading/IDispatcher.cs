namespace ElegantSeries.Flow.WPF.Threading;

/// <summary>
/// WPF UI-thread marshaling abstraction. Extends
/// <see cref="ElegantSeries.Flow.Threading.IDispatcher"/> so dispatchers also satisfy the
/// shared host logic in <c>ElegantSeries.Flow</c>; existing code
/// referencing this type keeps compiling unchanged.
/// </summary>
/// <remarks>
/// Abstracted (rather than using <c>System.Windows.Threading.Dispatcher</c>
/// directly) so host behavior can be unit tested without a running WPF
/// application. Production code should use <see cref="WpfDispatcher"/>.
/// </remarks>
public interface IDispatcher : ElegantSeries.Flow.Threading.IDispatcher
{
}
