using System;
using System.Runtime.Serialization;

namespace CoreRemoting.RemoteDelegates;

/// <summary>
/// Base class for session-bound event arguments.
/// </summary>
[DataContract]
[Serializable]
public class SessionEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SessionEventArgs"/> class.
    /// Session identity is taken from ServerSession.CurrentSession.
    /// </summary>
    public SessionEventArgs()
    {
        SessionID = RemotingSession.Current != null ? RemotingSession.Current.SessionId : Guid.Empty;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SessionEventArgs"/> class.
    /// </summary>
    /// <param name="sessionId">Target session id (Guid.Empty matches all sessions).</param>
    public SessionEventArgs(Guid sessionId)
    {
        SessionID = sessionId;
    }

    /// <summary>
    /// Gets the session ID.
    /// </summary>
    [DataMember]
    public Guid SessionID { get; set; }
}
