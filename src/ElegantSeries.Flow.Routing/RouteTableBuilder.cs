using System.Diagnostics.CodeAnalysis;
using ElegantSeries.Flow.Navigation;
using static ElegantSeries.Flow.Navigation.NavigationDefaults;

namespace ElegantSeries.Flow.Routing;

/// <summary>
/// Builds a <see cref="RouteTable"/> from explicit registrations.
/// Registration order is the match priority: when several patterns
/// could match a URI, the one registered first wins.
/// </summary>
/// <remarks>
/// A pattern is a <c>/</c>-separated list of segments; a segment is
/// either a literal (matched with
/// <see cref="StringComparison.OrdinalIgnoreCase"/>) or a whole-segment
/// placeholder <c>{name}</c> that captures the segment's text. A
/// placeholder name starts with a Unicode letter (in the Basic
/// Multilingual Plane) or <c>_</c> and continues with Unicode
/// letters, digits, or <c>_</c> — it is not restricted to ASCII.
/// Placeholder names are case-sensitive, so
/// <c>{id}</c> and <c>{Id}</c> are two different placeholders.
/// Patterns are matched against the percent-decoded segments of the
/// URI, and the pattern text itself is not decoded: write literals in
/// their decoded form (<c>café</c>, not <c>caf%C3%A9</c>). A literal
/// containing <c>?</c> or <c>#</c> can only be matched by a URI
/// carrying the percent-encoded form (for example <c>a%3Fb</c>),
/// because those two characters are structural in a URI — one
/// starts the query, the other the fragment.
/// All registration arguments are validated when they are registered —
/// a malformed pattern, an invalid region (null, empty, or
/// whitespace-only), or an undefined operation/retention value fails
/// here, at startup, not at navigation time, with the same exception
/// type the navigation entry point itself would throw for that value. The
/// region is normalized by trimming, exactly as the navigation service
/// normalizes it on every call. The empty
/// pattern (<see langword="&quot;&quot;"/> or <c>"/"</c>) registers
/// the root route. The builder itself is not thread-safe; it is a
/// registration-phase object.
/// </remarks>
public sealed class RouteTableBuilder
{
    private readonly List<RouteEntry> _entries = [];

    /// <summary>
    /// Registers a route that navigates to
    /// <typeparamref name="TViewModel"/> without a parameter.
    /// </summary>
    /// <param name="pattern">The route pattern, e.g.
    /// <c>"orders/{id}"</c>.</param>
    /// <param name="region">The region the navigation targets. The URI
    /// never carries a region; it is a property of the
    /// registration.</param>
    /// <param name="operation">The stack operation the navigation
    /// performs.</param>
    /// <param name="retention">What happens to the page when it later
    /// leaves the stack.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pattern"/>
    /// is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern"/>
    /// is malformed (unbalanced braces, an illegal or duplicated
    /// placeholder name, or a placeholder that does not span the whole
    /// segment).</exception>
    /// <exception cref="ArgumentNullException"><paramref name="region"/>
    /// is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="region"/> is
    /// empty or whitespace-only.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="operation"/> or <paramref name="retention"/> is
    /// not a defined value.</exception>
    public RouteTableBuilder Map<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel>(
        string pattern,
        string region = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,
        NavigationRetention retention = NavigationRetention.Destroy)
        where TViewModel : INavigationViewModel
    {
        var segments = ParsePattern(pattern);
        region = ValidateRegistration(region, operation, retention);
        _entries.Add(new RouteEntry(segments,
            (navigation, _, cancellationToken) =>
                navigation.NavigateToAsync<TViewModel>(region, operation, retention, refreshIfActive: false, cancellationToken)));
        return this;
    }

