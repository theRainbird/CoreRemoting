using System;
using CoreRemoting.RemoteDelegates.EventFilters;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class CombinedEventFilterTests
{
    private class AllowAllFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }

    private class DenyAllFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => false;
    }

    private class CountingFilter : IEventFilter
    {
        public int CallCount { get; private set; }
        public bool Result { get; set; } = true;

        public bool AllowInvocation(params object[] parameters)
        {
            CallCount++;
            return Result;
        }
    }

    [Fact]
    public void Empty_filters_match_everything()
    {
        var filter = new CombinedEventFilter();
        Assert.True(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void Null_filters_match_everything()
    {
        var filter = new CombinedEventFilter { EventFilters = null };
        Assert.True(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void All_filters_must_pass()
    {
        var filter = new CombinedEventFilter(new AllowAllFilter(), new AllowAllFilter());
        Assert.True(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void Any_failing_filter_blocks()
    {
        var filter = new CombinedEventFilter(new AllowAllFilter(), new DenyAllFilter());
        Assert.False(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void Short_circuits_on_first_failure()
    {
        var counting = new CountingFilter { Result = true };
        var deny = new DenyAllFilter();
        var filter = new CombinedEventFilter(deny, counting);

        filter.AllowInvocation(new object(), EventArgs.Empty);

        Assert.Equal(0, counting.CallCount);
    }

    [Fact]
    public void Null_elements_are_ignored_in_constructor()
    {
        var filter = new CombinedEventFilter(new AllowAllFilter(), null, new AllowAllFilter());
        Assert.Equal(2, filter.EventFilters.Length);
        Assert.True(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void Null_elements_are_ignored_in_allow_invocation()
    {
        var filter = new CombinedEventFilter { EventFilters = [new AllowAllFilter(), null] };
        Assert.True(filter.AllowInvocation(new object(), EventArgs.Empty));
    }

    [Fact]
    public void Combine_flattens_nested_filters()
    {
        var a = new AllowAllFilter();
        var b = new AllowAllFilter();
        var c = new AllowAllFilter();

        var combined = a.Combine(b).Combine(c);

        var combinedFilter = Assert.IsType<CombinedEventFilter>(combined);
        Assert.Equal(3, combinedFilter.EventFilters.Length);
    }

    [Fact]
    public void Combine_with_null_returns_this()
    {
        var filter = new AllowAllFilter();
        var result = filter.Combine((IEventFilter)null);
        Assert.Same(filter, result);
    }

    [Fact]
    public void Combined_with_null_filter_returns_this()
    {
        var ab = new CombinedEventFilter(new AllowAllFilter(), new AllowAllFilter());
        var result = ab.Combine((IEventFilter)null);
        Assert.Same(ab, result);
    }

    [Fact]
    public void Combine_flattens_combined_with_single()
    {
        var a = new AllowAllFilter();
        var b = new AllowAllFilter();
        var c = new AllowAllFilter();

        var ab = a.Combine(b);
        var abc = ab.Combine(c);

        var combinedFilter = Assert.IsType<CombinedEventFilter>(abc);
        Assert.Equal(3, combinedFilter.EventFilters.Length);
    }

    [Fact]
    public void Constructor_flattens_nested_combined()
    {
        var inner = new CombinedEventFilter(new AllowAllFilter(), new AllowAllFilter());
        var outer = new CombinedEventFilter(inner, new AllowAllFilter());

        Assert.Equal(3, outer.EventFilters.Length);
    }
}