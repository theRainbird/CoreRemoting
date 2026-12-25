using System;
using System.Runtime.Serialization;
using CoreRemoting.RemoteDelegates.EventFilters;

namespace CoreRemoting.RemoteDelegates;

/// <summary>
/// Describes a remote delegate.
/// </summary>
[DataContract]
[Serializable]
public class RemoteDelegateInfo
{
    [DataMember]
    private Guid _handlerKey;

    [DataMember]
    private string _delegateTypeName;

    [DataMember]
    private IEventFilter _filter;

    /// <summary>
    /// Creates a new instance of the RemoteDelegateInfo class.
    /// </summary>
    /// <param name="handlerKey">Unique handler key of the client delegate</param>
    /// <param name="delegateTypeName">Type name of the client delegate</param>
    /// <param name="filter">Optional event filter</param>
    public RemoteDelegateInfo(Guid handlerKey, string delegateTypeName, IEventFilter filter = null)
    {
        _handlerKey = handlerKey;
        _delegateTypeName = delegateTypeName;
        _filter = filter;
    }

    /// <summary>
    /// Gets the handler key of the client delegate.
    /// </summary>
    public Guid HandlerKey => _handlerKey;

    /// <summary>
    /// Gets the type name of the client delegate.
    /// </summary>
    public string DelegateTypeName => _delegateTypeName;

    /// <summary>
    /// Gets the event filter, or null if no filtering.
    /// </summary>
    public IEventFilter Filter => _filter;
}
