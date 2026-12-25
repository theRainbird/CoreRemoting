using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Helper class for event filters.
/// </summary>
public static class EventFilter
{
    /// <summary>
    /// Combines several event filters into one filter.
    /// </summary>
    /// <param name="first">The first filter.</param>
    /// <param name="others">Other event filters.</param>
    public static IEventFilter Combine(this IEventFilter first, params IEventFilter[] others)
    {
        if (others == null || others.Length < 1 || !others.Any(f => f != null))
        {
            return first;
        }

        var sources = Enumerable
            .Repeat(first, 1)
            .Concat(others)
            .Where(f => f != null);

        // flatten nested combined filters so the resulting list is always flat
        var flattened = new List<IEventFilter>();
        foreach (var filter in sources)
        {
            if (filter is CombinedEventFilter combined)
            {
                if (combined.EventFilters != null)
                {
                    flattened.AddRange(combined.EventFilters);
                }
            }
            else
            {
                flattened.Add(filter);
            }
        }

        if (flattened.Count == 0)
        {
            return null;
        }

        if (flattened.Count == 1)
        {
            return flattened[0];
        }

        return new CombinedEventFilter(flattened.ToArray());
    }

    private static readonly ConditionalWeakTable<Delegate, IEventFilter> _bindings = new();

    // internal — used by FilteredCustomHandler and MapArguments
    internal static void Bind(Delegate handler, IEventFilter filter)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        if (filter == null) throw new ArgumentNullException(nameof(filter));

        _bindings.Remove(handler);
        _bindings.Add(handler, filter);
    }

    internal static bool TryGetBoundFilter(Delegate handler, out IEventFilter filter)
    {
        if (handler == null)
        {
            filter = null;
            return false;
        }

        return _bindings.TryGetValue(handler, out filter);
    }
}
