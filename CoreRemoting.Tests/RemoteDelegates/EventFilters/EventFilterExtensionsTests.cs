using System;
using System.Linq;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RemoteDelegates.EventFilters;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class EventFilterExtensionsTests
{
    private class AllowAllFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }

    private class MySessionEventArgs : SessionEventArgs { }

    private delegate void CustomDelegateWithSession(object sender, SessionEventArgs args);
    private delegate void CustomDelegateWithSessionInFirstPosition(SessionEventArgs args, int x);
    private delegate void CustomDelegateWithoutSession(object sender, EventArgs args);

    // --- GetFilter ---

    [Fact]
    public void GetFilter_returns_null_for_plain_delegate()
    {
        Action a = () => { };
        Assert.Null(a.GetFilter());
    }

    [Fact]
    public void GetFilter_returns_null_for_null_delegate()
    {
        Delegate d = null;
        Assert.Null(d.GetFilter());
    }

    [Fact]
    public void GetFilter_returns_filter_for_EventHandler_wrapper()
    {
        EventHandler h = (s, e) => { };
        var filter = new SessionEventFilter();
        var wrapped = h.AddFilter(filter);
        Assert.Same(filter, wrapped.GetFilter());
    }

    [Fact]
    public void GetFilter_returns_filter_for_EventHandler_generic_wrapper()
    {
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var filter = new SessionEventFilter();
        var wrapped = h.AddFilter(filter);
        Assert.Same(filter, wrapped.GetFilter());
    }

    [Fact]
    public void GetFilter_returns_filter_for_custom_delegate_wrapper()
    {
        Action<int> a = x => { };
        var filter = new SessionEventFilter();
        var wrapped = a.AddFilter(filter);
        Assert.Same(filter, wrapped.GetFilter());
    }

    // --- Contains (Delegate overload) ---

    [Fact]
    public void Contains_returns_false_for_null_delegate()
    {
        Delegate d = null;
        Assert.False(d.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Contains_returns_false_for_delegate_without_filter()
    {
        Action a = () => { };
        Assert.False(a.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Contains_returns_true_for_matching_filter()
    {
        EventHandler h = (s, e) => { };
        var wrapped = h.AddFilter(new SessionEventFilter());
        Assert.True(wrapped.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Contains_returns_false_for_non_matching_filter()
    {
        EventHandler h = (s, e) => { };
        var wrapped = h.AddFilter(new AllowAllFilter());
        Assert.False(wrapped.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Contains_returns_true_for_nested_combined_filter()
    {
        EventHandler h = (s, e) => { };
        var wrapped = h.AddFilter(new AllowAllFilter()).AddFilter(new SessionEventFilter());
        Assert.True(wrapped.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Contains_returns_true_for_custom_delegate_with_filter()
    {
        Action<int> a = x => { };
        var wrapped = a.AddFilter(new SessionEventFilter());
        Assert.True(wrapped.Contains<SessionEventFilter>());
    }

    // --- Contains (IEventFilter overload) ---

    [Fact]
    public void Filter_Contains_returns_false_for_null()
    {
        IEventFilter filter = null;
        Assert.False(filter.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Filter_Contains_returns_true_for_direct_match()
    {
        IEventFilter filter = new SessionEventFilter();
        Assert.True(filter.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Filter_Contains_returns_false_for_non_matching()
    {
        IEventFilter filter = new AllowAllFilter();
        Assert.False(filter.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Filter_Contains_returns_true_for_nested_combined()
    {
        IEventFilter filter = new CombinedEventFilter(
            new AllowAllFilter(),
            new SessionEventFilter());
        Assert.True(filter.Contains<SessionEventFilter>());
    }

    [Fact]
    public void Filter_Contains_returns_false_for_empty_combined()
    {
        IEventFilter filter = new CombinedEventFilter();
        Assert.False(filter.Contains<SessionEventFilter>());
    }

    // --- IsSessionBoundEvent ---

    [Fact]
    public void IsSessionBoundEvent_returns_false_for_null()
    {
        Delegate d = null;
        Assert.False(d.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_false_for_plain_EventHandler()
    {
        EventHandler h = (s, e) => { };
        Assert.False(h.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_false_for_EventHandler_of_EventArgs()
    {
        EventHandler<EventArgs> h = (s, e) => { };
        Assert.False(h.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_true_for_EventHandler_of_SessionEventArgs()
    {
        EventHandler<SessionEventArgs> h = (s, e) => { };
        Assert.True(h.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_true_for_EventHandler_of_SessionEventArgs_subclass()
    {
        EventHandler<MySessionEventArgs> h = (s, e) => { };
        Assert.True(h.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_false_for_non_session_delegate()
    {
        Action<int> a = x => { };
        Assert.False(a.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_true_for_custom_delegate_with_session_second_param()
    {
        CustomDelegateWithSession d = (s, e) => { };
        Assert.True(d.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_true_for_custom_delegate_with_session_in_any_position()
    {
        CustomDelegateWithSessionInFirstPosition d = (e, x) => { };
        Assert.True(d.IsSessionBoundEvent());
    }

    [Fact]
    public void IsSessionBoundEvent_returns_false_for_custom_delegate_without_session()
    {
        CustomDelegateWithoutSession d = (s, e) => { };
        Assert.False(d.IsSessionBoundEvent());
    }

    // --- ApplyAutoSessionFilter ---

    [Fact]
    public void ApplyAutoSessionFilter_returns_null_for_non_session_event()
    {
        Action<int> a = x => { };
        Assert.Null(a.ApplyAutoSessionFilter(Guid.NewGuid()));
    }

    [Fact]
    public void ApplyAutoSessionFilter_preserves_existing_filter_for_non_session_event()
    {
        EventHandler h = (s, e) => { };
        var explicitFilter = new AllowAllFilter();
        var wrapped = h.AddFilter(explicitFilter);

        var filter = wrapped.ApplyAutoSessionFilter(Guid.NewGuid());

        Assert.Same(explicitFilter, filter);
    }

    [Fact]
    public void ApplyAutoSessionFilter_adds_session_filter_for_session_bound_event()
    {
        var sessionId = Guid.NewGuid();
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var filter = h.ApplyAutoSessionFilter(sessionId);

        Assert.NotNull(filter);
        var sessionFilter = Assert.IsType<SessionEventFilter>(filter);
        Assert.Single(sessionFilter.Sessions);
        Assert.Contains(sessionId, sessionFilter.Sessions);
    }

    [Fact]
    public void ApplyAutoSessionFilter_with_null_sessionId_uses_empty_guid()
    {
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var filter = h.ApplyAutoSessionFilter(null);

        Assert.NotNull(filter);
        var sessionFilter = Assert.IsType<SessionEventFilter>(filter);
        Assert.Single(sessionFilter.Sessions);
        Assert.Contains(Guid.Empty, sessionFilter.Sessions);
    }

    [Fact]
    public void ApplyAutoSessionFilter_preserves_explicit_session_filter()
    {
        var explicitId = Guid.NewGuid();
        var passedId = Guid.NewGuid();
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var wrapped = h.AddFilter(new SessionEventFilter(explicitId));

        var filter = wrapped.ApplyAutoSessionFilter(passedId);

        var sessionFilter = Assert.IsType<SessionEventFilter>(filter);
        Assert.Contains(explicitId, sessionFilter.Sessions);
        Assert.DoesNotContain(passedId, sessionFilter.Sessions);
    }

    [Fact]
    public void ApplyAutoSessionFilter_combines_with_existing_filter()
    {
        var sessionId = Guid.NewGuid();
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var wrapped = h.AddFilter(new AllowAllFilter());

        var filter = wrapped.ApplyAutoSessionFilter(sessionId);

        var combined = Assert.IsType<CombinedEventFilter>(filter);
        Assert.Equal(2, combined.EventFilters.Length);
        Assert.Contains(combined.EventFilters, f => f is SessionEventFilter);
        Assert.Contains(combined.EventFilters, f => f is AllowAllFilter);
    }

    [Fact]
    public void ApplyAutoSessionFilter_doesnt_add_second_session_filter_when_explicit_present()
    {
        var explicitId = Guid.NewGuid();
        var passedId = Guid.NewGuid();
        EventHandler<SessionEventArgs> h = (s, e) => { };
        var wrapped = h.AddFilter(new AllowAllFilter()).AddFilter(new SessionEventFilter(explicitId));

        var filter = wrapped.ApplyAutoSessionFilter(passedId);

        Assert.True(FilterContainsSessionId(filter, explicitId));
        Assert.False(FilterContainsSessionId(filter, passedId));
    }

    // --- TryGetBoundFilter ---

    [Fact]
    public void TryGetBoundFilter_returns_false_for_null()
    {
        Assert.False(EventFilter.TryGetBoundFilter(null, out var filter));
        Assert.Null(filter);
    }

    [Fact]
    public void TryGetBoundFilter_returns_false_for_unbound_delegate()
    {
        Action a = () => { };
        Assert.False(EventFilter.TryGetBoundFilter(a, out var filter));
        Assert.Null(filter);
    }

    [Fact]
    public void Bind_and_TryGetBoundFilter_round_trip()
    {
        Action a = () => { };
        var filter = new SessionEventFilter();

        EventFilter.Bind(a, filter);

        Assert.True(EventFilter.TryGetBoundFilter(a, out var retrieved));
        Assert.Same(filter, retrieved);
    }

    [Fact]
    public void Bind_overwrites_previous_binding()
    {
        Action a = () => { };
        var filter1 = new SessionEventFilter();
        var filter2 = new AllowAllFilter();

        EventFilter.Bind(a, filter1);
        EventFilter.Bind(a, filter2);

        Assert.True(EventFilter.TryGetBoundFilter(a, out var retrieved));
        Assert.Same(filter2, retrieved);
    }

    private static bool FilterContainsSessionId(IEventFilter filter, Guid id)
    {
        if (filter is SessionEventFilter sf && sf.Sessions != null)
            return sf.Sessions.Contains(id);

        if (filter is CombinedEventFilter cf && cf.EventFilters != null)
            return cf.EventFilters.Any(f => FilterContainsSessionId(f, id));

        return false;
    }
}
