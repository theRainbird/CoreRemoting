using System;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Represents filtered event handler of type System.EventHandler{TEventArgs}.
/// </summary>
/// <typeparam name="TEventArgs">The type of the event args.</typeparam>
internal class FilteredSystemEventHandler<TEventArgs> : IFilteredEventHandler
{
    /// <summary>
    /// Initializes a new instance of the FilteredSystemEventHandler class.
    /// </summary>
    /// <param name="eventHandler">The event handler.</param>
    /// <param name="eventFilter">The event filter.</param>
    /// <param name="filterLocally">Whether the filter should also work when used locally.</param>
    public FilteredSystemEventHandler(EventHandler<TEventArgs> eventHandler, IEventFilter eventFilter, bool filterLocally)
    {
        ExtractSourceHandler(eventHandler, out eventHandler, out var sourceFilter);

        EventHandler = eventHandler;
        EventFilter = eventFilter.Combine(sourceFilter);
        FilterLocally = filterLocally;
    }

    private void ExtractSourceHandler(EventHandler<TEventArgs> eventHandler, out EventHandler<TEventArgs> sourceHandler, out IEventFilter sourceFilter)
    {
        sourceHandler = eventHandler;
        sourceFilter = default;

        while (sourceHandler.Target is IFilteredEventHandler)
        {
            var filtered = sourceHandler.Target as IFilteredEventHandler;
            sourceHandler = filtered.EventHandler as EventHandler<TEventArgs>;
            sourceFilter = filtered.EventFilter.Combine(sourceFilter);
        }
    }

    internal void Invoke(object sender, TEventArgs args)
    {
        if (FilterLocally)
        {
            // filter event at the client-side, if invoked locally
            var newArgs = new object[] { sender, args };
            if (EventFilter != null && !EventFilter.AllowInvocation(newArgs))
            {
                return;
            }

            // replace the event arguments
            if (!ReferenceEquals(newArgs[1], args))
            {
                args = (TEventArgs)newArgs[1];
            }
        }

        // invoke client handler
        EventHandler?.Invoke(sender, args);
    }

    /// <summary>
    /// Gets the event handler.
    /// </summary>
    public EventHandler<TEventArgs> EventHandler { get; }

    /// <summary>
    /// Gets the event filter.
    /// </summary>
    public IEventFilter EventFilter { get; }

    /// <summary>
    /// Performs an implicit conversion from FilteredSystemEventHandler to System.EventHandler{TEventArgs}.
    /// </summary>
    /// <param name="filteredEventHandler">The filtered event handler.</param>
    /// <returns>
    /// The result of the conversion.
    /// </returns>
    public static implicit operator EventHandler<TEventArgs>(FilteredSystemEventHandler<TEventArgs> filteredEventHandler)
    {
        return filteredEventHandler.Invoke;
    }

    /// <summary>
    /// Gets or sets a value indicating whether this event filter should also work locally.
    /// </summary>
    public bool FilterLocally { get; set; }

    Delegate IFilteredEventHandler.EventHandler => EventHandler;

    IEventFilter IFilteredEventHandler.EventFilter => EventFilter;
}
