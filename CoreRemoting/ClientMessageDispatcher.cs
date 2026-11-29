using System;
using System.Collections.Generic;
using System.Security;
using System.Threading.Tasks;
using CoreRemoting.Encryption;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;
using CoreRemoting.Toolbox;

namespace CoreRemoting;

/// <summary>
/// Routes inbound wire messages received from the server to the responsible
/// client-side collaborator.
/// </summary>
internal sealed class ClientMessageDispatcher
{
    private readonly ClientConfig _config;
    private readonly bool _messageEncryption;
    private readonly IMessageEncryptionManager _encryptionManager;
    private readonly ISerializerAdapter _serializer;
    private readonly ISessionKeyPair _keyPair;
    private readonly ClientSessionState _session;
    private readonly ActiveCallRegistry _activeCalls;
    private readonly ClientAuthenticator _authenticator;
    private readonly ClientHeartbeat _heartbeat;
    private readonly GoodbyeCoordinator _goodbye;
    private readonly ClientDelegateRegistry _delegateRegistry;
    private readonly ClientSubscriptionManager _subscriptions;
    private readonly Func<bool> _isTransportConnected;
    private readonly Func<bool> _isLogicallyConnected;
    private readonly Func<bool> _hasSession;
    private readonly Func<ClientConnection> _currentConnection;
    private readonly Func<Task> _disconnectCurrentQuietly;
    private readonly Action _afterDisconnect;
    private readonly Action _handshakeSucceeded;
    private readonly Action<Exception> _handshakeFailed;
    private readonly Action _signalMessageProcessed;

    /// <summary>
    /// Creates a new instance of the ClientMessageDispatcher class.
    /// </summary>
    public ClientMessageDispatcher(
        ClientConfig config,
        bool messageEncryption,
        IMessageEncryptionManager encryptionManager,
        ISerializerAdapter serializer,
        ISessionKeyPair keyPair,
        ClientSessionState session,
        ActiveCallRegistry activeCalls,
        ClientAuthenticator authenticator,
        ClientHeartbeat heartbeat,
        GoodbyeCoordinator goodbye,
        ClientDelegateRegistry delegateRegistry,
        ClientSubscriptionManager subscriptions,
        Func<bool> isTransportConnected,
        Func<bool> isLogicallyConnected,
        Func<bool> hasSession,
        Func<ClientConnection> currentConnection,
        Func<Task> disconnectCurrentQuietly,
        Action afterDisconnect,
        Action handshakeSucceeded,
        Action<Exception> handshakeFailed,
        Action signalMessageProcessed)
    {
        _config = config;
        _messageEncryption = messageEncryption;
        _encryptionManager = encryptionManager;
        _serializer = serializer;
        _keyPair = keyPair;
        _session = session;
        _activeCalls = activeCalls;
        _authenticator = authenticator;
        _heartbeat = heartbeat;
        _goodbye = goodbye;
        _delegateRegistry = delegateRegistry;
        _subscriptions = subscriptions;
        _isTransportConnected = isTransportConnected;
        _isLogicallyConnected = isLogicallyConnected;
        _hasSession = hasSession;
        _currentConnection = currentConnection;
        _disconnectCurrentQuietly = disconnectCurrentQuietly;
        _afterDisconnect = afterDisconnect;
        _handshakeSucceeded = handshakeSucceeded;
        _handshakeFailed = handshakeFailed;
        _signalMessageProcessed = signalMessageProcessed;
    }

    /// <summary>
    /// Called when a message is received from server.
    /// </summary>
    /// <param name="rawMessage">Raw message data</param>
    public void OnMessage(byte[] rawMessage)
    {
        var message = TryDeserialize(rawMessage);

        // Set flag synchronously before dispatching to Task.Run,
        // to avoid a race between ProcessSessionClosedMessage and
        // the Disconnected event (which fires synchronously from
        // WatsonTcp after the Shutdown message is received).
        if (string.Equals(message.MessageType, "session_closed", StringComparison.OrdinalIgnoreCase))
            _session.MarkClosedByServer();

        Task.Run(async () =>
        {
            switch (message.MessageType.ToLower())
            {
                case "complete_handshake":
                    ProcessCompleteHandshakeMessage(message);
                    break;
                case "auth_response":
                    _authenticator.ProcessResponse(message);
                    break;
                case "rpc_result":
                    await ProcessRpcResultMessage(message);
                    break;
                case "invoke":
                    ProcessRemoteDelegateInvocationMessage(message);
                    break;
                case "goodbye":
                    _goodbye.ProcessGoodbye(_currentConnection());
                    break;
                case "pong":
                    _heartbeat.NotifyPong();
                    break;
                case "session_closed":
                    await ProcessSessionClosedMessage(message);
                    break;
                default:
                    // TODO: how do we handle invalid wire messages received by the client?
                    // A wire message could have been tampered with and couldn't be deserialized
                    break;
            }
        }).ConfigureAwait(false);
    }

