using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Castle.DynamicProxy;
using CoreRemoting.Authentication;
using CoreRemoting.Channels;
using CoreRemoting.Channels.Tcp;
using CoreRemoting.Encryption;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;
using CoreRemoting.Serialization.Bson;
using CoreRemoting.Threading;
using CoreRemoting.Toolbox;

namespace CoreRemoting;

/// <summary>
/// Provides remoting functionality on client side.
/// </summary>
/// <remarks>
/// This class is the orchestrator that wires together the client-side
/// collaborators, each of which owns a distinct concern:
/// <list type="bullet">
/// <item><see cref="ClientSessionState"/> — session identity, shared secret and resume state</item>
/// <item><see cref="ActiveCallRegistry"/> — in-flight RPC calls</item>
/// <item><see cref="ClientHeartbeat"/> — keep-alive ping/pong and dead-connection detection</item>
/// <item><see cref="AutoReconnectController"/> — background reconnect loop</item>
/// <item><see cref="ClientSubscriptionManager"/> — event subscription bookkeeping and replay</item>
/// <item><see cref="ClientAuthenticator"/> — client side of the authentication protocol</item>
/// <item><see cref="ClientMessageDispatcher"/> — routing of inbound wire messages</item>
/// <item><see cref="ClientInstanceRegistry"/> — static registry of client instances</item>
/// </list>
/// The client itself keeps the connection lifecycle (connect / disconnect / dispose)
/// and exposes the public API as a thin facade over the collaborators.
/// </remarks>
public sealed class RemotingClient : IRemotingClient
{
    #region Fields

    private IClientChannel _channel;
    private IRawMessageTransport _rawMessageTransport;
    private readonly ISessionKeyPair _keyPair;
    private readonly ClientDelegateRegistry _delegateRegistry;
    private readonly ClientConfig _config;
    private readonly AsyncLock _channelLock;
    private readonly AsyncLock _connectLock;
    private readonly ActiveCallRegistry _activeCalls;
    private readonly ClientSessionState _session;
    private readonly GoodbyeCoordinator _goodbye;
    private readonly ClientHeartbeat _heartbeat;
    private readonly AutoReconnectController _reconnect;
    private readonly ClientSubscriptionManager _subscriptions;
    private readonly ClientAuthenticator _authenticator;
    private readonly ClientMessageDispatcher _dispatcher;
    private readonly AsyncCountdownEvent _currentlyPendingMessagesCounter;
    private TaskCompletionSource<bool> _handshakeCompletedTaskSource;
    private AtomicBool _isDisposing;
    private AtomicBool _isConnected;
    private AtomicBool _manualDisconnect;
    private volatile bool _hasConnectedBefore;
    private long _connectionGeneration;

    // Each established connection is represented by an immutable context object.
    // Disconnect handling is bound to that exact context, so a late event from an
    // old connection cannot be mistaken for the current one.
    private volatile ClientConnection _currentConnection;
    private Task _pendingConnectTask;
    private Task _pendingDisconnectTask;
    private Action _disconnectHandler;
    private readonly object _disconnectHandlerLock = new();

    /// <summary>
    /// Event: Fires after client was disconnected.
    /// </summary>
    public event Action AfterDisconnect;

    /// <summary>
    /// Event: Fires after the client successfully connected to the server
    /// (including the initial connect and every successful reconnect).
    /// </summary>
    public event Action AfterConnect;

    /// <summary>
    /// Event: Fires after the client reconnected following an unexpected loss of
    /// connection (e.g. a server restart). Provides information about whether the
    /// session was resumed and whether event subscriptions were restored.
    /// </summary>
    public event EventHandler<ReconnectedEventArgs> Reconnected;

    /// <summary>
    /// Event: Fires when the client detected that its event subscriptions could not
    /// be resynchronized with the server after a reconnect.
    /// </summary>
    public event EventHandler<SubscriptionDesyncEventArgs> SubscriptionsDesyncDetected;

    #endregion

    #region Construction

