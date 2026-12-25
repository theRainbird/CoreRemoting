using System;
using CoreRemoting.RemoteDelegates.EventFilters;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class FilteredEventHandlerTests
{
    private class TestEventArgs : EventArgs
    {
    }

    private class AllowAllFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }

    private class DenyAllFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => false;
    }

    [Fact]
    public void AddFilter_returns_wrapper_for_EventHandler()
    {
        EventHandler h = (s, e) => { };
        var filter = new AllowAllFilter();

        var result = h.AddFilter(filter);

        Assert.NotNull(result);
        var wrapper = Assert.IsType<FilteredSystemEventHandler>(result.Target);
        Assert.Same(filter, ((IFilteredEventHandler)wrapper).EventFilter);
        Assert.Same(h, wrapper.EventHandler);
        Assert.True(wrapper.FilterLocally);
    }

    [Fact]
    public void AddFilter_returns_wrapper_for_EventHandler_generic()
    {
        EventHandler<TestEventArgs> h = (s, e) => { };
        var filter = new AllowAllFilter();

        var result = h.AddFilter(filter);

        Assert.NotNull(result);
        Assert.IsType<FilteredSystemEventHandler<TestEventArgs>>(result.Target);
        var wrapper = (IFilteredEventHandler)result.Target;
        Assert.Same(filter, wrapper.EventFilter);
        Assert.Same(h, wrapper.EventHandler);
        Assert.True(wrapper.FilterLocally);
    }

    [Fact]
    public void AddFilter_null_returns_same_handler()
    {
        EventHandler h = (s, e) => { };
        var result = h.AddFilter(null);
        Assert.Same(h, result);
    }

    [Fact]
    public void AddFilter_null_returns_same_handler_generic()
    {
        EventHandler<TestEventArgs> h = (s, e) => { };
        var result = h.AddFilter(null);
        Assert.Same(h, result);
    }

    [Fact]
    public void AddFilter_null_handler_throws()
    {
        EventHandler h = null;
        Assert.Throws<ArgumentNullException>(() => h.AddFilter(new AllowAllFilter()));
    }

    [Fact]
    public void Different_wrappers_for_same_handler()
    {
        EventHandler h = (s, e) => { };
        var w1 = h.AddFilter(new AllowAllFilter());
        var w2 = h.AddFilter(new AllowAllFilter());

        Assert.NotSame(w1, w2);
        Assert.NotSame(w1.Target, w2.Target);
    }

    [Fact]
    public void Chain_combines_filters_into_single_wrapper()
    {
        EventHandler h = (s, e) => { };
        var chain = h.AddFilter(new AllowAllFilter()).AddFilter(new AllowAllFilter());

        var wrapper = (IFilteredEventHandler)chain.Target;
        Assert.Same(h, wrapper.EventHandler);
        Assert.IsType<CombinedEventFilter>(wrapper.EventFilter);
    }

    [Fact]
    public void Invoke_calls_handler_when_filter_passes()
    {
        var called = false;
        EventHandler h = (s, e) => called = true;
        var wrapper = h.AddFilter(new AllowAllFilter());

        wrapper(null, EventArgs.Empty);

        Assert.True(called);
    }

    [Fact]
    public void Invoke_skips_handler_when_filter_denies()
    {
        var called = false;
        EventHandler h = (s, e) => called = true;
        var wrapper = h.AddFilter(new DenyAllFilter());

        wrapper(null, EventArgs.Empty);

        Assert.False(called);
    }

    [Fact]
    public void FilterLocally_false_lets_handler_fire()
    {
        var called = false;
        EventHandler h = (s, e) => called = true;
        var wrapper = h.AddFilter(new DenyAllFilter(), filterLocally: false);

        wrapper(null, EventArgs.Empty);

        Assert.True(called);
    }

    [Fact]
    public void FilterLocally_can_be_toggled_runtime()
    {
        var called = false;
        EventHandler h = (s, e) => called = true;
        var delegateWithFilter = h.AddFilter(new DenyAllFilter());
        var wrapper = (IFilteredEventHandler)delegateWithFilter.Target;

        delegateWithFilter(null, EventArgs.Empty);
        Assert.False(called);

        wrapper.FilterLocally = false;
        delegateWithFilter(null, EventArgs.Empty);
        Assert.True(called);
    }

    [Fact]
    public void FilteredCustomHandler_works_for_Action()
    {
        var called = false;
        Action<int> a = x => called = true;
        var wrapper = a.AddFilter(new AllowAllFilter());

        wrapper(42);

        Assert.True(called);
    }

    [Fact]
    public void FilteredCustomHandler_blocks_when_filter_denies()
    {
        var called = false;
        Action<int> a = x => called = true;
        var wrapper = a.AddFilter(new DenyAllFilter());

        wrapper(42);

        Assert.False(called);
    }

    [Fact]
    public void FilteredCustomHandler_works_for_Func()
    {
        Func<int, int> f = x => x * 2;
        var wrapper = f.AddFilter(new AllowAllFilter());

        var result = wrapper(21);

        Assert.Equal(42, result);
    }

    [Fact]
    public void FilteredCustomHandler_returns_default_when_filter_denies()
    {
        Func<int, int> f = x => x * 2;
        var wrapper = f.AddFilter(new DenyAllFilter());

        var result = wrapper(21);

        Assert.Equal(0, result);
    }

    [Fact]
    public void FilteredCustomHandler_works_for_EventHandler_generic_via_overload()
    {
        // ensures the EventHandler<T> overload (not the generic TDelegate one) wins
        var called = false;
        EventHandler<TestEventArgs> h = (s, e) => called = true;
        var wrapper = h.AddFilter(new AllowAllFilter());

        wrapper(this, new TestEventArgs());

        Assert.True(called);
    }

    [Fact]
    public void FilteredCustomHandler_Action_void_call_counts_on_allow()
    {
        var count = 0;
        Action<int, string> a = (x, s) => count++;
        var wrapper = a.AddFilter(new AllowAllFilter());

        wrapper(1, "one");
        wrapper(2, "two");

        Assert.Equal(2, count);
    }

    [Fact]
    public void Bind_and_TryGet_round_trip()
    {
        Action a = () => { };
        var filter = new SessionEventFilter();

        EventFilter.Bind(a, filter);

        Assert.True(EventFilter.TryGetBoundFilter(a, out var retrieved));
        Assert.Same(filter, retrieved);
    }

    [Fact]
    public void TryGet_returns_false_for_unbound_delegate()
    {
        Action a = () => { };
        Assert.False(EventFilter.TryGetBoundFilter(a, out _));
    }
}