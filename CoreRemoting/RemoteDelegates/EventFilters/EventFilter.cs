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
    private static readonly ConditionalWeakTable<Delegate, IEventFilter> _bindings = new();

    /// <summary>
    /// Combines several event filters into one filter.
    /// </summary>
    public static IEventFilter Combine(this IEventFilter first, params IEventFilter[] others)
    {
        if (others == null || others.Length < 1 || !others.Any(f => f != null))
            return first;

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
                    flattened.AddRange(combined.EventFilters);
            }
            else
            {
                flattened.Add(filter);
            }
        }

        if (flattened.Count == 0)
            return null;

        if (flattened.Count == 1)
            return flattened[0];

        return new CombinedEventFilter(flattened.ToArray());
    }

    /// <summary>
    /// Extracts the event filter attached to the given delegate, or null if none.
    /// </summary>
    public static IEventFilter GetFilter(this Delegate eventHandler)
    {
        if (eventHandler == null)
            return null;

        if (eventHandler.Target is IFilteredEventHandler wrapper)
            return wrapper.EventFilter;

        if (TryGetBoundFilter(eventHandler, out var bound))
            return bound;

        return null;
    }

    /// <summary>
    /// Checks whether the filter attached to the given delegate is or contains
    /// an instance of <typeparamref name="TEventFilter"/>.
    /// </summary>
    public static bool Contains<TEventFilter>(this Delegate eventHandler)
        where TEventFilter : IEventFilter
    {
        return eventHandler.GetFilter().Contains<TEventFilter>();
    }

    /// <summary>
    /// Checks whether this filter is or contains an instance of <typeparamref name="TEventFilter"/>.
    /// </summary>
    public static bool Contains<TEventFilter>(this IEventFilter filter)
        where TEventFilter : IEventFilter
    {
        if (filter == null)
            return false;

        if (filter is TEventFilter)
            return true;

        if (filter is CombinedEventFilter combined && combined.EventFilters != null)
        {
            foreach (var inner in combined.EventFilters)
            {
                if (inner.Contains<TEventFilter>())
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether the given event handler is bound to a session.
    /// Returns true when any parameter type is assignable to <see cref="SessionEventArgs"/>.
    /// </summary>
    public static bool IsSessionBoundEvent(this Delegate eventHandler)
    {
        var parameters = eventHandler?.Method?.GetParameters();
        if (parameters == null)
            return false;

        foreach (var parameter in parameters)
        {
            if (typeof(SessionEventArgs).IsAssignableFrom(parameter.ParameterType))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Applies an auto-created <see cref="SessionEventFilter"/> for session-bound events,
    /// unless an explicit session filter is already present in the chain.
    /// </summary>
    public static IEventFilter WithAutoSessionFilter(this Delegate eventHandler)
    {
        var filter = eventHandler.GetFilter();

        if (filter.Contains<SessionEventFilter>())
            return filter;

        if (!eventHandler.IsSessionBoundEvent())
            return filter;

        return new SessionEventFilter { IsAutoAttached = true }.Combine(filter);
    }

    /// <summary>
    /// Resolves auto-attached <see cref="SessionEventFilter"/> placeholders against
    /// the given session id. Called on the server side before storing a subscription.
    /// </summary>
    public static IEventFilter ResolveAutoSessionFilter(this IEventFilter filter, Guid sessionId)
    {
        if (filter == null)
            return null;

        if (filter is SessionEventFilter { IsAutoAttached: true })
            return new SessionEventFilter(sessionId);

        if (filter is CombinedEventFilter combined && combined.EventFilters != null)
        {
            var resolved = combined.EventFilters
                .Select(f => f.ResolveAutoSessionFilter(sessionId))
                .ToArray();

            return new CombinedEventFilter(resolved);
        }

        return filter;
    }

    /// <summary>
    /// Binds an event filter to the given delegate instance via a weak table.
    /// </summary>
    internal static void Bind(Delegate handler, IEventFilter filter)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        if (filter == null) throw new ArgumentNullException(nameof(filter));

        _bindings.Remove(handler);
        _bindings.Add(handler, filter);
    }

    /// <summary>
    /// Tries to get the filter bound to the given delegate instance.
    /// </summary>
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
