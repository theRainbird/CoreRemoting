using System.Threading;
using System.Threading.Tasks;
using CoreRemoting.Threading;
using CoreRemoting.Toolbox;

namespace CoreRemoting;

/// <summary>
/// Coordinates the goodbye protocol on disconnect: tracks which connection
/// generation expects a goodbye confirmation from the server and signals
/// completion when the confirmation arrives.
/// </summary>
internal sealed class GoodbyeCoordinator
{
    private readonly AsyncManualResetEvent _completedEvent = new();
    private long _expectedGeneration;

    /// <summary>
    /// Declares that the given connection generation now expects a goodbye
    /// confirmation from the server.
    /// </summary>
    /// <param name="generation">Generation of the connection that will send the goodbye.</param>
    public void Expect(long generation)
    {
        Interlocked.Exchange(ref _expectedGeneration, generation);
        _completedEvent.Reset();
    }

    /// <summary>
    /// Clears any pending goodbye expectation.
    /// </summary>
    public void ClearExpectation() =>
        Interlocked.Exchange(ref _expectedGeneration, 0);

    /// <summary>
    /// Clears the goodbye expectation for the given generation, if it still matches.
    /// </summary>
    /// <param name="generation">The generation whose expectation should be cleared.</param>
    public void ClearExpectation(long generation) =>
        Interlocked.CompareExchange(ref _expectedGeneration, 0L, generation);

    /// <summary>
    /// Processes a goodbye message received from the server. Completes the
    /// goodbye wait only for the connection generation that expects it.
    /// </summary>
    /// <param name="currentConnection">The current connection context (may be <c>null</c>).</param>
    public void ProcessGoodbye(ClientConnection currentConnection)
    {
        var expected = Interlocked.Read(ref _expectedGeneration);

        if (expected == 0)
            return;

        if (currentConnection != null && currentConnection.Generation != expected)
            return;

        if (Interlocked.CompareExchange(ref _expectedGeneration, 0L, expected) == expected)
            _completedEvent.Set();
    }

    /// <summary>
    /// Gets whether the goodbye wait has completed.
    /// </summary>
    public bool IsSet => _completedEvent.IsSet;

    /// <summary>
    /// Resets the completed state.
    /// </summary>
    public void Reset() =>
        _completedEvent.Reset();

    /// <summary>
    /// Waits for the goodbye confirmation, with a timeout.
    /// </summary>
    /// <param name="milliseconds">Maximum wait time in milliseconds.</param>
    /// <returns>A task that completes when the goodbye arrives or the timeout expires.</returns>
    public Task WaitAsync(int milliseconds) =>
        _completedEvent.WaitAsync()
            .ExpireMs(milliseconds);
}
