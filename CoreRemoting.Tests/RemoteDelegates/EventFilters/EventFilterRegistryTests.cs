using System;
using System.Linq;
using System.Runtime.Serialization;
using CoreRemoting.RemoteDelegates.EventFilters;
using Xunit;

namespace CoreRemoting.Tests.RemoteDelegates.EventFilters;

public class EventFilterRegistryTests
{
    private class MyCustomFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }

    private class UnregisteredFilter : IEventFilter
    {
        public bool AllowInvocation(params object[] parameters) => true;
    }

    [Fact]
    public void Built_in_filter_types_are_registered()
    {
        Assert.True(EventFilterRegistry.IsRegistered(typeof(SessionEventFilter)));
        Assert.True(EventFilterRegistry.IsRegistered(typeof(CombinedEventFilter)));
    }

    [Fact]
    public void Register_and_lookup_works()
    {
        EventFilterRegistry.Register<MyCustomFilter>();

        Assert.True(EventFilterRegistry.IsRegistered(typeof(MyCustomFilter)));

        var name = EventFilterRegistry.GetFilterName(typeof(MyCustomFilter));
        Assert.Equal(typeof(MyCustomFilter).FullName, name);

        var resolved = EventFilterRegistry.GetFilterType(name);
        Assert.Equal(typeof(MyCustomFilter), resolved);
    }

    [Fact]
    public void Register_is_idempotent()
    {
        EventFilterRegistry.Register<MyCustomFilter>();
        EventFilterRegistry.Register<MyCustomFilter>();

        var name = EventFilterRegistry.GetFilterName(typeof(MyCustomFilter));
        Assert.Equal(typeof(MyCustomFilter).FullName, name);
    }

    [Fact]
    public void Register_throws_for_non_filter_type()
    {
        Assert.Throws<ArgumentException>(() => EventFilterRegistry.Register(typeof(string)));
    }

    [Fact]
    public void Register_throws_for_abstract_types()
    {
        Assert.Throws<ArgumentException>(() => EventFilterRegistry.Register(typeof(IEventFilter)));
        Assert.Throws<ArgumentException>(() => EventFilterRegistry.Register(typeof(EventFilterBase<string>)));
    }

    [Fact]
    public void GetType_throws_on_unregistered_type()
    {
        Assert.Throws<SerializationException>(() =>
            EventFilterRegistry.GetFilterType("Some.NonExistent.Type"));
    }

    [Fact]
    public void GetName_throws_on_unregistered_type()
    {
        Assert.False(EventFilterRegistry.IsRegistered(typeof(UnregisteredFilter)));

        Assert.Throws<SerializationException>(() =>
            EventFilterRegistry.GetFilterName(typeof(UnregisteredFilter)));
    }

    [Fact]
    public void GetType_throws_on_null()
    {
        Assert.Throws<ArgumentNullException>(() =>
            EventFilterRegistry.GetFilterType(null));
    }

    [Fact]
    public void GetName_throws_on_null()
    {
        Assert.Throws<ArgumentNullException>(() =>
            EventFilterRegistry.GetFilterName(null));
    }

    [Fact]
    public void IsRegistered_returns_false_for_null()
    {
        Assert.False(EventFilterRegistry.IsRegistered(null));
    }

    [Fact]
    public void GetRegisteredTypes_includes_built_ins()
    {
        var types = EventFilterRegistry.GetRegisteredTypes().ToList();

        Assert.Contains(typeof(SessionEventFilter), types);
        Assert.Contains(typeof(CombinedEventFilter), types);
    }
}