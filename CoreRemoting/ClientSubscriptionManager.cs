using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;

namespace CoreRemoting;

/// <summary>
/// Owns all client-side event subscription bookkeeping: the subscription
/// tracker, the replay registry, pending server-side removals and the
/// subscription service invoker. Replays subscriptions after reconnects.
/// </summary>
internal sealed class ClientSubscriptionManager : IDisposable
{
    private readonly SubscriptionTracker _tracker = new();
    private readonly SubscriptionReplayRegistry _replayRegistry = new();
    private readonly ConcurrentDictionary<Guid, Task> _pendingUnsubscribes = new();
    private readonly Lazy<IServiceInvoker<IServerSubscriptionService>> _invoker;
    private readonly IMethodCallMessageBuilder _messageBuilder;
    private readonly ISerializerAdapter _serializer;
    private readonly Func<MethodCallMessage, Task> _invokeRpc;
    private readonly Func<bool> _isConnected;
    private readonly Action<Exception> _onError;

    /// <summary>
    /// Event: Fires when the client's event subscriptions could not be
    /// resynchronized with the server after a reconnect.
    /// </summary>
    public event EventHandler<SubscriptionDesyncEventArgs> DesyncDetected;

    /// <summary>
    /// Creates a new instance of the ClientSubscriptionManager class.
    /// </summary>
    /// <param name="messageBuilder">Builder used to construct replay RPC messages.</param>
    /// <param name="serializer">Serializer used when building replay RPC messages.</param>
    /// <param name="invokeRpc">RPC callback used to send replayed subscription calls.</param>
    /// <param name="isConnected">Predicate reflecting the client's logical connection state.</param>
    /// <param name="onError">Error reporting callback.</param>
    /// <param name="invokerFactory">Factory creating the subscription service invoker on first use.</param>
    public ClientSubscriptionManager(
        IMethodCallMessageBuilder messageBuilder,
        ISerializerAdapter serializer,
        Func<MethodCallMessage, Task> invokeRpc,
        Func<bool> isConnected,
        Action<Exception> onError,
        Func<IServiceInvoker<IServerSubscriptionService>> invokerFactory)
    {
        _messageBuilder = messageBuilder;
        _serializer = serializer;
        _invokeRpc = invokeRpc;
        _isConnected = isConnected;
        _onError = onError;
        _invoker = new Lazy<IServiceInvoker<IServerSubscriptionService>>(invokerFactory);
    }

    /// <summary>
    /// Gets the client-side subscription tracker.
    /// </summary>
    public SubscriptionTracker Tracker => _tracker;

    /// <summary>
    /// Gets the client-side subscription replay registry.
    /// </summary>
    public SubscriptionReplayRegistry ReplayRegistry => _replayRegistry;

    /// <summary>
    /// Gets the number of subscriptions whose server-side removal is still
    /// in flight.
    /// </summary>
    public int PendingUnsubscribeCount => _pendingUnsubscribes.Count;

    /// <summary>
    /// Gets the tasks of all in-flight server-side removals.
    /// </summary>
    public ICollection<Task> PendingUnsubscribeTasks => _pendingUnsubscribes.Values;

    /// <summary>
    /// Tracks an event accessor call for subscription bookkeeping and replay.
    /// Called by service proxies and invokers on every intercepted call.
    /// </summary>
    /// <param name="serviceName">Name of the remote service owning the event.</param>
    /// <param name="method">The intercepted <c>add_*</c> or <c>remove_*</c> accessor method.</param>
    /// <param name="mappedArgs">Mapped arguments of the accessor call.</param>
    public void TrackCall(string serviceName, MethodInfo method, object[] mappedArgs)
    {
        var handlerKey = SubscriptionTracker.ExtractHandlerKey(mappedArgs);

        _tracker.Track(method, handlerKey);
        _replayRegistry.Track(serviceName, method, mappedArgs, handlerKey);
    }