    /// <summary>
    /// Creates a new instance of the RemotingClient class.
    /// </summary>
    /// <param name="config">Configuration settings</param>
    public RemotingClient(ClientConfig config)
    {
        if (config == null)
            throw new ArgumentException("No config provided and no default configuration found.");

        MethodCallMessageBuilder = new MethodCallMessageBuilder();
        MessageEncryptionManager = new MessageEncryptionManager();
        Serializer = config.Serializer ?? new BsonSerializerAdapter();
        MessageEncryption = config.MessageEncryption;
        ProxyBuilder = config.ProxyBuilder ?? new RemotingProxyBuilder();

        _config = config;

        _keyPair = config.PrivateKeyBlob != null
            ? SessionKeyPairFactory.FromPrivateKey(config.PrivateKeyBlob)
            : SessionKeyPairFactory.Generate(MessageEncryption, config.KeySize);

        _channelLock = new();
        _connectLock = new();
        _currentlyPendingMessagesCounter = new(initialCount: 1);
        _delegateRegistry = new();
        _activeCalls = new ActiveCallRegistry();
        _session = new ClientSessionState(config);
        _goodbye = new GoodbyeCoordinator();
        _handshakeCompletedTaskSource = new();

        _subscriptions = new ClientSubscriptionManager(
            messageBuilder: MethodCallMessageBuilder,
            serializer: Serializer,
            invokeRpc: message => InvokeRemoteMethod(message),
            isConnected: () => _isConnected.Value,
            onError: OnError,
            invokerFactory: () => CreateInvoker<IServerSubscriptionService>());

        // forward the desync event with the client as sender (public API)
        _subscriptions.DesyncDetected += (_, args) =>
            SubscriptionsDesyncDetected?.Invoke(this, args);

        _authenticator = new ClientAuthenticator(
            config: config,
            session: _session,
            keyPair: _keyPair,
            messageEncryption: MessageEncryption,
            encryptionManager: MessageEncryptionManager,
            serializer: Serializer,
            transportAccessor: () => _rawMessageTransport);

        _heartbeat = new ClientHeartbeat(
            config: config,
            encryptionManager: MessageEncryptionManager,
            serializer: Serializer,
            keyPair: _keyPair,
            session: _session,
            hasSession: () => HasSession,
            transportAccessor: () => _rawMessageTransport,
            onConnectionLost: HandleConnectionLost,
            onSessionMissing: OnHeartbeatSessionMissing);

        _reconnect = new AutoReconnectController(
            config: config,
            mayReconnect: () => !_isDisposing.Value && !_manualDisconnect.Value,
            isConnectedWithSession: () => IsConnected && HasSession,
            connect: ConnectAsync,
            onError: OnError);

        _dispatcher = new ClientMessageDispatcher(
            config: config,
            messageEncryption: MessageEncryption,
            encryptionManager: MessageEncryptionManager,
            serializer: Serializer,
            keyPair: _keyPair,
            session: _session,
            activeCalls: _activeCalls,
            authenticator: _authenticator,
            heartbeat: _heartbeat,
            goodbye: _goodbye,
            delegateRegistry: _delegateRegistry,
            subscriptions: _subscriptions,
            isTransportConnected: () => IsConnected,
            isLogicallyConnected: () => _isConnected.Value,
            hasSession: () => HasSession,
            currentConnection: () => _currentConnection,
            disconnectCurrentQuietly: DisconnectCurrentQuietlyAsync,
            afterDisconnect: () => AfterDisconnect?.Invoke(),
            handshakeSucceeded: () => _handshakeCompletedTaskSource.TrySetResult(true),
            handshakeFailed: ex => _handshakeCompletedTaskSource.TrySetException(ex),
            signalMessageProcessed: () => _currentlyPendingMessagesCounter.Signal());

        _channel = config.Channel ?? new TcpClientChannel();

        _channel.Init(this);
        _rawMessageTransport = _channel.RawMessageTransport;
        _rawMessageTransport.ReceiveMessage += _dispatcher.OnMessage;
        _rawMessageTransport.ErrorOccured += (s, exception) =>
        {
            if (exception != null)
                throw exception;

            throw new NetworkException(s);
        };

        ClientInstanceRegistry.Register(config.UniqueClientInstanceName, this);

        if (!config.IsDefault)
            return;

        if (ClientInstanceRegistry.Default == null)
            ClientInstanceRegistry.Default = this;
    }

    /// <summary>
    /// Attaches a disconnect handler that is bound to the specified connection context.
    /// </summary>
    /// <param name="connection">The connection context whose disconnect events should be handled.</param>
    /// <remarks>
    /// Any previously attached disconnect handler is removed before the new handler is subscribed.
    /// </remarks>
    private void AttachDisconnectHandler(ClientConnection connection)
    {
        lock (_disconnectHandlerLock)
        {
            if (_disconnectHandler != null && _channel != null)
                _channel.Disconnected -= _disconnectHandler;

            _disconnectHandler = () => OnDisconnected(connection);

            if (_channel != null)
                _channel.Disconnected += _disconnectHandler;
        }
    }

    /// <summary>
    /// Detaches the currently subscribed disconnect handler from the channel.
    /// </summary>
    private void DetachDisconnectHandler()
    {
        lock (_disconnectHandlerLock)
        {
            if (_disconnectHandler == null)
                return;

            if (_channel != null)
                _channel.Disconnected -= _disconnectHandler;

            _disconnectHandler = null;
        }
    }

    /// <summary>
    /// Handles a disconnect notification for a specific connection context.
    /// </summary>
    /// <param name="connection">The connection context reported by the channel.</param>
    /// <remarks>
    /// This is a thin asynchronous adapter. It ignores stale connections and routes
    /// disconnect errors to <see cref="OnError"/>.
    /// </remarks>
    private async void OnDisconnected(ClientConnection connection)
    {
        if (!ReferenceEquals(_currentConnection, connection))
            return;

        try
        {
            Task disconnectTask;

            using (await _connectLock)
            {
                if (!ReferenceEquals(_currentConnection, connection))
                    return;

                disconnectTask = BeginDisconnectAsync(connection, quiet: true);
            }

            await disconnectTask
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnError(ex);
        }
    }

