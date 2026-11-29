using System;
using System.Threading;
using System.Timers;
using CoreRemoting.Channels;
using CoreRemoting.Encryption;
using CoreRemoting.RpcMessaging;
using CoreRemoting.Serialization;
using CoreRemoting.Threading;
using Timer = System.Timers.Timer;

namespace CoreRemoting;

/// <summary>
/// Sends periodic ping messages to keep the session alive on the server and
/// detects dead (half-open) connections by counting missed pong responses.
/// </summary>
internal sealed class ClientHeartbeat
{
    private readonly ClientConfig _config;
    private readonly IMessageEncryptionManager _encryptionManager;
    private readonly ISerializerAdapter _serializer;
    private readonly ISessionKeyPair _keyPair;
    private readonly ClientSessionState _session;
    private readonly Func<bool> _hasSession;
    private readonly Func<IRawMessageTransport> _transportAccessor;
    private readonly Action _onConnectionLost;
    private readonly Action _onSessionMissing;
    private Timer _timer;
    private AtomicBool _pingPending;
    private int _missedPongs;

    /// <summary>
    /// Creates a new instance of the ClientHeartbeat class.
    /// </summary>
    /// <param name="config">Client configuration settings.</param>
    /// <param name="encryptionManager">Encryption manager used to build ping wire messages.</param>
    /// <param name="serializer">Serializer used to serialize ping wire messages.</param>
    /// <param name="keyPair">The client's session key pair.</param>
    /// <param name="session">The client session state (provides the shared secret).</param>
    /// <param name="hasSession">
    /// Dispose-guarded session presence check (the client's <c>HasSession</c> property),
    /// matching the original client-side guard semantics.
    /// </param>
    /// <param name="transportAccessor">Accessor for the raw message transport (may return <c>null</c> after dispose).</param>
    /// <param name="onConnectionLost">Callback invoked when the connection is detected as dead.</param>
    /// <param name="onSessionMissing">Callback invoked when the timer fires without an active session.</param>
    public ClientHeartbeat(
        ClientConfig config,
        IMessageEncryptionManager encryptionManager,
        ISerializerAdapter serializer,
        ISessionKeyPair keyPair,
        ClientSessionState session,
        Func<bool> hasSession,
        Func<IRawMessageTransport> transportAccessor,
        Action onConnectionLost,
        Action onSessionMissing)
    {
        _config = config;
        _encryptionManager = encryptionManager;
        _serializer = serializer;
        _keyPair = keyPair;
        _session = session;
        _hasSession = hasSession;
        _transportAccessor = transportAccessor;
        _onConnectionLost = onConnectionLost;
        _onSessionMissing = onSessionMissing;
    }

    /// <summary>
    /// Starts the keep-alive timer. Does nothing if the configured interval is zero.
    /// </summary>
    public void Start()
    {
        if (_config.KeepSessionAliveInterval <= 0)
            return;

        Stop();

        _timer =
            new Timer(Convert.ToDouble(_config.KeepSessionAliveInterval * 1000));

        _timer.Elapsed += TimerOnElapsed;
        _timer.Start();
    }

    /// <summary>
    /// Stops and disposes the keep-alive timer, if it is running.
    /// </summary>
    public void Stop()
    {
        if (_timer == null)
            return;

        _timer.Stop();
        _timer.Dispose();
        _timer = null;
    }

    /// <summary>
    /// Notifies the heartbeat that a pong was received: the connection is alive.
    /// </summary>
    public void NotifyPong()
    {
        _pingPending.Reset();
        Interlocked.Exchange(ref _missedPongs, 0);
    }

    /// <summary>
    /// Resets the ping/pong bookkeeping for a new connection.
    /// </summary>
    public void ResetForNewConnection()
    {
        _pingPending.Reset();
        Interlocked.Exchange(ref _missedPongs, 0);
    }

    /// <summary>
    /// Event procedure: Called when the keep session alive timer elapses.
    /// Sends a ping message to the server and detects a dead connection
    /// when a previously sent ping was never answered with a pong.
    /// </summary>
    /// <param name="sender">Event sender</param>
    /// <param name="e">Event arguments</param>
    private async void TimerOnElapsed(object sender, ElapsedEventArgs e)
    {
        if (_timer == null)
            return;

        if (!_timer.Enabled)
            return;

        var transport = _transportAccessor();

        if (transport == null)
            return;

        if (!_hasSession())
        {
            _onSessionMissing();
            return;
        }

        // The ping sent on the previous tick was never answered: the connection
        // is half-open (e.g. the server crashed without closing the socket).
        // After two consecutive missed pongs, treat the connection as lost.
        if (_pingPending.Value)
        {
            if (Interlocked.Increment(ref _missedPongs) >= 2)
            {
                _onConnectionLost();
                return;
            }
        }

        try
        {
            var pingMessage =
                _encryptionManager.CreateWireMessage(
                    messageType: "ping",
                    serializer: _serializer,
                    serializedMessage: Array.Empty<byte>(),
                    keyPair: _keyPair,
                    sharedSecret: _session.SharedSecret);

            _pingPending.Set();

            await transport.SendMessageAsync(_serializer.Serialize(pingMessage))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignored — missed-pong detection handles a dead connection
        }
    }
}
