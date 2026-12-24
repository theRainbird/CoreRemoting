using System;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Interface for filtered event handlers.
/// </summary>
public interface IFilteredEventHandler
{
    /// <summary>
    /// Gets the event handler.
    /// </summary>
    Delegate EventHandler { get; }

    /// <summary>
    /// Gets the event filter.
    /// </summary>
    IEventFilter EventFilter { get; }

    /// <summary>
    /// Gets or sets a value indicating whether this event filter should also work locally.
    /// </summary>
    bool FilterLocally { get; set; }
}
