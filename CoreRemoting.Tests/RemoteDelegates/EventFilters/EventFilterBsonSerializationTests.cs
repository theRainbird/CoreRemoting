using System;
using System.Runtime.Serialization;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RemoteDelegates.EventFilters;
using CoreRemoting.Serialization.Bson;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class EventFilterBsonSerializationTests
{
    private static BsonSerializerAdapter NewSerializer() => new BsonSerializerAdapter();

    [Fact]
    public void SessionEventFilter_round_trips_through_RemoteDelegateInfo()
    {
        var serializer = NewSerializer();
        var sessionId = Guid.NewGuid();
        var filter = new SessionEventFilter(sessionId);
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        Assert.NotNull(deserialized.Filter);
        var deserializedFilter = Assert.IsType<SessionEventFilter>(deserialized.Filter);
        Assert.Single(deserializedFilter.SessionIds);
        Assert.Contains(sessionId, deserializedFilter.SessionIds);
    }

    [Fact]
    public void SessionEventFilter_round_trips_with_multiple_sessions()
    {
        var serializer = NewSerializer();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var filter = new SessionEventFilter(s1, s2);
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        var deserializedFilter = Assert.IsType<SessionEventFilter>(deserialized.Filter);
        Assert.Equal(2, deserializedFilter.SessionIds.Length);
        Assert.Contains(s1, deserializedFilter.SessionIds);
        Assert.Contains(s2, deserializedFilter.SessionIds);
    }

    [Fact]
    public void SessionEventFilter_with_empty_sessions_round_trips()
    {
        var serializer = NewSerializer();
        var filter = new SessionEventFilter();
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        var deserializedFilter = Assert.IsType<SessionEventFilter>(deserialized.Filter);
        Assert.Empty(deserializedFilter.SessionIds);
    }

    [Fact]
    public void CombinedEventFilter_round_trips_through_RemoteDelegateInfo()
    {
        var serializer = NewSerializer();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var filter = new CombinedEventFilter(
            new SessionEventFilter(s1),
            new SessionEventFilter(s2));
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        var deserializedFilter = Assert.IsType<CombinedEventFilter>(deserialized.Filter);
        Assert.Equal(2, deserializedFilter.EventFilters.Length);
        Assert.IsType<SessionEventFilter>(deserializedFilter.EventFilters[0]);
        Assert.IsType<SessionEventFilter>(deserializedFilter.EventFilters[1]);
    }

    [Fact]
    public void CombinedEventFilter_empty_round_trips()
    {
        var serializer = NewSerializer();
        var filter = new CombinedEventFilter();
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        var deserializedFilter = Assert.IsType<CombinedEventFilter>(deserialized.Filter);
        Assert.Empty(deserializedFilter.EventFilters);
    }

    [Fact]
    public void RemoteDelegateInfo_with_null_filter_round_trips()
    {
        var serializer = NewSerializer();
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", null);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);

        Assert.Null(deserialized.Filter);
        Assert.Equal(info.HandlerKey, deserialized.HandlerKey);
        Assert.Equal(info.DelegateTypeName, deserialized.DelegateTypeName);
    }

    [Fact]
    public void Unregistered_filter_throws_on_serialize()
    {
        var serializer = NewSerializer();
        var filter = new UnregisteredFilter();
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        Assert.Throws<SerializationException>(() => serializer.Serialize(info));
    }

    [Fact]
    public void Deserialized_filter_preserves_AllowInvocation_behavior()
    {
        var serializer = NewSerializer();
        var sessionId = Guid.NewGuid();
        var filter = new SessionEventFilter(sessionId);
        var info = new RemoteDelegateInfo(Guid.NewGuid(), "Some.Delegate, SomeAssembly", filter);

        var raw = serializer.Serialize(info);
        var deserialized = serializer.Deserialize<RemoteDelegateInfo>(raw);
        var deserializedFilter = (SessionEventFilter)deserialized.Filter;

        // matching session id -> allowed
        Assert.True(deserializedFilter.AllowInvocation(null, new SessionEventArgs(sessionId)));

        // non-matching session id -> denied
        Assert.False(deserializedFilter.AllowInvocation(null, new SessionEventArgs(Guid.NewGuid())));
    }

    private class UnregisteredFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }
}