    /// <summary>
    /// Verifies the server's subscription state against the client's tracker and
    /// replays all stored subscriptions if they differ.
    /// </summary>
    /// <returns>True if no replay was needed or the replay verified successfully; otherwise false.</returns>
    public async Task<bool> RestoreAsync()
    {
        if (_replayRegistry.Count == 0)
            return true;

        try
        {
            var clientChecksum = _tracker.Checksum;
            var serverChecksum =
                await GetServerSubscriptionChecksumAsync()
                    .ConfigureAwait(false);

            if (serverChecksum == clientChecksum)
                return true;

            await ResubscribeAllAsync()
                .ConfigureAwait(false);

            clientChecksum = _tracker.Checksum;
            serverChecksum =
                await GetServerSubscriptionChecksumAsync()
                    .ConfigureAwait(false);

            if (serverChecksum != clientChecksum)
            {
                DesyncDetected?.Invoke(
                    this,
                    new SubscriptionDesyncEventArgs(clientChecksum, serverChecksum));

                _onError(new RemotingException(
                    $"Subscription resynchronization failed (client: {clientChecksum}, server: {serverChecksum})."));

                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _onError(ex);
            return false;
        }
    }

    /// <summary>
    /// Notifies the server that the given handlers should be removed.
    /// Awaitable; propagates RPC failures to the caller.
    /// </summary>
    /// <param name="handlerKeys">Handler keys to remove on the server.</param>
    public async Task NotifyServerUnsubscribeAsync(Guid[] handlerKeys)
    {
        if (handlerKeys is null or { Length: 0 })
            return;

        if (!_isConnected())
            return;

        await _invoker.Value
            .Invoke(s => s.RemoveHandlers(handlerKeys))
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Schedules server-side removal of the given handlers.
    /// Deduplicated on a best-effort basis: if a removal for the same key is
    /// already in flight, the existing task is reused. Under a rare race two
    /// RPCs may be issued for the same key — harmless, because
    /// <c>IServerSubscriptionService.RemoveHandlers</c> is idempotent.
    /// Errors are reported via the error callback, not propagated.
    /// </summary>
    /// <param name="handlerKeys">Handler keys to remove on the server.</param>
    public Task ScheduleServerUnsubscribe(Guid[] handlerKeys)
    {
        if (handlerKeys is null or { Length: 0 })
            return Task.CompletedTask;

        var tasks = new Task[handlerKeys.Length];

        for (var i = 0; i < handlerKeys.Length; i++)
            tasks[i] = _pendingUnsubscribes.GetOrAdd(handlerKeys[i], StartUnsubscribe);

        return Task.WhenAll(tasks);
    }

    private Task StartUnsubscribe(Guid key) => Task.Run(async () =>
    {
        try
        {
            await NotifyServerUnsubscribeAsync([key]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _onError(ex);
        }
        finally
        {
            _pendingUnsubscribes.TryRemove(key, out _);
        }
    });

    /// <summary>
    /// Replays all stored event subscriptions on the current connection.
    /// The replayed <c>add_*</c> calls are not re-tracked on the client side,
    /// because the tracker already accounts for them.
    /// </summary>
    private async Task ResubscribeAllAsync()
    {
        foreach (var entry in _replayRegistry.Snapshot())
        {
            for (var i = 0; i < entry.Count; i++)
            {
                var message =
                    _messageBuilder.BuildMethodCallMessage(
                        serializer: _serializer,
                        remoteServiceName: entry.ServiceName,
                        targetMethod: entry.AddMethod,
                        args: entry.MappedArgs);

                await _invokeRpc(message)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Asks the server for the subscription checksum of the current session.
    /// </summary>
    private async Task<string> GetServerSubscriptionChecksumAsync()
    {
        return await _invoker.Value
            .Invoke(s => s.GetSubscriptionChecksum())
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Clears the replay registry. The tracker is intentionally kept.
    /// </summary>
    public void Clear() =>
        _replayRegistry.Clear();

    /// <summary>
    /// Frees managed resources.
    /// </summary>
    public void Dispose()
    {
        if (_invoker.IsValueCreated)
        {
            _invoker.Value.Dispose();
        }
    }
}
