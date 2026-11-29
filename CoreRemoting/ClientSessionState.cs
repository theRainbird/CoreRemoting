using System;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Threading;

namespace CoreRemoting;

/// <summary>
/// Owns the client-side session identity: session id, shared secret,
/// resume identity, authentication requirement and the server's public key.
/// </summary>
/// <remarks>
/// All writes to the guarded fields happen under a single internal lock.
/// <see cref="SharedSecret"/> and <see cref="ServerPublicKeyBlob"/> are read
/// without locking, exactly as the client did before this extraction.
/// </remarks>
internal sealed class ClientSessionState
{
    private readonly object _lock = new();
    private readonly ClientConfig _config;
    private Guid _sessionId;
    private byte[] _sharedSecret;
    private int _sharedSecretLength;
    private Guid _rememberedSessionId;
    private AtomicBool _authenticationRequired;
    private AtomicBool _closedByServer;

    /// <summary>
    /// Creates a new instance of the ClientSessionState class.
    /// </summary>
    /// <param name="config">Client configuration settings.</param>
    public ClientSessionState(ClientConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Gets the current session ID (null, if no session has been established).
    /// </summary>
    public Guid? SessionId
    {
        get
        {
            lock (_lock)
                return _sessionId == Guid.Empty ? null : _sessionId;
        }
    }

    /// <summary>
    /// Gets whether a session is currently active.
    /// </summary>
    public bool HasSession
    {
        get
        {
            lock (_lock)
                return _sessionId != Guid.Empty;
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
            lock (_lock)
            {
                if (_sessionId != Guid.Empty)
                    return _sessionId;

                return _rememberedSessionId != Guid.Empty
                    ? _rememberedSessionId
                    : _config.ResumableSessionId;
            }
        }
    }

    /// <summary>
    /// Gets the session ID that was requested to be resumed (the remembered
    /// session or the one configured in ClientConfig), independent of the
    /// currently active session.
    /// </summary>
    public Guid? RequestedResumeId
    {
        get
        {
            lock (_lock)
                return _rememberedSessionId != Guid.Empty
                    ? _rememberedSessionId
                    : _config.ResumableSessionId;
        }
    }

    /// <summary>
    /// Gets the shared secret used for symmetric message encryption.
    /// </summary>
    public byte[] SharedSecret => _sharedSecret;

    /// <summary>
    /// Gets the length of the shared secret in bytes.
    /// </summary>
    public int SharedSecretLength => _sharedSecretLength;

    /// <summary>
    /// Gets the currently used shared key size in bits.
    /// </summary>
    public int SharedKeySize => _sharedSecretLength * 8;

    /// <summary>
    /// Gets or sets the public key blob of the server (used to verify
    /// signed messages received from the server).
    /// </summary>
    public byte[] ServerPublicKeyBlob { get; set; }

    /// <summary>
    /// Gets whether the server requested authentication for this connection.
    /// </summary>
    public bool AuthenticationRequired => _authenticationRequired.Value;

    /// <summary>
    /// Applies the session parameters negotiated in the handshake.
    /// </summary>
    /// <param name="handshakeMessage">The parsed complete handshake message.</param>
    /// <param name="messageEncryption">Whether message encryption is enabled on this client.</param>
    public void ApplyHandshake(CompleteHandshakeMessage handshakeMessage, bool messageEncryption)
    {
        lock (_lock)
        {
            _sessionId = handshakeMessage.SessionId;
            _sharedSecret = messageEncryption
                ? handshakeMessage.SharedSecret ?? _sessionId.ToByteArray()
                : null;
            _sharedSecretLength = _sharedSecret?.Length ?? 0;
            _authenticationRequired.Set(handshakeMessage.AuthenticationRequired);
        }
    }

    /// <summary>
    /// Remembers the currently active session so that future reconnects
    /// automatically request its resume.
    /// </summary>
    public void RememberCurrentSession()
    {
        lock (_lock)
            _rememberedSessionId = _sessionId;
    }

    /// <summary>
    /// Forgets the remembered resume identity, so the next connect starts
    /// a fresh session instead of requesting a resume.
    /// </summary>
    public void ForgetResumeIdentity()
    {
        lock (_lock)
            _rememberedSessionId = Guid.Empty;
    }

    /// <summary>
    /// Replaces the shared secret after a negotiated re-key.
    /// </summary>
    /// <param name="derivedSharedKey">The newly derived shared key.</param>
    public void Rekey(byte[] derivedSharedKey)
    {
        lock (_lock)
            _sharedSecret = derivedSharedKey;
    }

    /// <summary>
    /// Marks that the server closed the session gracefully.
    /// </summary>
    public void MarkClosedByServer() =>
        _closedByServer.Set();

    /// <summary>
    /// Captures the session data for disconnect cleanup and clears the session.
    /// Also consumes the closed-by-server flag.
    /// </summary>
    /// <returns>
    /// A tuple containing whether the server closed the session gracefully,
    /// whether a session was captured, the captured session ID and the
    /// captured session key.
    /// </returns>
    public (bool Graceful, bool HasSession, Guid SessionId, byte[] SessionKey) CaptureAndClear()
    {
        lock (_lock)
        {
            var graceful = _closedByServer.Value;
            _closedByServer.Reset();

            if (_sessionId == Guid.Empty)
                return (graceful, false, Guid.Empty, null);

            var sessionId = _sessionId;
            var sessionKey = _sharedSecret;

            _sessionId = Guid.Empty;
            _sharedSecret = null;

            return (graceful, true, sessionId, sessionKey);
        }
    }
}
