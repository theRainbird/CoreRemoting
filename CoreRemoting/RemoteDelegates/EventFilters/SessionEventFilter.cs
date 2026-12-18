using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates;

/// <summary>
/// Event filter for session-bound events.
/// </summary>
[DataContract]
[Serializable]
public class SessionEventFilter : EventFilterBase<SessionEventArgs>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SessionEventFilter"/> class.
    /// </summary>
    /// <param name="sessions">Allowed session identities.</param>
    public SessionEventFilter(params Guid[] sessions)
    {
        Sessions = new HashSet<Guid>(sessions ?? Enumerable.Empty<Guid>());
    }

    /// <summary>
    /// Gets the session identity set for this event filter.
    /// </summary>
    [DataMember]
    public HashSet<Guid> Sessions { get; set; }

    /// <summary>
    /// Returns true if <see cref="SessionEventArgs"/> is allowed to pass through the filter.
    /// </summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="args">The <see cref="SessionEventArgs"/> instance containing the event data.</param>
    /// <returns>
    ///   <c>true</c> if invocation is allowed; otherwise, <c>false</c>.
    /// </returns>
    protected override bool AllowInvocation(object sender, SessionEventArgs args)
    {
        // check event arguments
        if (args == null || Sessions == null || !Sessions.Any())
        {
            return true;
        }

        // validate session id
        return Sessions.Contains(args.SessionID);
    }
}