    /// <summary>
    /// Claims the disconnect operation for the specified connection and starts cleanup.
    /// </summary>
    /// <param name="connection">The connection to disconnect.</param>
    /// <param name="quiet">When <c>true</c>, no goodbye message is sent to the server.</param>
    /// <returns>A task that completes when the disconnect cleanup has finished.</returns>
    /// <remarks>
    /// The caller must hold <c>_connectLock</c>. The returned task is awaited outside
    /// the lock so that slow disconnect work does not block connect operations.
    /// </remarks>
    private Task BeginDisconnectAsync(ClientConnection connection, bool quiet)
    {
        // Caller holds _connectLock.
        if (!ReferenceEquals(_currentConnection, connection))
            return connection.DisconnectTask;

        if (!connection.TryClaimDisconnect())
            return connection.DisconnectTask;

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        connection.SetDisconnectTask(completion);

        _currentConnection = null;
        _isConnected.Reset();

        DetachDisconnectHandler();
        _heartbeat.Stop();

        var (graceful, hasSession, sessionId, sessionKey) =
            _session.CaptureAndClear();

        _pendingDisconnectTask = completion.Task;

        var cleanup = RunDisconnectCleanupAsync(
            connection,
            quiet,
            graceful,
            hasSession,
            sessionId,
            sessionKey);

        cleanup.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                    completion.TrySetException(t.Exception?.InnerException ?? t.Exception);
                else if (t.IsCanceled)
                    completion.TrySetCanceled();
                else
                    completion.TrySetResult(true);

                if (ReferenceEquals(_pendingDisconnectTask, completion.Task))
                    Interlocked.CompareExchange(ref _pendingDisconnectTask, null, completion.Task);
            },
            System.Threading.CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return completion.Task;
    }

    /// <summary>
    /// Performs the slow part of disconnect cleanup for a claimed connection.
    /// </summary>
    /// <param name="connection">The connection being disconnected.</param>
    /// <param name="quiet">When <c>true</c>, no goodbye message is sent to the server.</param>
    /// <param name="graceful">When <c>true</c>, the server closed the session gracefully.</param>
    /// <param name="hasSession">When <c>true</c>, a session was captured before disconnect.</param>
    /// <param name="sessionId">The captured session identifier.</param>
    /// <param name="sessionKey">The captured session key.</param>
    /// <returns>A task that completes when cleanup has finished.</returns>
    private async Task RunDisconnectCleanupAsync(
        ClientConnection connection,
        bool quiet,
        bool graceful,
        bool hasSession,
        Guid sessionId,
        byte[] sessionKey)
    {
        _currentlyPendingMessagesCounter.Signal();

        await _currentlyPendingMessagesCounter.WaitAsync()
            .ExpireMs(_config.WaitTimeForCurrentlyProcessedMessagesOnDispose)
            .ConfigureAwait(false);

        var activeCalls =
            await _activeCalls.TakeAllAsync()
                .ConfigureAwait(false);

        if (!quiet &&
            hasSession &&
            connection.Channel != null &&
            connection.Channel.IsConnected &&
            connection.Channel.RawMessageTransport != null)
        {
            var sharedSecret =
                MessageEncryption
                    ? sessionKey ?? sessionId.ToByteArray()
                    : null;

            var goodbyeMessage =
                new GoodbyeMessage
                {
                    SessionId = sessionId
                };

            var wireMessage =
                MessageEncryptionManager.CreateWireMessage(
                    messageType: "goodbye",
                    serializer: Serializer,
                    serializedMessage: Serializer.Serialize(goodbyeMessage),
                    keyPair: _keyPair,
                    sharedSecret: sharedSecret);

            var rawData = Serializer.Serialize(wireMessage);

            _goodbye.Expect(connection.Generation);

            try
            {
                await connection.Channel.RawMessageTransport.SendMessageAsync(rawData)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnError(ex);
            }

            await _goodbye.WaitAsync(_config.WaitTimeForGoodbyeOnDisconnect)
                .ConfigureAwait(false);

            _goodbye.ClearExpectation(connection.Generation);
        }

        if (connection.Channel != null)
        {
            try
            {
                using (await _channelLock)
                {
                    if (connection.Channel is IClientChannel channel)
                        await channel.DisconnectAsync()
                            .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                OnError(ex);
            }
        }

        if (activeCalls != null)
        {
            foreach (var activeCall in activeCalls)
            {
                if (graceful)
                {
                    activeCall.Value.Error = false;
                    activeCall.Value.RemoteException = null;
                    activeCall.Value.TaskSource.TrySetResult(null);
                }
                else
                {
                    activeCall.Value.Error = true;
                    activeCall.Value.RemoteException = new RemoteInvocationException("Server Disconnected");
                    activeCall.Value.TaskSource.TrySetResult(null);
                }
            }
        }

        _handshakeCompletedTaskSource = new();
        _authenticator.ResetAfterDisconnect();

        _reconnect.EnsureRunning();
    }

    /// <summary>
    /// Verifies that the specified connection is still the current connection.
    /// </summary>
    /// <param name="connection">The connection to verify.</param>
    /// <exception cref="OperationCanceledException">
    /// Thrown when the connection was replaced or disconnected during connect.
    /// </exception>
    private void EnsureConnectionStillCurrent(ClientConnection connection)
    {
        if (!ReferenceEquals(_currentConnection, connection))
            throw new OperationCanceledException("Connection was replaced or disconnected during connect.");
    }

    /// <summary>
    /// Clears the pending connect task if it still references the specified task.
    /// </summary>
    /// <param name="task">The connect task to clear.</param>
    private void ClearPendingConnectTask(Task task)
    {
        if (ReferenceEquals(_pendingConnectTask, task))
            Interlocked.CompareExchange(ref _pendingConnectTask, null, task);
    }

    /// <summary>
    /// Clears the pending disconnect task if it still references the specified task.
    /// </summary>
    /// <param name="task">The disconnect task to clear.</param>
    private void ClearPendingDisconnectTask(Task task)
    {
        if (ReferenceEquals(_pendingDisconnectTask, task))
            Interlocked.CompareExchange(ref _pendingDisconnectTask, null, task);
    }

    /// <summary>
    /// Awaits a disconnect task and routes failures to <see cref="OnError"/>.
    /// </summary>
    /// <param name="disconnectTask">The disconnect task to await. May be <c>null</c>.</param>
    /// <returns>A task that completes when the disconnect task has been observed.</returns>
    private async Task AwaitDisconnectTaskAsync(Task disconnectTask)
    {
        if (disconnectTask == null)
            return;

        try
        {
            await disconnectTask
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnError(ex);
        }
    }

    /// <summary>
    /// Disconnects the current connection quietly (no goodbye message), if there is one.
    /// </summary>
    /// <returns>A task that completes when the disconnect has finished.</returns>
    private async Task DisconnectCurrentQuietlyAsync()
    {
        Task disconnectTask = null;

        using (await _connectLock)
        {
            var connection = _currentConnection;

            if (connection != null)
                disconnectTask = BeginDisconnectAsync(connection, quiet: true);
            else
                disconnectTask = _pendingDisconnectTask;
        }

        await AwaitDisconnectTaskAsync(disconnectTask)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Called by the heartbeat when it fires without an active session:
    /// triggers a disconnect of the current connection.
    /// </summary>
    private void OnHeartbeatSessionMissing()
    {
        var connection = _currentConnection;

        if (connection != null)
            OnDisconnected(connection);
    }

    /// <summary>
    /// Simulates a disconnect callback for a captured connection.
    /// </summary>
    /// <param name="connection">The connection to simulate as disconnected.</param>
    /// <returns>A task that completes when the simulated disconnect has finished.</returns>
    private Task SimulateDisconnectedCoreAsync(ClientConnection connection)
    {
        if (connection == null)
            return Task.CompletedTask;

        if (!ReferenceEquals(_currentConnection, connection))
            return connection.DisconnectTask;

        return SimulateDisconnectedInternalAsync(connection);
    }

    /// <summary>
    /// Performs the lock-protected part of a simulated disconnect.
    /// </summary>
    /// <param name="connection">The connection to simulate as disconnected.</param>
    /// <returns>A task that completes when the simulated disconnect has finished.</returns>
    private async Task SimulateDisconnectedInternalAsync(ClientConnection connection)
    {
        Task disconnectTask;

        using (await _connectLock)
        {
            if (!ReferenceEquals(_currentConnection, connection))
                return;

            disconnectTask = BeginDisconnectAsync(connection, quiet: true);
        }

        await disconnectTask
            .ConfigureAwait(false);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Gets or sets an utility class to create remoting proxies.
    /// </summary>
    internal RemotingProxyBuilder ProxyBuilder { get; set; }

    /// <summary>
    /// Gets a utility object for building remoting messages.
    /// </summary>
    internal IMethodCallMessageBuilder MethodCallMessageBuilder { get; set; }

    /// <summary>
    /// Gets a utility object to provide encryption of remoting messages.
    /// </summary>
    private IMessageEncryptionManager MessageEncryptionManager { get; }

    /// <summary>
    /// Gets the configured serializer.
    /// </summary>
    public ISerializerAdapter Serializer { get; }

    /// <summary>
    /// Gets the local client delegate registry.
    /// </summary>
    internal ClientDelegateRegistry ClientDelegateRegistry => _delegateRegistry;

    /// <summary>
    /// Gets the client-side subscription tracker.
    /// </summary>
    internal SubscriptionTracker SubscriptionTracker => _subscriptions.Tracker;

    /// <summary>
    /// Gets the client-side subscription replay registry.
    /// </summary>
    internal SubscriptionReplayRegistry SubscriptionReplay => _subscriptions.ReplayRegistry;

    /// <summary>
    /// Gets whether this client instance is being disposed.
    /// This is a point-in-time snapshot for guard checks only. To enter the
    /// dispose path, use <c>_isDisposing.TrySet()</c>; combining this property
    /// with <c>Set()</c> is racy.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal bool IsDisposing => _isDisposing.Value;

    /// <summary>
    /// Gets whether authentication of this client instance succeeded.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal bool IsAuthenticated => _authenticator.IsAuthenticated;

    /// <summary>
    /// Gets whether the server requested authentication for this connection.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal bool AuthenticationRequired => _session.AuthenticationRequired;

    /// <summary>
    /// Internal hook for background-operation failures. By default writes
    /// to <see cref="Trace"/>. Tests may replace it to assert failures.
    /// </summary>
    internal Action<Exception> ErrorHandler { get; set; } =
        ex => Trace.TraceWarning($"CoreRemoting client error: {ex}");

    /// <summary>
    /// Gets the number of subscriptions whose server-side removal is still
    /// in flight. Exposed for tests only.
    /// </summary>
    internal int PendingUnsubscribeCount => _subscriptions.PendingUnsubscribeCount;

    /// <summary>
    /// Gets the number of currently pending messages. Exposed for tests only.
    /// </summary>
    internal int PendingMessageCount => (int)_currentlyPendingMessagesCounter.CurrentCount;

    /// <summary>
    /// Gets or sets the invocation timeout in milliseconds.
    /// </summary>
    public int? InvocationTimeout { get; set; }

    /// <summary>
    /// Gets or sets whether messages should be encrypted or not.
    /// </summary>
    public bool MessageEncryption { get; private set; }

    /// <summary>
    /// Gets the configuration settings used by the CoreRemoting client instance.
    /// </summary>
    public ClientConfig Config => _config;

    /// <summary>
    /// Gets the public key of this CoreRemoting client instance.
    /// </summary>
    public byte[] PublicKey => _keyPair?.PublicKey;

    /// <summary>
    /// Gets the private key of this CoreRemoting client instance (for persisting the key between process restarts to enable session resume).
    /// </summary>
    public byte[] PrivateKey => _keyPair?.PrivateKey;

    /// <summary>
    /// Gets the ID of the current session (null, if no session has been established).
    /// </summary>
    public Guid? SessionId
    {
        get
        {
            if (IsDisposing)
                return null;

            return _session.SessionId;
        }
    }

    /// <summary>
    /// Gets the ID of a session that should be resumed on connection
    /// (the ID of the current session, or ClientConfig.ResumableSessionId, if no session is active).
    /// </summary>
    public Guid? ResumableSessionId
    {
        get
        {
            if (IsDisposing)
                return null;

            return _session.ResumableSessionId;
        }
    }

    /// <summary>
    /// Gets the resumable session signature to verify client authenticity.
    /// </summary>
    public byte[] SessionSignature =>
        ResumableSessionId?.ToByteArray() is byte[] sessionId
            ? _keyPair.CreateSignature(sessionId)
            : null;

    /// <summary>
    /// Gets the currently used key size.
    /// </summary>
    internal int KeySize => _keyPair.KeySize;

    /// <summary>
    /// Gets the currently used shared key size.
    /// </summary>
    internal int SharedKeySize => _session.SharedKeySize;

    /// <summary>
    /// Gets whether the connection to the server is established or not.
    /// </summary>
    /// <remarks>
    /// Note: this is the transport state, not the client's logical state —
    /// see the internal <see cref="_isConnected"/> flag for the latter.
    /// </remarks>
    public bool IsConnected => _channel?.IsConnected ?? false;

    /// <summary>
    /// Gets whether this CoreRemoting client instance has a session or not.
    /// </summary>
    public bool HasSession
    {
        get
        {
            if (IsDisposing)
                return false;

            return _session.HasSession;
        }
    }

    /// <summary>
    /// Gets the authenticated identity. May be null if authentication failed or if authentication is not configured.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    public RemotingIdentity Identity => _authenticator.Identity;

    /// <summary>
    /// Gets the handshake metadata message for the communication channel.
    /// </summary>
    public ClientHandshakeMessage HandshakeMessage => new()
    {
        MessageEncryption = MessageEncryption,
        ClientPublicKey = PublicKey,
        SharedKeySize = Config.SharedKeySize,
        ResumableSessionId = ResumableSessionId,
        SessionSignature = SessionSignature,
    };

    #endregion

    #region Connection management

    /// <summary>
    /// Connects this CoreRemoting client instance to the configured CoreRemoting server.
    /// </summary>
    /// <exception cref="RemotingException">Thrown, if no channel is configured.</exception>
    /// <exception cref="NetworkException">Thrown, if handshake with server failed.</exception>
    public void Connect() =>
        ConnectAsync().JustWait();

    /// <summary>
    /// Connects this CoreRemoting client instance to the configured CoreRemoting server.
    /// </summary>
    /// <exception cref="RemotingException">Thrown, if no channel is configured.</exception>
    /// <exception cref="NetworkException">Thrown, if handshake with server failed.</exception>
    public async Task ConnectAsync()
    {
        if (IsConnected && HasSession)
            return;

        ClientConnection connection = null;
        TaskCompletionSource<bool> connectCompletion = null;

        while (true)
        {
            Task waitTask = null;
            bool waitIsConnect = false;

            using (await _connectLock)
            {
                if (IsDisposing)
                    throw new ObjectDisposedException(nameof(RemotingClient));

                if (IsConnected && HasSession)
                    return;

                if (_pendingDisconnectTask != null)
                {
                    waitTask = _pendingDisconnectTask;
                }
                else if (_pendingConnectTask != null)
                {
                    waitTask = _pendingConnectTask;
                    waitIsConnect = true;
                }
                else
                {
                    if (_channel == null)
                        throw new RemotingException("No client channel configured.");

                    // an explicit connect ends any manual-disconnect suppression of auto-reconnect
                    _manualDisconnect.Reset();

                    var generation = Interlocked.Increment(ref _connectionGeneration);
                    connection = new ClientConnection(generation, _channel);
                    connectCompletion = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);

                    _pendingConnectTask = connectCompletion.Task;

                    await _activeCalls.ResetAsync();
                    _goodbye.Reset();
                    _goodbye.ClearExpectation();

                    _currentConnection = connection;

                    AttachDisconnectHandler(connection);

                    _isConnected.Set();

                    // reset heartbeat bookkeeping for the new connection
                    _heartbeat.ResetForNewConnection();

                    // prepare a fresh handshake/authentication cycle. This is also required for session resume,
                    // where the previous cycle's task sources are already completed and authentication must run again
                    _handshakeCompletedTaskSource = new();
                    _authenticator.ResetForConnect();

                    break;
                }
            }

            if (waitTask == null)
                continue;

            if (waitIsConnect)
            {
                await waitTask.ConfigureAwait(false);

                if (IsConnected && HasSession)
                    return;

                continue;
            }

            try
            {
                await waitTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnError(ex);
            }
        }

        ReconnectedEventArgs reconnectedArgs = null;

        // remember what we are trying to resume, so we can tell after the handshake
        // whether the session was actually resumed
        var requestedSessionId = ResumableSessionId;
        var isReconnect = _hasConnectedBefore;

        try
        {
            // clear any stale transport error left over from a previous connection,
            // so a reconnect isn't failed by the old socket's disconnect error
            if (connection.Channel.RawMessageTransport != null)
                connection.Channel.RawMessageTransport.LastException = null;

            await connection.Channel.ConnectAsync()
                .ConfigureAwait(false);

            EnsureConnectionStillCurrent(connection);

            if (connection.Channel.RawMessageTransport != null &&
                connection.Channel.RawMessageTransport.LastException != null)
                throw connection.Channel.RawMessageTransport.LastException;

            await _handshakeCompletedTaskSource.Task.Timeout(
                _config.ConnectionTimeout, () =>
                    throw new NetworkException("Handshake with server failed."))
                .ConfigureAwait(false);

            EnsureConnectionStillCurrent(connection);

            await _authenticator.AuthenticateAsync()
                .ConfigureAwait(false);

            EnsureConnectionStillCurrent(connection);

            // re-establish event subscriptions that the new connection (or a new
            // server instance) doesn't know about yet
            var subscriptionsRestored =
                await _subscriptions.RestoreAsync()
                    .ConfigureAwait(false);

            EnsureConnectionStillCurrent(connection);

            _heartbeat.Start();

            _hasConnectedBefore = true;

            if (isReconnect)
            {
                var sessionResumed =
                    requestedSessionId.HasValue &&
                    SessionId == requestedSessionId.Value;

                reconnectedArgs = new ReconnectedEventArgs(
                    sessionResumed: sessionResumed,
                    sessionId: SessionId ?? Guid.Empty,
                    subscriptionsRestored: subscriptionsRestored);
            }

            using (await _connectLock)
            {
                ClearPendingConnectTask(connectCompletion.Task);

                if (!ReferenceEquals(_currentConnection, connection))
                {
                    var canceled = new OperationCanceledException(
                        "Connection was disconnected before connect completed.");

                    connectCompletion.TrySetException(canceled);
                    throw canceled;
                }
            }

            connectCompletion.TrySetResult(true);
        }
        catch (SecurityException ex)
        {
            // an explicit authentication failure is a deterministic rejection:
            // suppress the background auto-reconnect and require an explicit
            // Connect retry (which resets the suppression)
            _manualDisconnect.Set();

            Task rollbackTask = null;

            using (await _connectLock)
            {
                ClearPendingConnectTask(connectCompletion.Task);

                if (ReferenceEquals(_currentConnection, connection))
                    rollbackTask = BeginDisconnectAsync(connection, quiet: true);
            }

            await AwaitDisconnectTaskAsync(rollbackTask)
                .ConfigureAwait(false);

            connectCompletion.TrySetException(ex);

            throw;
        }
        catch (Exception ex)
        {
            Task rollbackTask = null;

            using (await _connectLock)
            {
                ClearPendingConnectTask(connectCompletion.Task);

                if (ReferenceEquals(_currentConnection, connection))
                    rollbackTask = BeginDisconnectAsync(connection, quiet: true);
            }

            await AwaitDisconnectTaskAsync(rollbackTask)
                .ConfigureAwait(false);

            connectCompletion.TrySetException(ex);

            throw;
        }

        AfterConnect?.Invoke();

        if (reconnectedArgs != null)
            Reconnected?.Invoke(this, reconnectedArgs);
    }

    /// <summary>
    /// Disconnects from the server. The server is actively notified about disconnection.
    /// </summary>
    /// <param name="quiet">When set to true, no goodbye message is sent to the server</param>
    public void Disconnect(bool quiet = false) =>
        DisconnectAsync(quiet).JustWait();

    /// <summary>
    /// Disconnects from the server. The server is actively notified about disconnection.
    /// </summary>
    /// <param name="quiet">When set to true, no goodbye message is sent to the server</param>
    public async Task DisconnectAsync(bool quiet = false)
    {
        // a manual disconnect suppresses automatic reconnection
        _manualDisconnect.Set();
        _reconnect.Cancel();

        // A graceful disconnect (goodbye sent) ends the session on the server, so the
        // next connect must start fresh instead of requesting a resume of a session
        // that no longer exists. A quiet disconnect leaves the session parked and
        // resumable, so the remembered session id is kept in that case.
        if (!quiet)
            _session.ForgetResumeIdentity();

        Task disconnectTask = null;

        using (await _connectLock)
        {
            var connection = _currentConnection;

            if (connection != null)
                disconnectTask = BeginDisconnectAsync(connection, quiet);
            else
                disconnectTask = _pendingDisconnectTask;
        }

        await AwaitDisconnectTaskAsync(disconnectTask)
            .ConfigureAwait(false);

        AfterDisconnect?.Invoke();
    }

    /// <summary>
    /// Kills the client transport without sending a goodbye message (simulates network failure).
    /// </summary>
    /// <param name="delayMs">Delay, in milliseconds.</param>
    /// <remarks>
    /// This method is used for unit testing only.
    /// </remarks>
    internal async Task HardKill(int delayMs = 200)
    {
        // simulate network failure
        await _channel.DisconnectAsync()
            .ConfigureAwait(false);

        // wait for the server-side disconnect handling (parking) to complete
        await Task.Delay(delayMs)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Simulates server disconnect race, exposed for unit tests only.
    /// </summary>
    internal Task SimulateDisconnectRace() =>
        _activeCalls.InvalidateAsync();

    /// <summary>
    /// Gets the current connection generation, exposed for unit tests only.
    /// </summary>
    internal long ConnectionGenerationForTest =>
        Interlocked.Read(ref _connectionGeneration);

    /// <summary>
    /// Gets the current connection context, exposed for unit tests only.
    /// </summary>
    internal ClientConnection CurrentConnectionForTest =>
        _currentConnection;

    /// <summary>
    /// Simulates a late transport Disconnect callback for a captured connection,
    /// exposed for unit tests only.
    /// </summary>
    /// <param name="connection">The captured connection context to simulate as disconnected.</param>
    /// <returns>A task that completes when the simulated disconnect has finished.</returns>
    internal Task SimulateDisconnectedAsync(ClientConnection connection) =>
        SimulateDisconnectedCoreAsync(connection);

    #endregion

    #region Message handling and subscription bookkeeping (facade)

    /// <summary>
    /// Reports a background-operation failure through <see cref="ErrorHandler"/>.
    /// </summary>
    private void OnError(Exception ex)
    {
        try
        {
            ErrorHandler?.Invoke(ex);
        }
        catch
        {
            // ignore exceptions in user error handler
        }
    }

    /// <summary>
    /// Notifies the server that the given handlers should be removed.
    /// Awaitable; propagates RPC failures to the caller.
    /// </summary>
    internal Task NotifyServerUnsubscribeAsync(Guid[] handlerKeys) =>
        _subscriptions.NotifyServerUnsubscribeAsync(handlerKeys);

    /// <summary>
    /// Schedules server-side removal of the given handlers.
    /// Deduplicated on a best-effort basis: if a removal for the same key is
    /// already in flight, the existing task is reused. Under a rare race two
    /// RPCs may be issued for the same key — harmless, because
    /// <c>IServerSubscriptionService.RemoveHandlers</c> is idempotent.
    /// Errors are reported via <see cref="ErrorHandler"/>, not propagated.
    /// </summary>
    internal Task ScheduleServerUnsubscribe(Guid[] handlerKeys) =>
        _subscriptions.ScheduleServerUnsubscribe(handlerKeys);

    /// <summary>
    /// Tracks an event accessor call for subscription bookkeeping and replay.
    /// Called by service proxies and invokers on every intercepted call.
    /// </summary>
    /// <param name="serviceName">Name of the remote service owning the event.</param>
    /// <param name="method">The intercepted <c>add_*</c> or <c>remove_*</c> accessor method.</param>
    /// <param name="mappedArgs">Mapped arguments of the accessor call.</param>
    internal void TrackSubscriptionCall(string serviceName, MethodInfo method, object[] mappedArgs) =>
        _subscriptions.TrackCall(serviceName, method, mappedArgs);

    /// <summary>
    /// Handles a connection that was detected as dead by the heartbeat:
    /// tears the connection down quietly and starts the auto-reconnect loop.
    /// </summary>
    private void HandleConnectionLost()
    {
        if (!_isConnected.Value)
            return;

        _heartbeat.ResetForNewConnection();

        _ = Task.Run(async () =>
        {
            try
            {
                await DisconnectCurrentQuietlyAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnError(ex);
            }
            finally
            {
                AfterDisconnect?.Invoke();
                _reconnect.EnsureRunning();
            }
        });
    }

    #endregion

    #region RPC

    /// <summary>
    /// Calls a method on a remote service.
    /// </summary>
    /// <param name="methodCallMessage">Details of the remote method to be invoked</param>
    /// <param name="oneWay">Invoke method without waiting for or processing result.</param>
    /// <returns>Results of the remote method invocation</returns>
    internal async Task<ClientRpcContext> InvokeRemoteMethod(MethodCallMessage methodCallMessage, bool oneWay = false)
    {
        if (!IsConnected)
            await ConnectAsync()
                .ConfigureAwait(false);

        var signalCount = oneWay ? 0 : 1;
        _currentlyPendingMessagesCounter.AddCount(signalCount);

        if (!_isConnected.Value)
        {
            _currentlyPendingMessagesCounter.Signal(signalCount);
            throw new RemoteInvocationException("Client disconnected");
        }

        // the null check and the registration must be atomic: a disconnect that
        // lands between two separate lock regions would either null the
        // dictionary (NullReferenceException on Add) or register the call in a
        // dead dictionary that nobody ever completes
        var clientRpcContext =
            await _activeCalls.RegisterAsync()
                .ConfigureAwait(false);

        if (clientRpcContext == null)
        {
            _currentlyPendingMessagesCounter.Signal(signalCount);
            throw new RemoteInvocationException("Server disconnected");
        }

        var wireMessage =
            MessageEncryptionManager.CreateWireMessage(
                messageType: "rpc",
                serializer: Serializer,
                serializedMessage: Serializer.Serialize(methodCallMessage),
                sharedSecret: _session.SharedSecret,
                keyPair: _keyPair,
                uniqueCallKey: clientRpcContext.UniqueCallKey.ToByteArray());

        var rawData = Serializer.Serialize(wireMessage);

        _rawMessageTransport.LastException = null;

        await _rawMessageTransport.SendMessageAsync(rawData)
            .ConfigureAwait(false);

        if (_rawMessageTransport.LastException != null)
        {
            await _activeCalls.RemoveAsync(clientRpcContext.UniqueCallKey)
                .ConfigureAwait(false);

            clientRpcContext.Dispose();
            throw _rawMessageTransport.LastException;
        }

        if (oneWay || clientRpcContext.ResultMessage != null)
            return clientRpcContext;

        await clientRpcContext.Task.Timeout(
            _config.InvocationTimeout,
            $"Invocation timeout ({_config.InvocationTimeout}) exceeded.")
            .ConfigureAwait(false);

        return clientRpcContext;
    }

    #endregion

    #region Proxy management

    /// <summary>
    /// Creates a proxy object to provide access to a remote service.
    /// </summary>
    /// <typeparam name="T">Type of the shared interface of the remote service</typeparam>
    /// <param name="serviceName">Unique name of the remote service</param>
    /// <returns>Proxy object</returns>
    public T CreateProxy<T>(string serviceName = "") =>
        ProxyBuilder.CreateProxy<T>(this, serviceName);

    /// <summary>
    /// Creates a proxy object to provide access to a remote service.
    /// </summary>
    /// <param name="serviceInterfaceType">Interface type of the remote service</param>
    /// <param name="serviceName">Unique name of the remote service</param>
    /// <returns>Proxy object</returns>
    public object CreateProxy(Type serviceInterfaceType, string serviceName = "")
    {
        var createMethodInfo = new Func<string, int>(CreateProxy<int>).Method.GetGenericMethodDefinition();
        var createProxyFunc = createMethodInfo.MakeGenericMethod([serviceInterfaceType]);
        return createProxyFunc.Invoke(this, [serviceName]);
    }

    /// <summary>
    /// Creates a proxy object to provide access to a remote service.
    /// </summary>
    /// <param name="serviceReference">Reference to remote service registration (This is not an object reference!)</param>
    /// <returns>Proxy object</returns>
    public object CreateProxy(ServiceReference serviceReference)
    {
        var serviceInterfaceType = Type.GetType(serviceReference.ServiceInterfaceTypeName);
        return CreateProxy(serviceInterfaceType, serviceReference.ServiceName);
    }

    /// <summary>
    /// Creates a service invoker that provides access to a remote service without generating a proxy.
    /// </summary>
    /// <typeparam name="TService">Type of the remote service contract (interface or class)</typeparam>
    /// <param name="serviceName">Unique name of the remote service</param>
    /// <returns>Service invoker object</returns>
    public IServiceInvoker<TService> CreateInvoker<TService>(string serviceName = "")
        where TService : class =>
        new ServiceInvoker<TService>(this, serviceName);

    /// <summary>
    /// Shuts a specified service proxy down and frees resources.
    /// </summary>
    /// <remarks>
    /// The server-side removal of subscriptions registered through this proxy
    /// is scheduled asynchronously (fire-and-forget). Callers that need to await
    /// the server-side cleanup should use <see cref="ShutdownProxyAsync"/>.
    /// </remarks>
    /// <param name="serviceProxy">Proxy object that should be shut down</param>
    public void ShutdownProxy(object serviceProxy)
    {
        var keys = ShutdownLocal(serviceProxy);
        _ = ScheduleServerUnsubscribe(keys);
    }

    /// <summary>
    /// Shuts a specified service proxy down and frees resources, awaiting the
    /// server-side removal of its subscriptions.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="ShutdownProxy"/>, this method awaits the RPC that tells
    /// the server to drop the proxy's subscriptions. Use it when deterministic
    /// cleanup is required (e.g. in tests or before returning a proxy to a pool).
    /// </remarks>
    /// <param name="serviceProxy">Proxy object that should be shut down</param>
    public async Task ShutdownProxyAsync(object serviceProxy)
    {
        var keys = ShutdownLocal(serviceProxy);
        await NotifyServerUnsubscribeAsync(keys)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the CoreRemoting service proxy (interceptor) inside a Castle-generated
    /// proxy object. Returns <c>null</c> if the object is not a CoreRemoting proxy.
    /// </summary>
    internal static IServiceProxy FindServiceProxy(object serviceProxy)
    {
        if (!ProxyUtil.IsProxy(serviceProxy))
            return null;

        var proxyType = serviceProxy.GetType();

        var hiddenInterceptorsField =
            proxyType.GetField("__interceptors",
                BindingFlags.Instance | BindingFlags.NonPublic);

        if (hiddenInterceptorsField == null)
            return null;

        var interceptors = hiddenInterceptorsField.GetValue(serviceProxy) as IInterceptor[];

        return interceptors?
            .OfType<IServiceProxy>()
                .FirstOrDefault();
    }

    /// <summary>
    /// Performs local-only proxy shutdown: unregisters client delegates, calls
    /// <see cref="IServiceProxy.Shutdown"/>, and returns the unregistered keys
    /// so the caller can schedule/await the server-side removal.
    /// </summary>
    private Guid[] ShutdownLocal(object serviceProxy)
    {
        var proxy = FindServiceProxy(serviceProxy);
        if (proxy == null)
            return [];

        var keys = _delegateRegistry.UnregisterClientDelegatesOfServiceProxy(proxy);
        proxy.Shutdown();
        return keys;
    }

    #endregion

    #region IDisposable implementation

    /// <summary>
    /// Frees managed resources.
    /// </summary>
    public void Dispose() => DisposeAsync().JustWait();

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (!_isDisposing.TrySet())
            return;

        // Dispose is a manual shutdown: suppress automatic reconnection.
        _manualDisconnect.Set();
        _reconnect.Cancel();

        if (DefaultRemotingClient == this)
            DefaultRemotingClient = null;

        ClientInstanceRegistry.Unregister(_config.UniqueClientInstanceName);

        Task disconnectTask = null;
        Task pendingConnectTask = null;

        using (await _connectLock)
        {
            pendingConnectTask = _pendingConnectTask;

            var connection = _currentConnection;

            if (connection != null)
            {
                // A graceful dispose sends a goodbye message and ends the session
                // on the server instead of leaving it parked for resume.
                _session.ForgetResumeIdentity();

                disconnectTask = BeginDisconnectAsync(connection, quiet: false);
            }
            else
                disconnectTask = _pendingDisconnectTask;
        }

        if (pendingConnectTask != null)
        {
            try
            {
                await pendingConnectTask
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnError(ex);
            }
        }

        await AwaitDisconnectTaskAsync(disconnectTask)
            .ConfigureAwait(false);

        _handshakeCompletedTaskSource.TrySetCanceled();
        _authenticator.CancelPending();

        await Task.WhenAll(_subscriptions.PendingUnsubscribeTasks)
            .ConfigureAwait(false);

        _delegateRegistry.Clear();
        _subscriptions.Clear();
        _subscriptions.Dispose();

        if (_rawMessageTransport != null)
        {
            _rawMessageTransport.ReceiveMessage -= _dispatcher.OnMessage;
            _rawMessageTransport = null;
        }

        using (await _channelLock)
        {
            DetachDisconnectHandler();

            if (_channel != null)
            {
                await _channel.DisposeAsync()
                    .ConfigureAwait(false);

                _channel = null;
            }
        }

        _keyPair?.Dispose();
        _activeCalls.Dispose();
        _connectLock.Dispose();
        _channelLock.Dispose();
    }

    #endregion

    #region Managing client instances

    /// <summary>
    /// Gets a list of active client instances.
    /// </summary>
    public static IEnumerable<IRemotingClient> ActiveClientInstances =>
        ClientInstanceRegistry.ActiveInstances;

    /// <summary>
    /// Gets a active client instance by its unqiue instance name.
    /// </summary>
    /// <param name="uniqueClientInstanceName">Unique client instance name</param>
    /// <returns>Active CoreRemoting client</returns>
    public static IRemotingClient GetActiveClientInstance(string uniqueClientInstanceName) =>
        ClientInstanceRegistry.Get(uniqueClientInstanceName);

    /// <summary>
    /// Gets or sets the default CoreRemoting client.
    /// </summary>
    [SuppressMessage("ReSharper", "ArrangeAccessorOwnerBody")]
    public static IRemotingClient DefaultRemotingClient
    {
        get => ClientInstanceRegistry.Default;
        internal set => ClientInstanceRegistry.Default = value;
    }

    #endregion
}
