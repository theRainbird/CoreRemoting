using System;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RemoteDelegates.EventFilters;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class SessionEventFilterTests
{
    [Fact]
    public void Empty_sessions_matches_everything()
    {
        var filter = new SessionEventFilter();
        var result = filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid()));
        Assert.True(result);
    }

    [Fact]
    public void Null_sessions_matches_everything()
    {
        var filter = new SessionEventFilter { SessionIds = null };
        var result = filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid()));
        Assert.True(result);
    }

    [Fact]
    public void Matching_session_id_passes()
    {
        var sessionId = Guid.NewGuid();
        var filter = new SessionEventFilter(sessionId);
        var result = filter.AllowInvocation(null, new SessionEventArgs(sessionId));
        Assert.True(result);
    }

    [Fact]
    public void Non_matching_session_id_fails()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        var result = filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid()));
        Assert.False(result);
    }

    [Fact]
    public void Multiple_sessions_use_or_semantics()
    {
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var filter = new SessionEventFilter(s1, s2);

        Assert.True(filter.AllowInvocation(null, new SessionEventArgs(s1)));
        Assert.True(filter.AllowInvocation(null, new SessionEventArgs(s2)));
        Assert.False(filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid())));
    }

    [Fact]
    public void Null_args_fails_when_sessions_are_set()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        var result = filter.AllowInvocation(null, null);
        Assert.False(result);
    }

    [Fact]
    public void Wrong_event_args_type_fails()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        var result = filter.AllowInvocation(null, EventArgs.Empty);
        Assert.False(result);
    }

    [Fact]
    public void Empty_guid_matches_default_session_args()
    {
        var filter = new SessionEventFilter(Guid.Empty);
        // parameterless ctor takes Guid.Empty outside of an active session
        var args = new SessionEventArgs();
        Assert.Equal(Guid.Empty, args.SessionId);
        Assert.True(filter.AllowInvocation(null, args));
    }

    [Fact]
    public void Null_args_array_throws()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        Assert.Throws<ArgumentNullException>(() =>
            filter.AllowInvocation((object[])null));
    }

    [Fact]
    public void Wrong_arg_count_throws()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() =>
            filter.AllowInvocation(new object()));
    }

    [Fact]
    public void No_args_throws()
    {
        var filter = new SessionEventFilter(Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() =>
            filter.AllowInvocation());
    }

    [Fact]
    public void Auto_filter_matches_everything_until_resolved()
    {
        var filter = new SessionEventFilter { IsAutoAttached = true };
        Assert.True(filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid())));
        Assert.True(filter.AllowInvocation(null, new SessionEventArgs(Guid.Empty)));
        Assert.True(filter.AllowInvocation(null, null));
    }

    [Fact]
    public void Resolved_filter_does_not_match_other_sessions()
    {
        var sessionId = Guid.NewGuid();
        var filter = new SessionEventFilter { IsAutoAttached = true }.ResolveAutoSessionFilter(sessionId);
        Assert.True(filter.AllowInvocation(null, new SessionEventArgs(sessionId)));
        Assert.False(filter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid())));
    }
}