    /// <summary>
    /// Registers a route that navigates to
    /// <typeparamref name="TViewModel"/> with a parameter produced by
    /// <paramref name="parameterFactory"/> from the match (captured
    /// placeholder values and query values). The factory runs once per
    /// navigation, synchronously, before the navigation call; an
    /// exception it throws reaches the navigation caller unwrapped.
    /// </summary>
    /// <param name="pattern">The route pattern, e.g.
    /// <c>"orders/{id}"</c>.</param>
    /// <param name="parameterFactory">Turns a <see cref="RouteMatch"/>
    /// into the navigation parameter. May return null.</param>
    /// <param name="region">The region the navigation targets.</param>
    /// <param name="operation">The stack operation the navigation
    /// performs.</param>
    /// <param name="retention">What happens to the page when it later
    /// leaves the stack.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pattern"/>
    /// or <paramref name="parameterFactory"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern"/>
    /// is malformed (see the other overload).</exception>
    /// <exception cref="ArgumentNullException"><paramref name="region"/>
    /// is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="region"/> is
    /// empty or whitespace-only.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="operation"/> or <paramref name="retention"/> is
    /// not a defined value.</exception>
    public RouteTableBuilder Map<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel, TParam>(
        string pattern,
        Func<RouteMatch, TParam> parameterFactory,
        string region = DefaultRegionName,
        NavigationOperation operation = NavigationOperation.Push,
        NavigationRetention retention = NavigationRetention.Destroy)
        where TViewModel : INavigationViewModel
    {
        ArgumentNullException.ThrowIfNull(parameterFactory);
        var segments = ParsePattern(pattern);
        region = ValidateRegistration(region, operation, retention);
        _entries.Add(new RouteEntry(segments,
            (navigation, match, cancellationToken) =>
                navigation.NavigateToAsync<TViewModel, TParam>(parameterFactory(match), region, operation, retention, refreshIfActive: false, cancellationToken)));
        return this;
    }

    /// <summary>
    /// Snapshots the registrations into an immutable
    /// <see cref="RouteTable"/>. The builder stays usable afterwards;
    /// routes registered later do not affect tables already built.
    /// </summary>
    public RouteTable Build() => new([.. _entries]);

    // Mirrors the navigation entry point's argument rules
    // (NavigationService.NavigateIntentAsync), so a registration that
    // would fail on every navigation fails here instead, with the same
    // exception types. The region check has the same shape as Core's
    // private NormalizeRegionName; the enum checks copy Core's
    // exhaustive member tests rather than Enum.IsDefined, so a future
    // enum member is rejected in both places until both are updated.
    // Returns the normalized (trimmed) region name.
    private static string ValidateRegistration(
        string region, NavigationOperation operation, NavigationRetention retention)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        if (operation is not (NavigationOperation.Push or NavigationOperation.Replace or NavigationOperation.Reset))
        {
            throw new ArgumentOutOfRangeException(
                nameof(operation),
                operation,
                "The operation must be a defined NavigationOperation value (Push, Replace or Reset).");
        }

        if (retention is not (NavigationRetention.Destroy or NavigationRetention.KeepAlive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(retention),
                retention,
                "The retention must be a defined NavigationRetention value (Destroy or KeepAlive).");
        }

        return region.Trim();
    }

    private static RouteSegment[] ParsePattern(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (pattern.Length > 0 && string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException(
                "Route pattern must not be whitespace (use \"\" or \"/\" for the root route).",
                nameof(pattern));
        }

        var parts = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new RouteSegment[parts.Length];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Contains('{') || part.Contains('}'))
            {
                if (part.Length < 3 || part[0] != '{' || part[^1] != '}' ||
                    part.IndexOf('{', 1) >= 0 || part.LastIndexOf('}', part.Length - 2) >= 0)
                {
                    throw new ArgumentException(
                        $"Route pattern segment '{part}' is malformed: a placeholder must span the whole segment as {{name}}.",
                        nameof(pattern));
                }

                var name = part[1..^1];
                if (!IsValidPlaceholderName(name))
                {
                    throw new ArgumentException(
                        $"Route pattern placeholder name '{name}' is not a valid identifier (letter or underscore first, then letters, digits or underscores).",
                        nameof(pattern));
                }

                if (!names.Add(name))
                {
                    throw new ArgumentException(
                        $"Route pattern '{pattern}' uses the placeholder name '{name}' more than once.",
                        nameof(pattern));
                }

                segments[i] = RouteSegment.Placeholder(name);
            }
            else
            {
                segments[i] = RouteSegment.Literal(part);
            }
        }

        return segments;
    }

    private static bool IsValidPlaceholderName(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            if (!(char.IsLetterOrDigit(name[i]) || name[i] == '_'))
            {
                return false;
            }
        }

        return true;
    }
}
