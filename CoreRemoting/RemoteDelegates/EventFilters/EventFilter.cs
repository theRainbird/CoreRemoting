using System;
using System.Linq;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates;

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
        if (others == null || others.Length < 1)
        {
            return first;
        }

        var filters = Enumerable.Repeat(first, 1).Concat(others).Where(f => f != null).ToArray();
        if (filters.Length == 1)
        {
            return filters.First();
        }

        return new CombinedEventFilter(filters);
    }

    /// <summary>
    /// Combines several event filters into one.
    /// </summary>
    [DataContract]
    [Serializable]
    public class CombinedEventFilter : IEventFilter
    {
        public CombinedEventFilter(params IEventFilter[] filters)
        {
            EventFilters = filters ?? [];
        }

        /// <summary>
        /// Gets or sets event filters.
        /// </summary>
        [DataMember]
        public IEventFilter[] EventFilters { get; set; }

        /// <inheritdoc/>
        public bool AllowInvocation(params object[] parameters)
        {
            foreach (var filter in EventFilters ?? [])
            {
                if (!filter.AllowInvocation(parameters))
                {
                    return false;
                }
            }

            return true;
        }

        public bool Contains<TEventFilter>() where TEventFilter : IEventFilter
        {
            return EventFilters.Any(ef => ef.Contains<TEventFilter>());
        }
    }
}
