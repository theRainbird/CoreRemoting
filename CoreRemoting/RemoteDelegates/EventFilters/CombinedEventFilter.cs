using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Event filter that combines several filters into one.
/// </summary>
[DataContract]
[Serializable]
public class CombinedEventFilter : IEventFilter
{
    /// <summary>
    /// Initializes a new instance of the CombinedEventFilter class.
    /// </summary>
    public CombinedEventFilter()
    {
        EventFilters = [];
    }

    /// <summary>
    /// Initializes a new instance of the CombinedEventFilter class.
    /// </summary>
    /// <param name="filters">Filters to combine.</param>
    public CombinedEventFilter(params IEventFilter[] filters)
    {
        EventFilters = Flatten(filters);
    }

    /// <summary>
    /// Gets or sets event filters.
    /// </summary>
    [DataMember]
    public IEventFilter[] EventFilters { get; set; }

    /// <inheritdoc />
    public bool AllowInvocation(params object[] parameters)
    {
        foreach (var filter in EventFilters ?? [])
        {
            if (filter != null && !filter.AllowInvocation(parameters))
            {
                return false;
            }
        }

        return true;
    }

    // flatten nested combined filters so that the list is always flat
    private static IEventFilter[] Flatten(IEventFilter[] filters)
    {
        if (filters == null || filters.Length == 0)
        {
            return [];
        }

        var result = new List<IEventFilter>();
        foreach (var filter in filters)
        {
            if (filter == null)
            {
                continue;
            }

            if (filter is CombinedEventFilter combined)
            {
                if (combined.EventFilters != null)
                {
                    result.AddRange(combined.EventFilters);
                }
            }
            else
            {
                result.Add(filter);
            }
        }

        return result.ToArray();
    }
}
