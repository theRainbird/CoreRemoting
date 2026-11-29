using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreRemoting.Threading;

namespace CoreRemoting;

/// <summary>
/// Thread-safe registry of in-flight client RPC calls.
/// </summary>
/// <remarks>
/// The registry is live only while a connection is active: <see cref="ResetAsync"/>
/// creates a fresh dictionary on connect, and <see cref="TakeAllAsync"/> detaches
/// and invalidates it on disconnect. Liveness checks and mutations always happen
/// atomically under a single internal lock, so a disconnect can never race with a
/// call registration.
/// </remarks>
internal sealed class ActiveCallRegistry : IDisposable
{
    private readonly AsyncLock _lock = new();
    private Dictionary<Guid, ClientRpcContext> _calls;

    /// <summary>
    /// Replaces the call dictionary with a fresh, empty instance.
    /// Called when a new connection is established.
    /// </summary>
    public async Task ResetAsync()
    {
        using (await _lock)
            _calls = new Dictionary<Guid, ClientRpcContext>();
    }

    /// <summary>
    /// Registers a new RPC call context.
    /// </summary>
    /// <returns>
    /// The registered context, or <c>null</c> when the registry is not live
    /// (no connection established or disconnect in progress).
    /// </returns>
    public async Task<ClientRpcContext> RegisterAsync()
    {
        using (await _lock)
        {
            if (_calls == null)
                return null;

            var context = new ClientRpcContext();
            _calls.Add(context.UniqueCallKey, context);
            return context;
        }
    }

    /// <summary>
    /// Removes and returns the call context that matches the given call key.
    /// </summary>
    /// <returns>
    /// The removed context, or <c>null</c> when the registry is not live.
    /// </returns>
    /// <exception cref="KeyNotFoundException">
    /// Thrown when the registry is live but no call with the given key is registered.
    /// </exception>
    public async Task<ClientRpcContext> TakeAsync(Guid callKey)
    {
        using (await _lock)
        {
            if (_calls == null)
                return null;

            if (!_calls.TryGetValue(callKey, out var context))
                throw new KeyNotFoundException("Received a result for a unknown call.");

            _calls.Remove(callKey);
            return context;
        }
    }

    /// <summary>
    /// Removes a call context if present. Used when a send failed and the
    /// call never reached the server.
    /// </summary>
    /// <param name="callKey">Unique call key of the context to remove.</param>
    public async Task RemoveAsync(Guid callKey)
    {
        using (await _lock)
            _calls?.Remove(callKey);
    }

    /// <summary>
    /// Detaches all call contexts from the registry and invalidates it.
    /// The caller becomes the owner of the returned contexts.
    /// </summary>
    /// <returns>
    /// The detached dictionary of in-flight calls, or <c>null</c> when the
    /// registry was already invalidated.
    /// </returns>
    public async Task<Dictionary<Guid, ClientRpcContext>> TakeAllAsync()
    {
        using (await _lock)
        {
            var calls = _calls;
            _calls = null;
            return calls;
        }
    }

    /// <summary>
    /// Invalidates the registry without returning the detached contexts.
    /// </summary>
    public async Task InvalidateAsync()
    {
        using (await _lock)
            _calls = null;
    }

    /// <summary>
    /// Frees managed resources.
    /// </summary>
    public void Dispose() =>
        _lock.Dispose();
}
