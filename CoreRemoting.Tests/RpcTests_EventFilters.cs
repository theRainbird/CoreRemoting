using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RemoteDelegates.EventFilters;
using CoreRemoting.Tests.Tools;
using CoreRemoting.Threading;
using CoreRemoting.Toolbox;
using Xunit;

namespace CoreRemoting.Tests;

public partial class RpcTests
{
    private const string EventFilterServiceName = "TestService_Singleton_Service";

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Subscribe_with_SessionEventFilter_stores_filter_on_server()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var filter = new SessionEventFilter(Guid.NewGuid());
        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => { };

        proxy.HeavyEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        var filters = hub.GetFilters(nameof(ITestService.HeavyEvent));
        Assert.Single(filters);
        Assert.NotNull(filters[0]);
        Assert.IsType<SessionEventFilter>(filters[0]);
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Subscribe_without_filter_stores_null_filter()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => { };
        proxy.HeavyEvent += handler;

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        var filters = hub.GetFilters(nameof(ITestService.HeavyEvent));
        Assert.Single(filters);
        Assert.Null(filters[0]);
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Filter_that_passes_delivers_event_to_client()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var count = new AsyncCounter();
        // empty sessions -> matches everything (session filter short-circuits to true)
        var filter = new SessionEventFilter();
        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => count++;

        proxy.HeavyEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        proxy.FireHeavyEvents(0);

        await count.WaitForValue(1).Timeout(5).ConfigureAwait(false);
        Assert.Equal(1, count.Value);

        CheckServerErrorCount();
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Filter_that_denies_does_not_deliver_event()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var count = new AsyncCounter();
        // non-matching session id -> filter denies everything
        var filter = new SessionEventFilter(Guid.NewGuid());
        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => count++;

        proxy.HeavyEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        proxy.FireHeavyEvents(0);

        // the server-side filter check runs synchronously inside FireHeavyEvents,
        // so after the RPC returns the invoke cannot be sent for this subscription
        Assert.Equal(0, count.Value);

        CheckServerErrorCount();
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task CombinedEventFilter_denies_when_one_filter_denies()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var count = new AsyncCounter();
        var filter = new CombinedEventFilter(
            new SessionEventFilter(),          // passes
            new SessionEventFilter(Guid.NewGuid())); // denies
        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => count++;

        proxy.HeavyEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        proxy.FireHeavyEvents(0);

        Assert.Equal(0, count.Value);

        CheckServerErrorCount();
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Two_wrappers_on_same_handler_with_different_filters_stored_separately()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => { };
        var filterA = new SessionEventFilter();
        var filterB = new SessionEventFilter(Guid.NewGuid());

        proxy.HeavyEvent += handler.AddFilter(filterA, filterLocally: false);
        proxy.HeavyEvent += handler.AddFilter(filterB, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 2,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        var filters = hub.GetFilters(nameof(ITestService.HeavyEvent));
        Assert.Equal(2, filters.Length);
        Assert.Contains(filters, f => f is SessionEventFilter sf && sf.SessionIds.Length == 0);
        Assert.Contains(filters, f => f is SessionEventFilter sf && sf.SessionIds.Length == 1);
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task ShutdownProxy_cleans_up_filtered_subscription()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var filter = new SessionEventFilter(Guid.NewGuid());
        EventHandler<HeavyweightObjectSimulator> handler = (s, e) => { };

        proxy.HeavyEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        client.ShutdownProxy(proxy);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.HeavyEvent)) == 0,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task Custom_delegate_with_filter_stores_filter_on_server()
    {
        using var ctx = ValidationSyncContext.Install();
        using var client = CreateConnectedClient();

        var proxy = client.CreateProxy<ITestService>(EventFilterServiceName);
        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        ServerEventHandler handler = s => { };
        var filter = new SessionEventFilter(); // empty -> matches everything
        proxy.CustomDelegateEvent += handler.AddFilter(filter, filterLocally: false);

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.CustomDelegateEvent)) == 1,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        var filters = hub.GetFilters(nameof(ITestService.CustomDelegateEvent));
        Assert.Single(filters);
        Assert.NotNull(filters[0]);
        Assert.IsType<SessionEventFilter>(filters[0]);
    }

    [Fact]
    [SuppressMessage("Usage", "xUnit1030:Do not call ConfigureAwait in test method", Justification = "<Pending>")]
    public async Task SessionEventArgs_events_delivered_only_to_initiating_session_via_SessionEventFilter()
    {
        using var ctx = ValidationSyncContext.Install();

        using var client1 = CreateConnectedClient();
        using var client2 = CreateConnectedClient();

        var proxy1 = client1.CreateProxy<ITestService>(EventFilterServiceName);
        var proxy2 = client2.CreateProxy<ITestService>(EventFilterServiceName);

        var hub = _serverFixture.Server.ServiceRegistry
            .GetServiceRegistration(EventFilterServiceName).EventHub;

        var count1 = new AsyncCounter();
        var count2 = new AsyncCounter();

        // both clients subscribe without explicit filters: the framework is expected
        // to attach a SessionEventFilter automatically, because the event is typed
        // as EventHandler<SessionEventArgs>
        proxy1.SessionEvent += (s, e) => count1++;
        proxy2.SessionEvent += (s, e) => count2++;

        await WaitUntilAsync(
            () => hub.GetHandlerCount(nameof(ITestService.SessionEvent)) == 2,
            timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);

        // client 1 fires — only client 1 should receive
        proxy1.FireSessionEvent();
        await count1.WaitForValue(1).Timeout(5).ConfigureAwait(false);
        Assert.Equal(1, count1.Value);
        Assert.False(await count2.WaitForValue(1).Expire(0.5).ConfigureAwait(false));

        // client 2 fires — only client 2 should receive
        proxy2.FireSessionEvent();
        await count2.WaitForValue(1).Timeout(5).ConfigureAwait(false);
        Assert.Equal(1, count2.Value);
        Assert.False(await count1.WaitForValue(2).Expire(0.5).ConfigureAwait(false));
        Assert.Equal(1, count1.Value);

        CheckServerErrorCount();
    }
}