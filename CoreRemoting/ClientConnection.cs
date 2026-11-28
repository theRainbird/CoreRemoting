using System.Threading;
using System.Threading.Tasks;
using CoreRemoting.Channels;

namespace CoreRemoting;

/// <summary>
/// Represents a single established client connection context.
/// </summary>
/// <remarks>
/// Each connection context carries the connection generation and the channel instance
/// used for that connection. Disconnect handling is bound to this object so that a
/// late disconnect event from an older connection cannot be mistaken for the current
/// connection.
/// </remarks>
internal sealed class ClientConnection
{
    private int _disconnectClaimed;
    private TaskCompletionSource<bool> _disconnectCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientConnection"/> class.
    /// </summary>
    /// <param name="generation">The unique generation of this connection.</param>
    /// <param name="channel">The client channel used by this connection.</param>
    public ClientConnection(long generation, IClientChannel channel)
    {
        Generation = generation;
        Channel = channel;
    }

    /// <summary>
    /// Gets the unique generation of this connection.
    /// </summary>
    /// <value>
    /// The unique generation assigned when the connection was created.
    /// </value>
    public long Generation { get; }

    /// <summary>
    /// Gets the client channel associated with this connection.
    /// </summary>
    /// <value>
    /// The channel instance used by this connection.
    /// </value>
    public IClientChannel Channel { get; }

    /// <summary>
    /// Attempts to atomically claim the disconnect operation for this connection.
    /// </summary>
    /// <returns>
    /// <c>true</c> if this call claimed the disconnect operation; otherwise, <c>false</c>.
    /// </returns>
    public bool TryClaimDisconnect() =>
        Interlocked.CompareExchange(ref _disconnectClaimed, 1, 0) == 0;

    /// <summary>
    /// Gets a value indicating whether a disconnect completion task has been assigned.
    /// </summary>
    /// <value>
    /// <c>true</c> if a disconnect completion task is assigned; otherwise, <c>false</c>.
    /// </value>
    public bool HasDisconnectTask => _disconnectCompleted != null;

    /// <summary>
    /// Gets the task that completes when this connection's disconnect operation finishes.
    /// </summary>
    /// <value>
    /// The assigned disconnect task, or <see cref="Task.CompletedTask"/> if no disconnect
    /// task has been assigned yet.
    /// </value>
    public Task DisconnectTask =>
        _disconnectCompleted?.Task ?? Task.CompletedTask;

    /// <summary>
    /// Assigns the disconnect completion source for this connection.
    /// </summary>
    /// <param name="completion">
    /// The completion source whose task represents the disconnect operation.
    /// </param>
    public void SetDisconnectTask(TaskCompletionSource<bool> completion) =>
        _disconnectCompleted = completion;
}
