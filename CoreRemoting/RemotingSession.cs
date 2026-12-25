using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreRemoting.Authentication;
using CoreRemoting.Channels;
using CoreRemoting.DependencyInjection;
using CoreRemoting.Encryption;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RemoteDelegates.EventFilters;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;
using CoreRemoting.Threading;
using CoreRemoting.Toolbox;
using Serialize.Linq.Extensions;
using Serialize.Linq.Nodes;

namespace CoreRemoting;

/// <summary>
/// Implements a CoreRemoting session, which controls the CoreRemoting protocol on application layer at server side.
/// This is doing the RPC magic of CoreRemoting at server side.
/// </summary>
public sealed class RemotingSession : IAsyncDisposable
{
    #region Fields

    private IRemotingServer _server;
    private IRawMessageTransport _rawMessageTransport;
    private readonly int _keySize;
    private readonly int _sharedKeySize;
    private readonly ISessionKeyPair _keyPair;
    private readonly Guid _sessionId;
    private byte[] _sharedSecret;
    private readonly byte[] _clientPublicKeyBlob;
    private readonly string _clientAddress;
    private readonly RemoteDelegateInvocationEventAggregator _remoteDelegateInvocationEventAggregator;
    private IDelegateProxyFactory _delegateProxyFactory;
    internal ConcurrentDictionary<Guid, IDelegateProxy> _delegateProxyCache;
    private bool _isAuthenticated;
    private AtomicBool _isDisposing;
    private DateTime _lastActivityTimestamp;
    private readonly AsyncCountdownEvent _currentlyProcessedMessagesCounter;

    // session lifecycle state: 0 = active, 1 = parked (transport lost abruptly, can be resumed)
    private const int _stateActive = 0;
    private const int _stateParked = 1;
    private int _lifecycleState;

    private readonly ConcurrentDictionary<string, object> _sessionVariables = new();
    private readonly SubscriptionTracker _subscriptionTracker = new();

    private static readonly AsyncLocal<RemotingSession> CurrentSession = new();

    /// <summary>
    /// Event: Fired before the session is disposed to do some clean up.
    /// </summary>
    public event Action BeforeDispose;

    #endregion

    #region Construction

    /// <summary>
    /// Creates a new instance of the RemotingSession class.
    /// </summary>
    /// <param name="messageEncryption">Indicates whether message encryption is enabled</param>
    /// <param name="keySize">Key size of the RSA keys for asymmetric encryption</param>
    /// <param name="sharedKeySize">Shared key size for symmetric encryption</param>
    /// <param name="clientPublicKey">Public key of this session's client</param>
    /// <param name="clientAddress">Client's network address</param>
    /// <param name="server">Server instance, that hosts this session</param>
    /// <param name="rawMessageTransport">Component, that does the raw message transport (send and receive)</param>
    internal RemotingSession(bool messageEncryption, int keySize,
        int sharedKeySize, byte[] clientPublicKey, string clientAddress,
        IRemotingServer server, IRawMessageTransport rawMessageTransport)
    {
        _isDisposing.Reset();
        _currentlyProcessedMessagesCounter = new(initialCount: 1);
        _sessionId = Guid.NewGuid();
        _lastActivityTimestamp = DateTime.Now;
        _isAuthenticated = false;
        CreatedOn = DateTime.Now;
        MessageEncryption = messageEncryption;

        _keySize = keySize;
        _keyPair = SessionKeyPairFactory.Generate(messageEncryption, _keySize);
        _sharedKeySize = sharedKeySize;
        _remoteDelegateInvocationEventAggregator = new RemoteDelegateInvocationEventAggregator();
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _delegateProxyFactory = _server.ServiceRegistry.GetService<IDelegateProxyFactory>();
        _delegateProxyCache = new ConcurrentDictionary<Guid, IDelegateProxy>();
        _rawMessageTransport = rawMessageTransport ?? throw new ArgumentNullException(nameof(rawMessageTransport));
        _clientPublicKeyBlob = clientPublicKey;
        _clientAddress = clientAddress;

        _rawMessageTransport.ReceiveMessage += OnReceiveMessage;
        _rawMessageTransport.ErrorOccured += OnErrorOccured;
        _rawMessageTransport.Disconnected += OnRawMessageTransportDisconnected;

        _sharedSecret = MessageEncryption
            ? _server.Config.GenerateSharedKey(_sessionId, _sharedKeySize)
            : null;

        _remoteDelegateInvocationEventAggregator.RemoteDelegateInvocationNeeded +=
            async (_, uniqueCallKey, handlerKey, arguments) =>
            {
                // handle graceful client disconnection
                if (IsDisposing)
                    return;

                var remoteDelegateInvocationMessage =
                    new RemoteDelegateInvocationMessage
                    {
                        UniqueCallKey = uniqueCallKey,
                        HandlerKey = handlerKey,
                        DelegateArguments = arguments
                    };

                var remoteDelegateInvocationWebsocketMessage =
                    _server.MessageEncryptionManager
                        .CreateWireMessage(
                            serializedMessage: _server.Serializer.Serialize(remoteDelegateInvocationMessage),
                            serializer: _server.Serializer,
                            sharedSecret: _sharedSecret,
                            keyPair: _keyPair,
                            messageType: "invoke");

                try
                {
                    // Invoke remote delegate on client
                    await (_rawMessageTransport?.SendMessageAsync(
                        _server.Serializer.Serialize(remoteDelegateInvocationWebsocketMessage)) ?? Task.CompletedTask)
                            .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // handle unexpected client disconnection
                    OnErrorOccured("Failed to dispatch the remote event. " +
                        $"Session: {SessionId}, Unique call key: {uniqueCallKey}, " +
                        $"Handler key: {handlerKey}", ex);
                }
            };
    }