    private WireMessage TryDeserialize(byte[] rawMessage)
    {
        WireMessage getInvalidMessage() => new()
        {
            Data = rawMessage,
            Error = true,
            Iv = [],
            MessageType = "invalid",
            UniqueCallKey = [],
        };

        try
        {
            return _serializer.Deserialize<WireMessage>(rawMessage) ??
                getInvalidMessage();
        }
        catch // TODO: dispatch message deserialization exception?
        {
            return getInvalidMessage();
        }
    }

    /// <summary>
    /// Processes a complete handshake message from server.
    /// </summary>
    /// <param name="message">Deserialized WireMessage that contains a plain or encrypted Session ID</param>
    private void ProcessCompleteHandshakeMessage(WireMessage message)
    {
        var handshakeSecret = message.Data;

        if (_messageEncryption)
        {
            var signedMessageData =
                _serializer.Deserialize<SignedMessageData>(message.Data);

            var encryptedSecret =
                _serializer.Deserialize<EncryptedSecret>(signedMessageData.MessageRawData);

            _session.ServerPublicKeyBlob = encryptedSecret.SendersPublicKeyBlob;

            using var verifier =
                SessionKeyPairFactory.FromPublicKey(_session.ServerPublicKeyBlob);

            if (!verifier.VerifySignature(
                data: signedMessageData.MessageRawData,
                signature: signedMessageData.Signature))
                throw new SecurityException("Verification of message signature failed.");

            handshakeSecret = RsaKeyExchange.DecryptSecret(
                keySize: _config.KeySize,
                // ReSharper disable once PossibleNullReferenceException
                receiversPrivateKeyBlob: _keyPair.PrivateKey,
                encryptedSecret: encryptedSecret);
        }

        // The handshake secret contains the session ID and, unless the server uses
        // legacy session key derivation, an additional symmetric session key
        var handshakeMessage = handshakeSecret.Length > 16 ?
            _serializer.Deserialize<CompleteHandshakeMessage>(handshakeSecret) :
            new CompleteHandshakeMessage
            {
                SessionId = new Guid(handshakeSecret),
            };

        // Capture the session the client requested to resume. This is the previously
        // remembered session (or the one explicitly set in ClientConfig for a
        // cross-process resume). It must be read before the session ID is
        // overwritten below, otherwise a refused resume would be masked by the
        // new session ID.
        var requestedSessionId = _session.RequestedResumeId;

        _session.ApplyHandshake(handshakeMessage, _messageEncryption);

        // server requires message encryption, but the client's connection is unencrypted
        if (handshakeMessage.MessageEncryptionRequired && !_messageEncryption)
        {
            var exception = new SecurityException("RemotingServer requires message encryption.");
            _handshakeFailed(exception);
            throw exception;
        }

        // The client explicitly requested to resume a specific session, but the server
        // created a new session instead. Whether the client may silently fall back to
        // this new session is decided by the SERVER (ServerConfig.AllowSessionResumeFallback),
        // communicated here in the handshake. If the server forbids the fallback,
        // the resume is rejected.
        if (requestedSessionId != null &&
            _session.SessionId != requestedSessionId.Value &&
            !handshakeMessage.AllowSessionResumeFallback)
        {
            // The rejection is terminal for the requested session identity: the
            // parked session is gone and can never be resumed. Forget the remembered
            // session ID so a later explicit Connect() starts a fresh session
            // instead of being rejected again by the same stale ID.
            _session.ForgetResumeIdentity();

            var exception = new SessionResumeRejectedException(
                $"Server refused to resume the requested session {requestedSessionId.Value}.");

            _handshakeFailed(exception);
            throw exception;
        }

        // Remember the session that is now active, so that future reconnects
        // (after an unexpected disconnect) automatically request its resume.
        _session.RememberCurrentSession();

        _handshakeSucceeded();
    }

