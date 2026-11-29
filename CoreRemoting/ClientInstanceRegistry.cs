using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace CoreRemoting;

/// <summary>
/// Static registry of active CoreRemoting client instances and the default client.
/// </summary>
internal static class ClientInstanceRegistry
{
    private static readonly ConcurrentDictionary<string, IRemotingClient> Instances = new();
    private static WeakReference<IRemotingClient> _defaultRemotingClientRef;

    /// <summary>
    /// Registers a client instance under its unique name. A previously registered
    /// client with the same name is disposed.
    /// </summary>
    /// <param name="uniqueClientInstanceName">Unique client instance name.</param>
    /// <param name="client">The client instance to register.</param>
    public static void Register(string uniqueClientInstanceName, IRemotingClient client)
    {
        Instances.AddOrUpdate(
            key: uniqueClientInstanceName,
            addValueFactory: _ => client,
            updateValueFactory: (_, oldClient) =>
            {
                oldClient?.Dispose();
                return client;
            });
    }

    /// <summary>
    /// Removes a client instance registration.
    /// </summary>
    /// <param name="uniqueClientInstanceName">Unique client instance name.</param>
    public static void Unregister(string uniqueClientInstanceName) =>
        Instances.TryRemove(uniqueClientInstanceName, out _);

    /// <summary>
    /// Gets an active client instance by its unique instance name.
    /// </summary>
    /// <param name="uniqueClientInstanceName">Unique client instance name.</param>
    /// <returns>Active CoreRemoting client, or <c>null</c> if not found.</returns>
    public static IRemotingClient Get(string uniqueClientInstanceName)
    {
        Instances.TryGetValue(uniqueClientInstanceName, out var client);
        return client;
    }

    /// <summary>
    /// Gets a list of active client instances.
    /// </summary>
    public static IEnumerable<IRemotingClient> ActiveInstances => Instances.Values;

    /// <summary>
    /// Gets or sets the default CoreRemoting client.
    /// </summary>
    public static IRemotingClient Default
    {
        get
        {
            if (_defaultRemotingClientRef == null)
                return null;

            _defaultRemotingClientRef.TryGetTarget(out var defaultClient);

            return defaultClient;
        }
        set
        {
            _defaultRemotingClientRef =
                value == null
                    ? null
                    : new WeakReference<IRemotingClient>(value);
        }
    }
}