    internal async Task SendCompleteHandshakeMessageAsync()
    {
        var wireMessage = new WireMessage
        {
            MessageType = "complete_handshake",
            Data = BuildCompleteHandshakeMessage(),
        };

        if (MessageEncryption)
        {
            var encryptedHandshakeMessage =
                RsaKeyExchange.EncryptSecret(
                    keySize: _keySize,
                    receiversPublicKeyBlob: _clientPublicKeyBlob,
                    secretToEncrypt: wireMessage.Data,
                    sendersPublicKeyBlob: _keyPair.PublicKey);

            var rawContent = _server.Serializer.Serialize(encryptedHandshakeMessage);

            var signedMessageData =
                new SignedMessageData
                {
                    MessageRawData = rawContent,
                    Signature = _keyPair.CreateSignature(rawContent),
                };

            wireMessage.Data = _server.Serializer.Serialize(signedMessageData);
        }

        await (_rawMessageTransport?.SendMessageAsync(
            _server.Serializer.Serialize(wireMessage)))
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the secret which is exchanged with the client during the handshake.
    /// The secret contains (a) the session ID and, unless legacy session key derivation is enabled,
    /// (b) a cryptographically random session key used as symmetric shared secret for message encryption.
    /// </summary>
    /// <returns>Secret to be exchanged during the handshake</returns>
    private byte[] BuildCompleteHandshakeMessage()
    {
        if (_server.Config.UseLegacySessionKeyDerivation)
            return _sessionId.ToByteArray();

        return _server.Serializer.Serialize(new CompleteHandshakeMessage
        {
            SessionId = _sessionId,
            AuthenticationRequired = _server.Config.AuthenticationRequired,
            MessageEncryptionRequired = _server.Config.MessageEncryption,
            SharedSecret = _sharedSecret,
            AllowSessionResumeFallback = _server.Config.AllowSessionResumeFallback,
        });
    }

    /// <summary>
    /// Event procedure: Called if the ErrorOccured event is fired on the raw message transport component.
    /// </summary>
    /// <param name="errorMessage">Error message</param>
    /// <param name="ex">Optional exception from the transport infrastructure</param>
    private void OnErrorOccured(string errorMessage, Exception ex)
    {
        var exception = new RemotingException(errorMessage, innerEx: ex);

        ((RemotingServer)_server).OnError(exception);
    }

    /// <summary>
    /// Event procedure: Called when the Disconnected event is fired on the raw message transport component.
    /// Parks the session so a client that reconnects with the same identity can resume it.
    /// </summary>
    private void OnRawMessageTransportDisconnected() => ParkSession();

    /// <summary>
    /// Parks this session after an abrupt disconnect of the underlying transport (no goodbye message).
    /// All session state (session ID, key material, delegate proxies) is preserved.
    /// The old transport's events are unsubscribed; in-flight messages finish on their own.
    /// </summary>
    /// <returns>True if the session has been parked (already parked or disposed, otherwise false).</returns>
    internal bool ParkSession()
    {
        if (IsDisposing ||
            Interlocked.CompareExchange(ref _lifecycleState, _stateParked, _stateActive) != _stateActive)
            return false;

        var oldTransport = _rawMessageTransport;

        oldTransport.ReceiveMessage -= OnReceiveMessage;
        oldTransport.ErrorOccured -= OnErrorOccured;
        oldTransport.Disconnected -= OnRawMessageTransportDisconnected;

        return true;
    }

    /// <summary>
    /// Gets the <see cref="RemotingServer"/> owning this session.
    /// </summary>
    internal IRemotingServer Server => _server;

    /// <summary>
    /// Attaches a new transport to this parked session (session resume).
    /// The authenticated state is reset, so the client has to authenticate again.
    /// </summary>
    /// <param name="newTransport">Raw message transport component of the reconnected client</param>
    /// <param name="server">New server, if session is awakened by the new server.</param>
    /// <exception cref="RemotingException">Thrown if the session can't be resumed (not parked or disposed)</exception>
    internal void AttachTransport(IRawMessageTransport newTransport, IRemotingServer server = null)
    {
        if (newTransport == null)
            throw new ArgumentNullException(nameof(newTransport));

        if (IsDisposing ||
            Interlocked.CompareExchange(ref _lifecycleState, _stateActive, _stateParked) != _stateParked)
            throw new RemotingException("The session can't be resumed because it is not in a parked state.");

        // if the session is resumed by a *different* server instance, that server's
        // event hubs don't know this session's handlers -> the subscription state
        // carried over from the old server is meaningless and must be reset.
        // The client will detect the mismatch via the subscription checksum check
        // after reconnecting and replay its subscriptions.
        if (server != null && !ReferenceEquals(server, _server))
            _subscriptionTracker.Reset();

        // rebind to the server that resumes the session
        _server = server ?? _server;

        _rawMessageTransport = newTransport;
        newTransport.ReceiveMessage += OnReceiveMessage;
        newTransport.ErrorOccured += OnErrorOccured;
        newTransport.Disconnected += OnRawMessageTransportDisconnected;

        _isAuthenticated = false;
        Identity = null;
        _lastActivityTimestamp = DateTime.Now;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Gets the timestamp of the last activity of this session.
    /// </summary>
    public DateTime LastActivityTimestamp => _lastActivityTimestamp;

    /// <summary>
    /// Gets this session's unique session ID.
    /// </summary>
    public Guid SessionId => _sessionId;

    /// <summary>
    /// Gets this session's client network address.
    /// </summary>
    public string ClientAddress => _clientAddress;

    /// <summary>
    /// Gets whether message encryption is enabled for this session.
    /// </summary>
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    public bool MessageEncryption { get; }

    /// <summary>
    /// Gets the shared secret used for symmetric message encryption of this session (null, if message encryption is not enabled).
    /// </summary>
    internal byte[] SharedSecret => _sharedSecret;

    /// <summary>
    /// Gets the timestamp when this session was created.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    public DateTime CreatedOn { get; }

    /// <summary>
    /// Gets whether authentication was successful.
    /// </summary>
    public bool IsAuthenticated => _isAuthenticated;

    /// <summary>
    /// Gets whether the session is currently parked (transport lost abruptly, can be resumed).
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal bool IsParked => Volatile.Read(ref _lifecycleState) == _stateParked;

    /// <summary>
    /// Gets whether this session is currently being disposed.
    /// Use <c>_isDisposing.TrySet()</c> to enter the dispose path.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal bool IsDisposing => _isDisposing.Value;

    /// <summary>
    /// Gets whether this session can be resumed by a client presenting the given public key.
    /// The key has to match exactly the public key of the original connection (hijack protection).
    /// </summary>
    /// <param name="clientPublicKeyBlob">Public key blob presented by the reconnecting client</param>
    /// <param name="sessionSignature">Client's session signature to prove its authenticity</param>
    internal bool CanBeResumedWith(byte[] clientPublicKeyBlob, byte[] sessionSignature) =>
        IsParked &&
        !IsDisposing &&
        _clientPublicKeyBlob != null &&
        clientPublicKeyBlob != null &&
        _clientPublicKeyBlob.SequenceEqual(clientPublicKeyBlob) &&
        SessionKeyPairFactory.FromPublicKey(clientPublicKeyBlob)
            .VerifySignature(_sessionId.ToByteArray(), sessionSignature);

    /// <summary>
    /// Gets the remote delegate invocation event aggregator.
    /// </summary>
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    internal RemoteDelegateInvocationEventAggregator RemoteDelegateInvocation =>
        _remoteDelegateInvocationEventAggregator;

    /// <summary>
    /// Gets the subscription tracker of this session.
    /// </summary>
    internal SubscriptionTracker SubscriptionTracker => _subscriptionTracker;

    /// <summary>
    /// Gets component that does the raw message transport (send and receive).
    /// </summary>
    internal IRawMessageTransport Messaging => _rawMessageTransport;

    /// <summary>
    /// Gets the authenticated identity of this session.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    public RemotingIdentity Identity { get; private set; }

    #endregion

    #region Session variables

    /// <summary>
    /// Sets a session variable with the given name.
    /// </summary>
    /// <remarks>Session variables store application level data (elevated permissions, role flags, etc.)
    /// for the duration of this session. Setting a value of null removes the variable.</remarks>
    /// <param name="name">Variable name</param>
    /// <param name="value">Variable value</param>
    public void SetVariable(string name, object value)
    {
        if (name == null)
            throw new ArgumentNullException(nameof(name));

        if (value == null)
        {
            _sessionVariables.TryRemove(name, out var _);
            return;
        }

        _sessionVariables[name] = value;
    }

    /// <summary>
    /// Gets the session variable with the given name.
    /// </summary>
    /// <param name="name">Variable name</param>
    /// <returns>The variable value or <typeparamref name="T"/>.Default, if the variable doesn't exist</returns>
    /// <exception cref="InvalidCastException">Thrown, if an existing variable has a type incompatible to <typeparamref name="T"/></exception>
    public T GetVariable<T>(string name)
    {
        if (name == null)
            throw new ArgumentNullException(nameof(name));

        return _sessionVariables.TryGetValue(name, out var value) && value != null
            ? value is T typed
                ? typed
                : throw new InvalidCastException($"The session variable '{name}' can't be cast to {typeof(T).FullName}.")
            : default;
    }

    /// <summary>
    /// Gets the session variable with the given name.
    /// </summary>
    /// <param name="name">Variable name</param>
    /// <param name="value">The variable value, or <typeparamref name="T"/>.Default, if the variable doesn't exist or has an incompatible type</param>
    /// <returns>Boolean, that indicates whether the variable could be retrieved</returns>
    public bool TryGetVariable<T>(string name, out T value)
    {
        if (name == null)
            throw new ArgumentNullException(nameof(name));

        if (_sessionVariables.TryGetValue(name, out var storedValue) && storedValue is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Gets whether a session variable with the given name exists.
    /// </summary>
    /// <param name="name">Variable name</param>
    public bool HasVariable(string name) =>
        name != null && _sessionVariables.ContainsKey(name);

    /// <summary>
    /// Removes a session variable by its name.
    /// </summary>
    /// <param name="name">Variable name</param>
    /// <returns>Boolean, that indicates whether the variable was found and removed</returns>
    public bool RemoveVariable(string name)
    {
        if (name == null)
            throw new ArgumentNullException(nameof(name));

        return _sessionVariables.TryRemove(name, out var _);
    }

    /// <summary>
    /// Removes all session variables of this session.
    /// </summary>
    public void ClearVariables() =>
        _sessionVariables.Clear();

    /// <summary>
    /// Gets a point in time snapshot of all session variables of this session.
    /// </summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    [SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
    public IReadOnlyDictionary<string, object> Variables =>
        new Dictionary<string, object>(_sessionVariables);

    #endregion

    #region Handling received messages

    /// <summary>
    /// Event procedure: Called when the ReceiveMessage event is fired on the raw message transport component.
    /// </summary>
    /// <param name="rawMessage">Raw message data that has been received</param>
    private void OnReceiveMessage(byte[] rawMessage) => Task.Run(async () =>
    {
        _lastActivityTimestamp = DateTime.Now;

        if (rawMessage == null || rawMessage.Length == 0 || IsDisposing)
            return;

        _currentlyProcessedMessagesCounter.AddCount(1);

        CurrentSession.Value = this;
        var stopped = false;

        try
        {
            var message = _server.Serializer.Deserialize<WireMessage>(rawMessage);

            switch (message.MessageType.ToLower())
            {
                case "auth":
                    await ProcessAuthenticationRequestMessage(message).ConfigureAwait(false);
                    break;
                case "rpc":
                    await ProcessRpcMessage(message).ConfigureAwait(false);
                    break;
                case "ping":
                    await ProcessPingMessage().ConfigureAwait(false);
                    break;
                case "goodbye":
                    stopped = await ProcessGoodbyeMessage(message).ConfigureAwait(false);
                    break;
                default:
                    OnErrorOccured("Invalid message type " + message.MessageType + ".", ex: null);
                    break;
            }
        }
        catch (Exception ex)
        {
            OnErrorOccured("Error processing message.", ex);
        }
        finally
        {
            _currentlyProcessedMessagesCounter.Signal();

            CurrentSession.Value = null;
        }

        if (stopped)
            await RemoveCurrentSession()
                .ConfigureAwait(false);

    }).ConfigureAwait(false);

    /// <summary>
    /// Processes a ping message from the client by answering with a pong message.
    /// The pong lets the client detect half-open connections (e.g. a crashed server
    /// that never closed the socket).
    /// </summary>
    private async Task ProcessPingMessage()
    {
        var pongMessage =
            _server.MessageEncryptionManager.CreateWireMessage(
                messageType: "pong",
                serializer: _server.Serializer,
                serializedMessage: Array.Empty<byte>(),
                keyPair: _keyPair,
                sharedSecret: _sharedSecret);

        await _rawMessageTransport.SendMessageAsync(
            _server.Serializer.Serialize(pongMessage))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Processes a wire message that contains a goodbye message, which is sent from a client to close the session.
    /// </summary>
    /// <param name="request">Wire message from client</param>
    private async Task<bool> ProcessGoodbyeMessage(WireMessage request)
    {
        var goodbyeMessage =
            _server.Serializer
                .Deserialize<GoodbyeMessage>(
                    _server.MessageEncryptionManager.GetDecryptedMessageData(
                        message: request,
                        serializer: _server.Serializer,
                        sharedSecret: _sharedSecret,
                        sendersPublicKeyBlob: _clientPublicKeyBlob));

        if (goodbyeMessage.SessionId != _sessionId)
            return false;

        var resultMessage =
            _server.MessageEncryptionManager.CreateWireMessage(
                messageType: request.MessageType,
                serializedMessage: [],
                serializer: _server.Serializer,
                keyPair: _keyPair,
                sharedSecret: _sharedSecret,
                uniqueCallKey: request.UniqueCallKey);

        await _rawMessageTransport.SendMessageAsync(
            _server.Serializer.Serialize(resultMessage))
                .ConfigureAwait(false);

        ((RemotingServer)_server).OnLogoff();

        return true;
    }

    /// <summary>
    /// Processes a wire message that contains a authentication request message, which is sent from a client to request authentication of a set of credentials.
    /// </summary>
    /// <param name="request">Wire message from client</param>
    private async Task ProcessAuthenticationRequestMessage(WireMessage request)
    {
        if (_isAuthenticated)
            return;

        Identity = null;

        var authRequestMessage =
            _server.Serializer
                .Deserialize<AuthenticationRequestMessage>(
                    _server.MessageEncryptionManager.GetDecryptedMessageData(
                        message: request,
                        serializer: _server.Serializer,
                        sharedSecret: _sharedSecret,
                        sendersPublicKeyBlob: _clientPublicKeyBlob));

        var authResponseMessage = await _server.Authenticate(authRequestMessage);

        if (_isAuthenticated = authResponseMessage.IsAuthenticated)
            Identity = authResponseMessage.AuthenticatedIdentity;

        // In normal mode (message encryption enabled, not legacy) the server re-keys the session to the
        // negotiated shared key, so the key has to be sent to the client inside the (already encrypted)
        // auth response to let it derive the very same new shared secret. A server in legacy key
        // derivation mode (or without message encryption) cannot re-key the session, so the negotiated
        // shared key is nulled here to keep both endpoints consistent.
        var canRekey =
            MessageEncryption &&
            !_server.Config.UseLegacySessionKeyDerivation;

        var negotiatedSharedKey =
            canRekey
                ? authResponseMessage.NegotiatedSharedKey
                : null;

        // the negotiated shared key travels encrypted inside the auth response, so it does not leak
        // over the wire in plaintext. Keep it in the response when the server re-keys the session,
        // so the client can derive the very same new shared secret; null it otherwise.
        authResponseMessage.NegotiatedSharedKey =
            canRekey
                ? negotiatedSharedKey?.GetSerializableCopy()
                : null;

        var serializedAuthResponse = _server.Serializer.Serialize(authResponseMessage);

        var wireMessage =
            _server.MessageEncryptionManager.CreateWireMessage(
                serializedMessage: serializedAuthResponse,
                serializer: _server.Serializer,
                sharedSecret: _sharedSecret,
                keyPair: _keyPair,
                messageType: "auth_response");

        // If the authentication protocol negotiated a new shared key, re-key the session BEFORE the
        // auth response leaves the server. The client switches to the negotiated key the very moment
        // it receives this response and may immediately send its next message with it (e.g. the RPCs
        // of a subscription restore), so this endpoint must already use the new key when that message
        // arrives. Re-keying after the send would leave a window in which the client's first message
        // encrypted with the new key is decrypted with the old one, which fails with a padding error.
        if (_isAuthenticated && negotiatedSharedKey is { ContainsKeyMaterial: true })
        {
            var inputKeyMaterial = negotiatedSharedKey.InputKeyMaterial;
            var config = _server.Config;
            var secretLength = config.SharedKeySize / 8;
            var derivedSharedKey = config.HkdfProvider.DeriveKey(inputKeyMaterial, secretLength, _sessionId, nameof(CoreRemoting));
            _sharedSecret = derivedSharedKey;
        }

        await _rawMessageTransport.SendMessageAsync(
            _server.Serializer.Serialize(wireMessage))
                .ConfigureAwait(false);

        if (_isAuthenticated)
            ((RemotingServer)_server).OnLogon();
    }

    /// <summary>
    /// Calls a method on a server side service.
    /// </summary>
    /// <param name="request">RPC message from client</param>
    /// <returns>Task which provides the serialized response message containing the method result asynchronously</returns>
    /// <exception cref="MissingMethodException">Thrown if specified method in request doesn't exist</exception>
    private async Task ProcessRpcMessage(WireMessage request)
    {
        var serverRpcContext =
            new ServerRpcContext
            {
                UniqueCallKey =
                    request.UniqueCallKey == null
                        ? Guid.Empty
                        : new Guid(request.UniqueCallKey),
                AuthenticationRequired = _server.Config.AuthenticationRequired,
                ServiceInstance = null,
                MethodCallParameterValues = [],
                MethodCallParameterTypes = [],
                Session = this
            };

        var decryptedRawMessage =
            _server.MessageEncryptionManager.GetDecryptedMessageData(
                message: request,
                serializer: _server.Serializer,
                sharedSecret: _sharedSecret,
                sendersPublicKeyBlob: _clientPublicKeyBlob);

        using var scope = _server.ServiceRegistry.CreateScope();
        var serializedResult = Array.Empty<byte>();
        var method = default(MethodInfo);
        var oneWay = false;
        var registration = default(ServiceRegistration);
        var eventHandlerKey = default(Guid);
        var eventFilter = default(IEventFilter);

        try
        {
            var callMessage =
                _server.Serializer
                    .Deserialize<MethodCallMessage>(decryptedRawMessage);

            serverRpcContext.MethodCallMessage = callMessage;

            CallContext.RestoreFromSnapshot(callMessage.CallContextSnapshot);

            callMessage.UnwrapParametersFromDeserializedMethodCallMessage(
                out var parameterValues,
                out var parameterTypes);

            eventHandlerKey = SubscriptionTracker.ExtractHandlerKey(parameterValues);

            parameterValues = MapArguments(parameterValues, parameterTypes, out eventFilter);
            serverRpcContext.MethodCallParameterValues = parameterValues;
            serverRpcContext.MethodCallParameterTypes = parameterTypes;

            ((RemotingServer)_server).OnBeginCall(serverRpcContext);

            if (serverRpcContext.AuthenticationRequired && !_isAuthenticated)
                throw new NetworkException("Session is not authenticated.");

            registration = _server.ServiceRegistry.GetServiceRegistration(callMessage.ServiceName);
            if (registration.IsHiddenSystemService)
                throw new NotSupportedException($"Service {registration.InterfaceType.Name} cannot be called remotely.");

            var service = _server.ServiceRegistry.GetService(callMessage.ServiceName);
            var serviceInterfaceType = registration.InterfaceType;

            serverRpcContext.ServiceInstance = service;
            serverRpcContext.EventHub = registration.EventHub;

            method = GetMethodInfo(callMessage, serviceInterfaceType, parameterTypes);
            if (method == null)
                throw new MissingMethodException(
                    className: callMessage.ServiceName,
                    methodName: callMessage.MethodName);

            oneWay = method.GetCustomAttribute<OneWayAttribute>() != null;
        }
        catch (Exception ex)
        {
            ex = ex.SkipTargetInvocationExceptions();

            serverRpcContext.Exception =
                new RemoteInvocationException(
                    message: $"Error invoking service '{registration?.ImplementationType?.Name ?? "unknown"}': {ex.GetBaseException()?.Message ?? ex.Message}",
                    innerEx: ex.ToSerializable());

            ((RemotingServer)_server).OnRejectCall(serverRpcContext);

            // Debug: Log exception after RejectCall
            var exceptionAfterReject = serverRpcContext.Exception;
            System.Diagnostics.Debug.WriteLine($"RejectCall: Exception type = {exceptionAfterReject?.GetType().Name}, Message = {exceptionAfterReject?.Message}");

            if (oneWay)
                throw;

            serializedResult =
                _server.Serializer.Serialize(serverRpcContext.Exception);
        }

        if (serverRpcContext.Exception == null)
        {
            object result = null;

            try
            {
                ((RemotingServer)_server).OnBeforeCall(serverRpcContext);

                if (method.IsEventAccessor(out var eventName, out var subscription))
                {
                    _subscriptionTracker.Track(method, eventHandlerKey);

                    // event accessor is called
                    HandleEventSubscription(serverRpcContext.EventHub,
                        eventName, subscription, eventHandlerKey, eventFilter, serverRpcContext.MethodCallParameterValues);
                    result = null;
                }
                else
                {
                    // normal method is called
                    result = method.Invoke(serverRpcContext.ServiceInstance,
                        serverRpcContext.MethodCallParameterValues);
                }

                // expose the raw (pre-transform) result to the AfterCall handler
                serverRpcContext.ReturnValue = result;

                // transform once and pre-build the message so the handler sees both forms
                var transformedResult =
                    await TransformReturnValueAsync(method.ReturnType, result);

                if (!oneWay)
                {
                    serverRpcContext.MethodCallResultMessage =
                        _server
                            .MethodCallMessageBuilder
                            .BuildMethodCallResultMessage(
                                serializer: _server.Serializer,
                                uniqueCallKey: serverRpcContext.UniqueCallKey,
                                method: method,
                                args: serverRpcContext.MethodCallParameterValues,
                                returnValue: transformedResult);
                }
            }
            catch (Exception ex)
            {
                ex = ex.SkipTargetInvocationExceptions();

                serverRpcContext.Exception =
                    new RemoteInvocationException(
                        message: $"Error invoking service '{registration?.ImplementationType?.Name ?? "unknown"}': {ex.GetBaseException()?.Message ?? ex.Message}",
                        innerEx: ex.ToSerializable());

                ((RemotingServer)_server).OnAfterCall(serverRpcContext);

                if (oneWay)
                    throw;

                serializedResult =
                    _server.Serializer.Serialize(serverRpcContext.Exception);
            }

            if (serverRpcContext.Exception == null)
            {
                ((RemotingServer)_server).OnAfterCall(serverRpcContext);

                // rebuild the message only if the handler actually changed ReturnValue
                if (!oneWay && !Equals(serverRpcContext.ReturnValue, result))
                {
                    try
                    {
                        var retransformedResult =
                            await TransformReturnValueAsync(method.ReturnType, serverRpcContext.ReturnValue);

                        serverRpcContext.MethodCallResultMessage =
                            _server
                                .MethodCallMessageBuilder
                                .BuildMethodCallResultMessage(
                                    serializer: _server.Serializer,
                                    uniqueCallKey: serverRpcContext.UniqueCallKey,
                                    method: method,
                                    args: serverRpcContext.MethodCallParameterValues,
                                    returnValue: retransformedResult);
                    }
                    catch (Exception ex)
                    {
                        serverRpcContext.Exception =
                            new RemoteInvocationException(
                                message: $"Failed to rebuild result after AfterCall: {ex.GetBaseException()?.Message ?? ex.Message}",
                                innerEx: ex.ToSerializable());

                        serializedResult = _server.Serializer.Serialize(serverRpcContext.Exception);
                    }
                }
            }

            if (oneWay)
                return;

            // don't overwrite the serialized exception
            if (ReferenceEquals(serializedResult, Array.Empty<byte>()))
            {
                try
                {
                    serializedResult =
                        _server.Serializer.Serialize(serverRpcContext.MethodCallResultMessage);
                }
                catch (Exception serializationException)
                {
                    serverRpcContext.Exception = new RemoteInvocationException(
                        message: "Failed to serialize method return value. " + serializationException.Message,
                        innerEx: serializationException.ToSerializable());

                    serializedResult = _server.Serializer.Serialize(serverRpcContext.Exception);
                }
            }
        }

        var methodResultMessage =
            _server.MessageEncryptionManager.CreateWireMessage(
                serializedMessage: serializedResult,
                serializer: _server.Serializer,
                error: serverRpcContext.Exception != null,
                sharedSecret: _sharedSecret,
                keyPair: _keyPair,
                messageType: "rpc_result",
                uniqueCallKey: serverRpcContext.UniqueCallKey.ToByteArray());

        await _rawMessageTransport.SendMessageAsync(
            _server.Serializer.Serialize(methodResultMessage))
                .ConfigureAwait(false);
    }

    private async Task<(bool isAwaited, object result)> TryAwaitReturnValue(Type returnType, object result)
    {
        // Wait for result value if result is a Task or Task<T>
        if (typeof(Task).IsAssignableFrom(returnType))
        {
            var resultTask = (Task)result;
            await resultTask.ConfigureAwait(false);

            if (returnType.IsGenericType)
            {
                // extract Task.Result
                result = returnType.GetProperty("Result")?.GetValue(resultTask);
                return (true, result);
            }

            // ordinary non-generic task
            return (true, null);
        }

        // Wait for ValueTask<T>
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            // convert ValueTask<T> into Task<T>
            var asTaskMethod = returnType.GetMethod("AsTask")!;
            var resultTask = asTaskMethod.Invoke(result, null) as Task;
            await resultTask.ConfigureAwait(false);

            // extract Task.Result
            result = resultTask.GetType().GetProperty("Result")?.GetValue(resultTask);
            return (true, result);
        }

        // Wait for ValueTask
        if (returnType == typeof(ValueTask))
        {
            var resultTask = (ValueTask)result;
            await resultTask.ConfigureAwait(false);
            return (true, null);
        }

        // It's neither Task, nor ValueTask
        return (false, null);
    }

    /// <summary>
    /// Transforms a raw method return value into the form expected by
    /// <see cref="MethodCallMessageBuilder.BuildMethodCallResultMessage"/>:
    /// awaits Task/ValueTask, converts LINQ expressions to ExpressionNode,
    /// and replaces ReturnAsProxy results with ServiceReference.
    /// </summary>
    /// <param name="returnType">Declared return type of the invoked method.</param>
    /// <param name="returnValue">Raw return value (pre-transform).</param>
    /// <returns>Transformed return value, or <c>null</c>.</returns>
    private async Task<object> TransformReturnValueAsync(Type returnType, object returnValue)
    {
        if (returnValue == null)
            return null;

        var (isAwaited, awaited) = await TryAwaitReturnValue(returnType, returnValue);
        if (isAwaited)
            returnValue = awaited;

        if (returnValue is Expression expression)
            return expression.ToExpressionNode();

        if (returnType.GetCustomAttribute<ReturnAsProxyAttribute>() != null)
        {
            var isRegisteredService =
                returnType.IsInterface &&
                _server.ServiceRegistry
                    .GetAllRegisteredTypes().Any(s =>
                        returnType.AssemblyQualifiedName != null &&
                        returnType.AssemblyQualifiedName.Equals(s.AssemblyQualifiedName));

            if (!isRegisteredService)
            {
                throw new InvalidOperationException(
                    $"Type '{returnType.AssemblyQualifiedName}' is not a registered service.");
            }

            return new ServiceReference(
                serviceInterfaceTypeName: returnType.FullName + ", " + returnType.Assembly.GetName().Name,
                serviceName: returnType.FullName);
        }

        return returnValue;
    }

    private void HandleEventSubscription_unused(ServiceEventHub eventHub, string eventName, bool subscription, Guid eventHandlerKey, IEventFilter eventFilter, object[] parameters)
    {
        if (parameters == null || parameters.Length != 1)
            return;

        var eventHandler = parameters[0] as Delegate;
        if (eventHandler == null)
            return;

        if (subscription)
        {
            // resolve auto-attached session filter placeholders against the current session id
            // to make sure that automatic session filter survives server restart
            eventFilter = eventFilter.ResolveAutoSessionFilter(_sessionId);
            eventHub.AddHandler(eventName, eventHandlerKey, _sessionId, eventHandler, eventFilter);
            return;
        }

        // unsubscription
        eventHub.RemoveHandler(eventName, eventHandlerKey);
    }

    private void HandleEventSubscription(ServiceEventHub eventHub, string eventName, bool subscription, Guid eventHandlerKey, IEventFilter eventFilter, object[] parameters)
    {
        if (parameters == null || parameters.Length != 1)
            return;

        var eventHandler = parameters[0] as Delegate;
        if (eventHandler == null)
            return;

        if (subscription)
            eventHub.AddHandler(eventName, eventHandlerKey, _sessionId, eventHandler, eventFilter);
        else
            eventHub.RemoveHandler(eventName, eventHandlerKey);
    }

    private MethodInfo GetMethodInfo(MethodCallMessage callMessage, Type serviceInterfaceType, Type[] parameterTypes)
    {
        MethodInfo method;

        if (callMessage.GenericArgumentTypeNames != null && callMessage.GenericArgumentTypeNames.Length > 0)
        {
            var methods =
                serviceInterfaceType.GetMethods().ToList();

            foreach (var inheritedInterface in serviceInterfaceType.GetInterfaces())
            {
                methods.AddRange(inheritedInterface.GetMethods());
            }

            method =
                methods.SingleOrDefault(m =>
                m.IsGenericMethod &&
                    m.Name.Equals(callMessage.MethodName, StringComparison.Ordinal));

            if (method != null)
            {
                Type[] genericArguments =
                    callMessage.GenericArgumentTypeNames
                        .Select(typeName => Type.GetType(typeName))
                        .ToArray();

                method = method.MakeGenericMethod(genericArguments);
            }
        }
        else
        {
            method =
                serviceInterfaceType.GetMethod(
                    name: callMessage.MethodName,
                    types: parameterTypes);

            if (method == null)
            {
                foreach (var inheritedInterface in serviceInterfaceType.GetInterfaces())
                {
                    method =
                        inheritedInterface.GetMethod(
                            name: callMessage.MethodName,
                            types: parameterTypes);

                    if (method != null)
                        break;
                }
            }
        }

        return method;
    }

    /// <summary>
    /// Maps non serializable arguments into a serializable form.
    /// </summary>
    /// <param name="arguments">Array of parameter values</param>
    /// <param name="argumentTypes">Array of parameter types</param>
    /// <returns>Array of arguments (includes mapped ones)</returns>
    private object[] MapArguments(object[] arguments, Type[] argumentTypes, out IEventFilter eventFilter)
    {
        eventFilter = null;
        var mappedArguments = new object[arguments.Length];

        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];
            var type = argumentTypes[i];

            if (MapDelegateArgument(argument, out var mappedArgument, out var filter))
            {
                mappedArguments[i] = mappedArgument;
                eventFilter = filter;
            }
            else if (MapLinqExpressionArgument(type, argument, out mappedArgument))
                mappedArguments[i] = mappedArgument;
            else
                mappedArguments[i] = argument;
        }

        return mappedArguments;
    }

    /// <summary>
    /// Maps a delegate argument into a delegate proxy.
    /// </summary>
    /// <param name="argument">argument value</param>
    /// <param name="mappedArgument">Out: argument value where delegate value is mapped into delegate proxy</param>
    /// <returns>True if mapping applied, otherwise false</returns>
    /// <exception cref="ArgumentNullException">Thrown if no session is provided</exception>
    private bool MapDelegateArgument(object argument, out object mappedArgument, out IEventFilter filter)
    {
        if (!(argument is RemoteDelegateInfo remoteDelegateInfo))
        {
            mappedArgument = argument;
            filter = null;
            return false;
        }

        filter = remoteDelegateInfo.Filter;

        if (_delegateProxyCache.TryGetValue(remoteDelegateInfo.HandlerKey, out var value))
        {
            mappedArgument = value.ProxiedDelegate;
            return true;
        }

        var delegateType = Type.GetType(remoteDelegateInfo.DelegateTypeName);

        // forge a delegate proxy and initiate remote delegate invocation, when it is invoked
        var delegateProxy =
            _delegateProxyFactory.Create(delegateType, delegateArgs =>
                RemoteDelegateInvocation
                    .InvokeRemoteDelegate(
                        delegateType: delegateType,
                        handlerKey: remoteDelegateInfo.HandlerKey,
                        remoteDelegateArguments: delegateArgs));

        _delegateProxyCache.TryAdd(remoteDelegateInfo.HandlerKey, delegateProxy);

        mappedArgument = delegateProxy.ProxiedDelegate;
        return true;
    }

    /// <summary>
    /// Maps a Linq expression argument into a serializable ExpressionNode object.
    /// </summary>
    /// <param name="argumentType">Type of argument to be mapped</param>
    /// <param name="argument">Argument to be wrapped</param>
    /// <param name="mappedArgument">Out: Mapped argument</param>
    /// <returns>True if mapping applied, otherwise false</returns>
    private bool MapLinqExpressionArgument(Type argumentType, object argument, out object mappedArgument)
    {
        var isLinqExpression =
            argumentType.IsGenericType &&
            argumentType.BaseType == typeof(LambdaExpression);

        if (!isLinqExpression)
        {
            mappedArgument = argument;
            return false;
        }

        var expression = ((ExpressionNode)argument).ToExpression();
        mappedArgument = expression;

        return true;
    }

    /// <summary>
    /// Removes and disposes delegate proxies for the given handler keys.
    /// Invoking a stored reference to a disposed proxy becomes a no-op.
    /// </summary>
    /// <param name="handlerKeys">Handler keys to remove.</param>
    /// <returns>Number of delegate proxies removed.</returns>
    internal int RemoveDelegateProxies(Guid[] handlerKeys)
    {
        if (handlerKeys is null or { Length: 0 })
            return 0;

        var cache = _delegateProxyCache;
        if (cache == null)
            return 0;

        var removed = 0;

        foreach (var key in handlerKeys)
        {
            if (cache.TryRemove(key, out var proxy))
            {
                proxy.Dispose();
                removed++;
            }
        }

        return removed;
    }

    #endregion

    #region Close session

    /// <summary>
    /// Closes the session gracefully and disconnect the client.
    /// </summary>
    public void Close()
    {
        if (IsDisposing)
            return;

        // fire-and-forget: Close may be called from within an rpc handler,
        // blocking here would deadlock on the in-flight message counter
        _ = RemoveCurrentSession();
    }

    private async Task RemoveCurrentSession()
    {
        try
        {
            await _server.SessionRepository.RemoveSession(_sessionId);
        }
        catch (Exception ex)
        {
            OnErrorOccured("Error removing the current session.", ex);
        }
    }

    #endregion

    #region IAsyncDisposable and IDisposable implementations

    /// <summary>
    /// Frees managed resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_isDisposing.TrySet())
            return;

        _rawMessageTransport.ReceiveMessage -= OnReceiveMessage;
        _rawMessageTransport.ErrorOccured -= OnErrorOccured;

        _currentlyProcessedMessagesCounter.Signal();
        await _currentlyProcessedMessagesCounter.WaitAsync()
            .ExpireMs(_server.Config.WaitTimeForCurrentlyProcessedMessagesOnDispose)
                .ConfigureAwait(false);

        // clean up remote subscriptions for the current session
        await _server.ServiceRegistry.GetService<IServerSubscriptionService>()
            .RemoveAllForSession(_sessionId)
                .ConfigureAwait(false);

        var wireMessage =
            _server.MessageEncryptionManager.CreateWireMessage(
                serializedMessage: [],
                serializer: _server.Serializer,
                sharedSecret: _sharedSecret,
                keyPair: _keyPair,
                messageType: "session_closed");

        try
        {
            await _rawMessageTransport.SendMessageAsync(
                _server.Serializer.Serialize(wireMessage))
                    .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignored
            // TODO: dispatch the exception
        }

        try
        {
            BeforeDispose?.Invoke();
        }
        catch (Exception)
        {
            // ignored
            // TODO: dispatch the exception
        }

        _keyPair?.Dispose();
        _delegateProxyFactory = null;

        if (_delegateProxyCache != null)
            foreach (var pair in _delegateProxyCache)
                pair.Value.Dispose();

        _delegateProxyCache.Clear();
        _delegateProxyCache = null;
        _rawMessageTransport = null;
    }

    #endregion

    #region Retrieving current session

    /// <summary>
    /// Gets the current CoreRemoting server session.
    /// </summary>
    public static RemotingSession Current => CurrentSession.Value;

    #endregion
}
