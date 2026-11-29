using System;
using System.Security;
using System.Threading.Tasks;
using CoreRemoting.Authentication;
using CoreRemoting.Channels;
using CoreRemoting.Encryption;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;
using CoreRemoting.Threading;
using CoreRemoting.Toolbox;

namespace CoreRemoting;

/// <summary>
/// Performs the client side of the authentication protocol and owns the
/// authentication task sources, the authenticated flag and the identity.
/// </summary>
internal sealed class ClientAuthenticator : IAuthenticationProvider
{
    private readonly ClientConfig _config;
    private readonly ClientSessionState _session;
    private readonly ISessionKeyPair _keyPair;
    private readonly bool _messageEncryption;
    private readonly IMessageEncryptionManager _encryptionManager;
    private readonly ISerializerAdapter _serializer;
    private readonly Func<IRawMessageTransport> _transportAccessor;
    private TaskCompletionSource<AuthenticationResponseMessage> _responseTaskSource = new();
    private TaskCompletionSource<bool> _completedTaskSource = new();
    private AtomicBool _isAuthenticated;
    private RemotingIdentity _identity;

    /// <summary>
    /// Creates a new instance of the ClientAuthenticator class.
    /// </summary>
    /// <param name="config">Client configuration settings.</param>
    /// <param name="session">The client session state (shared secret, session id, auth requirement).</param>
    /// <param name="keyPair">The client's session key pair.</param>
    /// <param name="messageEncryption">Whether message encryption is enabled on this client.</param>
    /// <param name="encryptionManager">Encryption manager used to build auth wire messages.</param>
    /// <param name="serializer">Serializer used for auth messages.</param>
    /// <param name="transportAccessor">Accessor for the raw message transport.</param>
    public ClientAuthenticator(
        ClientConfig config,
        ClientSessionState session,
        ISessionKeyPair keyPair,
        bool messageEncryption,
        IMessageEncryptionManager encryptionManager,
        ISerializerAdapter serializer,
        Func<IRawMessageTransport> transportAccessor)
    {
        _config = config;
        _session = session;
        _keyPair = keyPair;
        _messageEncryption = messageEncryption;
        _encryptionManager = encryptionManager;
        _serializer = serializer;
        _transportAccessor = transportAccessor;
    }

    /// <summary>
    /// Gets whether authentication of this client instance succeeded.
    /// </summary>
    public bool IsAuthenticated => _isAuthenticated.Value;

    /// <summary>
    /// Gets the authenticated identity. May be null if authentication failed
    /// or if authentication is not configured.
    /// </summary>
    public RemotingIdentity Identity => _identity;

    /// <inheritdoc />
    async Task<AuthenticationResponseMessage> IAuthenticationProvider.Authenticate(AuthenticationRequestMessage authRequestMessage)
    {
        var transport = _transportAccessor();

        var wireMessage =
            _encryptionManager.CreateWireMessage(
                messageType: "auth",
                serializer: _serializer,
                serializedMessage: _serializer.Serialize(authRequestMessage),
                keyPair: _keyPair,
                sharedSecret: _session.SharedSecret);

        var rawData = _serializer.Serialize(wireMessage);

        transport.LastException = null;

        _responseTaskSource = new();

        await transport.SendMessageAsync(rawData)
            .ConfigureAwait(false);

        if (transport.LastException != null)
            throw transport.LastException;

        return await _responseTaskSource.Task;
    }

    /// <summary>
    /// Authenticates this CoreRemoting client instance with the specified credentials.
    /// </summary>
    /// <exception cref="SecurityException">Thrown, if authentication failed or timed out</exception>
    public async Task AuthenticateAsync()
    {
        if (_config.Credentials is null or { Length: 0 } &&
            _config.Authenticator is null or DefaultAuthenticator)
        {
            if (_session.AuthenticationRequired)
                throw new SecurityException("Authentication is required. Please check credentials.");

            return;
        }

        if (_completedTaskSource.Task.IsCompleted)
            return;

        var authenticator = _config.Authenticator ?? new DefaultAuthenticator();

        var authResponse = authenticator.Authenticate(_config.Credentials, this);

        await Task.WhenAll(authResponse, _completedTaskSource.Task).Timeout(
            _config.AuthenticationTimeout, () =>
                throw new SecurityException("Authentication timeout."))
                    .ConfigureAwait(false);

        if (!IsAuthenticated)
            throw new SecurityException("Authentication failed. Please check credentials.");

        // if the authentication protocol negotiated a new shared key, re-key the session.
        // Both endpoints switch to the negotiated key right after this final response,
        // so the next message is already encrypted with it on both sides.
        var authResponseMessage = await authResponse.ConfigureAwait(false);
        if (_messageEncryption && authResponseMessage is { NegotiatedSharedKey.ContainsKeyMaterial: true })
        {
            var inputKeyMaterial = authResponseMessage.NegotiatedSharedKey.InputKeyMaterial;
            var derivedSharedKey = _config.HkdfProvider.DeriveKey(
                inputKeyMaterial,
                _session.SharedSecretLength,
                _session.SessionId ?? Guid.Empty,
                nameof(CoreRemoting));
            _session.Rekey(derivedSharedKey);
        }
    }

    /// <summary>
    /// Processes an authentication response message from the server.
    /// </summary>
    /// <param name="message">Deserialized WireMessage that contains an AuthenticationResponseMessage.</param>
    public void ProcessResponse(WireMessage message)
    {
        var decryptedData =
            _encryptionManager.GetDecryptedMessageData(
                message: message,
                serializer: _serializer,
                sharedSecret: _session.SharedSecret,
                sendersPublicKeyBlob: _session.ServerPublicKeyBlob);

        var authResponseMessage =
            _serializer
                .Deserialize<AuthenticationResponseMessage>(decryptedData);

        _responseTaskSource.TrySetResult(authResponseMessage);

        if (authResponseMessage.IsCompleted)
        {
            _isAuthenticated.Set(authResponseMessage.IsAuthenticated);
            _identity = authResponseMessage.IsAuthenticated ? authResponseMessage.AuthenticatedIdentity : null;
            _completedTaskSource.TrySetResult(true);
        }
    }

    /// <summary>
    /// Prepares a fresh authentication cycle for a new connection. This is also
    /// required for session resume, where the previous cycle's task sources are
    /// already completed and authentication must run again.
    /// </summary>
    public void ResetForConnect()
    {
        _completedTaskSource = new();
        _isAuthenticated.Reset();
        _identity = null;
    }

    /// <summary>
    /// Resets the authentication state after a disconnect (keeps the
    /// authenticated flag untouched, unlike <see cref="ResetForConnect"/>).
    /// </summary>
    public void ResetAfterDisconnect()
    {
        _completedTaskSource = new();
        _identity = null;
    }

    /// <summary>
    /// Cancels all pending authentication waits (used on dispose).
    /// </summary>
    public void CancelPending()
    {
        _responseTaskSource.TrySetCanceled();
        _completedTaskSource.TrySetCanceled();
    }
}