    /// <summary>
    /// Processes a session_closed message.
    /// </summary>
    private async Task ProcessSessionClosedMessage(WireMessage message)
    {
        // ignore a stale close notification:
        // - transport already down, or
        // - no active session (mid-disconnect or handshake in progress)
        // note: _hasSession is the client's dispose-guarded HasSession property
        if (!_isTransportConnected() || !_isLogicallyConnected() || !_hasSession())
            return;

        // mark that the session was closed by server to gracefully complete in-flight calls
        _session.MarkClosedByServer();

        // The server explicitly closed this session, so it is gone (not parked).
        // Forget the resume identity so a later reconnect starts a fresh session
        // instead of trying to resume a session the server already removed.
        _session.ForgetResumeIdentity();

        // Note: this is intentionally NOT treated as a manual disconnect, so that
        // with AutoReconnect enabled the client re-establishes the connection
        // after the server closed the session.
        await _disconnectCurrentQuietly()
            .ConfigureAwait(false);

        _afterDisconnect();
    }

    /// <summary>
    /// Processes a remote delegate invocation message from server.
    /// </summary>
    /// <param name="message">Deserialized WireMessage that contains a RemoteDelegateInvocationMessage</param>
    private void ProcessRemoteDelegateInvocationMessage(WireMessage message)
    {
        if (_goodbye.IsSet)
            return;

        var delegateInvocationMessage =
            _serializer
                .Deserialize<RemoteDelegateInvocationMessage>(
                    _encryptionManager.GetDecryptedMessageData(
                        message: message,
                        serializer: _serializer,
                        sharedSecret: _session.SharedSecret,
                        sendersPublicKeyBlob: _session.ServerPublicKeyBlob));

        var localDelegate = _delegateRegistry.GetDelegateByHandlerKey(
            delegateInvocationMessage.HandlerKey);

        if (localDelegate == null)
        {
            // handler was unregistered locally, tell the server to drop
            // inactive subscription, so it stops sending invocations for this key
            _ = _subscriptions.ScheduleServerUnsubscribe([delegateInvocationMessage.HandlerKey]);
            return;
        }

        // invoke local delegate with arguments from remote caller
        ServiceEventHub.DelegateInvoker.Invoke(localDelegate, delegateInvocationMessage.DelegateArguments);
    }

    /// <summary>
    /// Processes a RPC result message from server.
    /// </summary>
    /// <param name="message">Deserialized WireMessage that contains a MethodCallResultMessage or a RemoteInvocationException</param>
    /// <exception cref="KeyNotFoundException">Thrown, when the received result is of a unknown call</exception>
    private async Task ProcessRpcResultMessage(WireMessage message)
    {
        // decrease the counter when finished processing
        using var signal = Disposable.Create(() =>
            _signalMessageProcessed());

        if (_goodbye.IsSet)
            return;

        Guid unqiueCallKey =
            message.UniqueCallKey == null
                ? Guid.Empty
                : new Guid(message.UniqueCallKey);

        var clientRpcContext =
            await _activeCalls.TakeAsync(unqiueCallKey)
                .ConfigureAwait(false);

        if (clientRpcContext == null)
            return;

        clientRpcContext.Error = message.Error;

        if (message.Error)
        {
            try
            {
                var remoteException =
                    _serializer.Deserialize<Exception>(
                        _encryptionManager.GetDecryptedMessageData(
                            message: message,
                            serializer: _serializer,
                            sharedSecret: _session.SharedSecret,
                            sendersPublicKeyBlob: _session.ServerPublicKeyBlob));

                clientRpcContext.RemoteException = remoteException;
            }
            catch (Exception deserializationException)
            {
                var remoteException = new RemoteInvocationException(
                    "Remote exception couldn't be deserialized",
                        deserializationException);

                clientRpcContext.RemoteException = remoteException;
            }
        }
        else
        {
            try
            {
                var rawMessage =
                    _encryptionManager.GetDecryptedMessageData(
                        message: message,
                        serializer: _serializer,
                        sharedSecret: _session.SharedSecret,
                        sendersPublicKeyBlob: _session.ServerPublicKeyBlob);

                var resultMessage =
                    _serializer
                        .Deserialize<MethodCallResultMessage>(rawMessage);

                clientRpcContext.ResultMessage = resultMessage;
            }
            catch (Exception e)
            {
                clientRpcContext.Error = true;

                clientRpcContext.RemoteException =
                    new RemoteInvocationException(
                        message: e.Message,
                        innerEx: e.ToSerializable());
            }
        }

        clientRpcContext.TaskSource.TrySetResult(null);
    }
}
