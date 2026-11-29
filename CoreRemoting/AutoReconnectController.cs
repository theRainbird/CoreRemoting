using System;
using System.Threading;
using System.Threading.Tasks;

namespace CoreRemoting;

/// <summary>
/// Runs the background auto-reconnect loop with exponential backoff after an
/// unexpected loss of connection.
/// </summary>
internal sealed class AutoReconnectController
{
    private readonly ClientConfig _config;
    private readonly Func<bool> _mayReconnect;
    private readonly Func<bool> _isConnectedWithSession;
    private readonly Func<Task> _connect;
    private readonly Action<Exception> _onError;
    private int _loopActive;
    private CancellationTokenSource _cancellationTokenSource = new();

    /// <summary>
    /// Creates a new instance of the AutoReconnectController class.
    /// </summary>
    /// <param name="config">Client configuration settings.</param>
    /// <param name="mayReconnect">
    /// Predicate that returns <c>false</c> when reconnects are suppressed
    /// (the client is disposing or a manual disconnect is in effect).
    /// </param>
    /// <param name="isConnectedWithSession">
    /// Predicate that returns <c>true</c> when the client is connected and has a session.
    /// </param>
    /// <param name="connect">Connect callback.</param>
    /// <param name="onError">Error reporting callback.</param>
    public AutoReconnectController(
        ClientConfig config,
        Func<bool> mayReconnect,
        Func<bool> isConnectedWithSession,
        Func<Task> connect,
        Action<Exception> onError)
    {
        _config = config;
        _mayReconnect = mayReconnect;
        _isConnectedWithSession = isConnectedWithSession;
        _connect = connect;
        _onError = onError;
    }

    /// <summary>
    /// Starts the background reconnect loop, unless auto-reconnect is disabled,
    /// reconnects are suppressed, or a loop is already running.
    /// </summary>
    public void EnsureRunning()
    {
        if (!_config.AutoReconnect ||
            !_mayReconnect())
            return;

        if (Interlocked.CompareExchange(ref _loopActive, 1, 0) != 0)
            return;

        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var cancellationToken = _cancellationTokenSource.Token;

        try
        {
            var delaySeconds = Math.Max(1, _config.ReconnectMinDelay);
            var maxDelaySeconds = Math.Max(delaySeconds, _config.ReconnectMaxDelay);

            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken)
                    .ConfigureAwait(false);

                if (!_mayReconnect())
                    return;

                if (_isConnectedWithSession())
                    return;

                try
                {
                    await _connect()
                        .ConfigureAwait(false);

                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SessionResumeRejectedException ex)
                {
                    // A strict server refused the resume. Retrying can never succeed,
                    // because the parked session is gone forever. Report the error
                    // and stop the loop instead of hammering the server indefinitely.
                    // An explicit Connect() by the application can still establish
                    // a fresh session.
                    _onError(ex);
                    return;
                }
                catch (Exception ex)
                {
                    _onError(ex);
                    delaySeconds = Math.Min(maxDelaySeconds, delaySeconds * 2);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // loop cancelled — normal shutdown path
        }
        finally
        {
            Interlocked.Exchange(ref _loopActive, 0);
        }
    }

    /// <summary>
    /// Cancels a running reconnect loop (if any) and prepares a fresh
    /// cancellation token source for future reconnects.
    /// </summary>
    public void Cancel()
    {
        Interlocked.Exchange(ref _cancellationTokenSource, new CancellationTokenSource())
            ?.Cancel();
    }
}
