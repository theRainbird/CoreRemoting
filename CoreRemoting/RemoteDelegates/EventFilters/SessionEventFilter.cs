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
        Sessions = new HashSet<Guid>();
    }

    /// <summary>
    /// Initializes a new instance of the SessionEventFilter class.
    /// </summary>
    /// <param name="sessions">Allowed session identities.</param>
    public SessionEventFilter(params Guid[] sessions)
    {
        Sessions = new HashSet<Guid>(sessions ?? Enumerable.Empty<Guid>());
    }

    /// <summary>
    /// Gets or sets the session identity set for this event filter.
    /// </summary>
    [DataMember]
    public HashSet<Guid> Sessions { get; set; }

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
        // empty set matches everything
        if (Sessions == null || !Sessions.Any())
        {
            return true;
        }

        // wrong event args type cannot match
        if (args == null)
        {
            return false;
        }

        return Sessions.Contains(args.SessionID);
    }
}
