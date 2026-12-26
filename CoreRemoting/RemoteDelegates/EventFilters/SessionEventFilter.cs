using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates.EventFilters;

/// <summary>
/// Event filter for session-bound events.
/// </summary>
[DataContract]
[Serializable]
public class SessionEventFilter : EventFilterBase<SessionEventArgs>
{
    /// <summary>
    /// Initializes a new instance of the SessionEventFilter class.
    /// </summary>
    public SessionEventFilter()
    {
        SessionIds = [];
    }

    /// <summary>
    /// Initializes a new instance of the SessionEventFilter class.
    /// </summary>
    /// <param name="sessionIds">Allowed session identities.</param>
    public SessionEventFilter(params Guid[] sessionIds)
    {
        SessionIds = [.. sessionIds ?? []];
    }

    /// <summary>
    /// Gets or sets the session identity set for this event filter.
    /// </summary>
    [DataMember]
    public Guid[] SessionIds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this filter is an auto-attached placeholder.
    /// Auto filters are resolved on the server against the current session id.
    /// </summary>
    [DataMember]
    public bool IsAutoAttached { get; set; }

    /// <summary>
    /// Returns true if SessionEventArgs is allowed to pass through the filter.
    /// </summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="args">The SessionEventArgs instance containing the event data.</param>
    /// <returns>
    ///   <c>true</c> if invocation is allowed; otherwise, <c>false</c>.
    /// </returns>
    protected override bool AllowInvocation(object sender, SessionEventArgs args)
    {
        // auto filter is resolved on the server; if invoked locally (e.g. FilterLocally),
        // it passes through since the client does not know which session id will be used
        if (IsAutoAttached)
            return true;

        // empty set matches everything
        if (SessionIds == null || SessionIds.Length == 0)
            return true;

        // wrong event args type cannot match
        if (args == null)
            return false;

        return SessionIds.Contains(args.SessionId);
    }
}
