using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Registry of event filter types available for polymorphic serialization.
/// </summary>
public static class EventFilterRegistry
{
    private static readonly ConcurrentDictionary<string, Type> _nameToType = new();
    private static readonly ConcurrentDictionary<Type, string> _typeToName = new();

    static EventFilterRegistry()
    {
        // built-in filter types, registered automatically
        Register<CombinedEventFilter>();
        Register<SessionEventFilter>();
    }

    /// <summary>
    /// Registers an event filter type.
    /// </summary>
    /// <typeparam name="T">Event filter type.</typeparam>
    public static void Register<T>() where T : IEventFilter
    {
        var type = typeof(T);
        var name = type.FullName;

        if (name == null)
        {
            throw new InvalidOperationException($"cannot determine a full name for type '{type}'");
        }

        if (_typeToName.ContainsKey(type))
        {
            return; // idempotent
        }

        _nameToType[name] = type;
        _typeToName[type] = name;
    }

    /// <summary>
    /// Resolves an event filter type by its full name.
    /// </summary>
    /// <param name="name">Type full name.</param>
    /// <returns>The type.</returns>
    /// <exception cref="SerializationException">If the type is not registered.</exception>
    public static Type GetType(string name)
    {
        if (name == null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (!_nameToType.TryGetValue(name, out var type))
        {
            throw new SerializationException(
                $"event filter type '{name}' is not registered. call EventFilterRegistry.Register<T>() on both sides");
        }

        return type;
    }

    /// <summary>
    /// Gets the name of a registered event filter type.
    /// </summary>
    /// <param name="type">Event filter type.</param>
    /// <returns>The type name.</returns>
    /// <exception cref="SerializationException">If the type is not registered.</exception>
    public static string GetName(Type type)
    {
        if (type == null)
        {
            throw new ArgumentNullException(nameof(type));
        }

        if (!_typeToName.TryGetValue(type, out var name))
        {
            throw new SerializationException(
                $"event filter type '{type.FullName}' is not registered");
        }

        return name;
    }

    /// <summary>
    /// Determines whether the specified type is registered.
    /// </summary>
    /// <param name="type">The type to check.</param>
    /// <returns>True if registered; otherwise, false.</returns>
    public static bool IsRegistered(Type type)
    {
        if (type == null)
        {
            return false;
        }

        return _typeToName.ContainsKey(type);
    }

    /// <summary>
    /// Gets all registered event filter types.
    /// </summary>
    /// <returns>Enumerable of registered types.</returns>
    public static IEnumerable<Type> GetRegisteredTypes()
    {
        return _typeToName.Keys;
    }
}
