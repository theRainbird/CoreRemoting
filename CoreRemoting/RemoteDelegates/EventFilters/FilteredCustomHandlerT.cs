using System;
using System.Linq;
using System.Linq.Expressions;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Represents filtered event handler of a custom delegate type.
/// </summary>
/// <typeparam name="TDelegate">The type of the event handler delegate.</typeparam>
internal class FilteredCustomHandler<TDelegate> : IFilteredEventHandler where TDelegate : Delegate
{
    /// <summary>
    /// Initializes a new instance of the FilteredCustomHandler class.
    /// </summary>
    /// <param name="eventHandler">The event handler.</param>
    /// <param name="eventFilter">The event filter.</param>
    /// <param name="filterLocally">Whether the filter should also work when used locally.</param>
    public FilteredCustomHandler(TDelegate eventHandler, IEventFilter eventFilter, bool filterLocally)
    {
        ExtractSourceHandler(eventHandler, out eventHandler, out var sourceFilter);

        EventHandler = eventHandler;
        EventFilter = eventFilter.Combine(sourceFilter);
        FilterLocally = filterLocally;
        TypedInvoke = BuildTypedInvoke();

        // bind the filter to the compiled delegate instance — this is what the user
        // will actually pass to +=, so MapArguments can look it up via CWT
        EventFilters.EventFilter.Bind(TypedInvoke, EventFilter);
    }

    private void ExtractSourceHandler(TDelegate eventHandler, out TDelegate sourceHandler, out IEventFilter sourceFilter)
    {
        if (eventHandler == null)
            throw new ArgumentNullException(nameof(eventHandler));

        sourceHandler = eventHandler;
        sourceFilter = default;

        while (sourceHandler.Target is IFilteredEventHandler)
        {
            var filtered = sourceHandler.Target as IFilteredEventHandler;
            sourceHandler = filtered.EventHandler as TDelegate;
            sourceFilter = filtered.EventFilter.Combine(sourceFilter);
        }
    }

    // builds a strongly-typed delegate of type TDelegate that performs the filter check
    // and calls the inner event handler directly, without dynamic invocation
    private TDelegate BuildTypedInvoke()
    {
        var delegateType = typeof(TDelegate);
        var invokeMethod = delegateType.GetMethod("Invoke");
        if (invokeMethod == null)
        {
            throw new InvalidOperationException($"type '{delegateType.Name}' is not a delegate");
        }

        var parameters = invokeMethod.GetParameters();
        var returnType = invokeMethod.ReturnType;

        var paramExprs = parameters
            .Select(p => Expression.Parameter(p.ParameterType, p.Name))
            .ToArray();

        var self = Expression.Constant(this);

        var filterLocallyProp = Expression.Property(self, nameof(FilterLocally));
        var eventFilterProp = Expression.Property(self, nameof(EventFilter));

        // new object[] { (object)p0, (object)p1, ... }
        var argsArray = Expression.NewArrayInit(
            typeof(object),
            paramExprs.Select(p => (Expression)Expression.Convert(p, typeof(object))));

        var allowMethod = typeof(IEventFilter).GetMethod(nameof(IEventFilter.AllowInvocation));
        var allowCall = Expression.Call(eventFilterProp, allowMethod, argsArray);

        var filterNullCheck = Expression.Equal(
            eventFilterProp, Expression.Constant(null, typeof(IEventFilter)));

        // shouldInvoke = !FilterLocally || EventFilter == null || EventFilter.AllowInvocation(args)
        // the args array is only created when the filter is actually checked
        var shouldInvoke = Expression.OrElse(
            Expression.Not(filterLocallyProp),
            Expression.OrElse(filterNullCheck, allowCall));

        var handlerProp = Expression.Property(self, nameof(EventHandler));

        var handlerNullCheck = Expression.NotEqual(
            handlerProp, Expression.Constant(null, delegateType));

        var shouldCall = Expression.AndAlso(shouldInvoke, handlerNullCheck);

        // direct typed call: EventHandler(p0, p1, ...)
        var handlerCall = Expression.Call(handlerProp, invokeMethod, paramExprs);

        Expression body;
        if (returnType == typeof(void))
        {
            body = Expression.IfThen(shouldCall, handlerCall);
        }
        else
        {
            var resultVar = Expression.Variable(returnType, "result");
            body = Expression.Block(
                new[] { resultVar },
                Expression.IfThen(shouldCall, Expression.Assign(resultVar, handlerCall)),
                resultVar);
        }

        return Expression.Lambda<TDelegate>(body, paramExprs).Compile();
    }

    /// <summary>
    /// Gets the event handler.
    /// </summary>
    public TDelegate EventHandler { get; }

    /// <summary>
    /// Gets the event filter.
    /// </summary>
    public IEventFilter EventFilter { get; }

    /// <summary>
    /// Gets a strongly-typed delegate that performs the filtering and calls the inner event handler.
    /// </summary>
    private TDelegate TypedInvoke { get; }

    /// <summary>
    /// Performs an implicit conversion from FilteredCustomHandler to TDelegate.
    /// </summary>
    /// <param name="filteredEventHandler">The filtered event handler.</param>
    /// <returns>
    /// The result of the conversion.
    /// </returns>
    public static implicit operator TDelegate(FilteredCustomHandler<TDelegate> filteredEventHandler)
    {
        return filteredEventHandler.TypedInvoke;
    }

    /// <summary>
    /// Gets or sets a value indicating whether this event filter should also work locally.
    /// </summary>
    public bool FilterLocally { get; set; }

    Delegate IFilteredEventHandler.EventHandler => EventHandler;

    IEventFilter IFilteredEventHandler.EventFilter => EventFilter;
}
