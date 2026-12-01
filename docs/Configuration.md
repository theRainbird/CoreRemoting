## Configuration

### ServerConfig
Property | Description | Type | Default value
---------|-------------|------|--------------
HostName | Host name or IP address | string | "localhost"
NetworkPort | Network port to listen on | int | 9090
MessageEncryption | Specifies if communication should be encrypted on message level<br>_See also: [Message Encryption](Security.md)_ | bool | true
KeySize | Key size for asymmetric encryption _(only relevant, if message encryption is enabled)_ | int | 4096
SharedKeySize | Shared key size for symmetric encryption, in bits. Supported values: 128, 192, 256 _(only relevant, if message encryption is enabled)_ | int | 256
UseLegacySessionKeyDerivation | Use legacy session key derivation, where the symmetric shared secret is derived from the session ID _(for compatibility with old clients)_<br>_See also: [Session Key Derivation](Security.md)_ | bool | false
AllowSessionResumeFallback | Whether clients may silently fall back to a newly created session when a requested session resume cannot be honored. When `false` (strict mode), a refused resume throws `SessionResumeRejectedException`. An older server that doesn't send this flag is always treated as strict.<br>_See also: [Sessions](Sessions.md)_ | bool | true
Serializer | Specifies the serializer to be used | ISerializerAdapter | BsonSerializerAdapter
DependencyInjectionContainer | DI container used to resolve services | IDependencyInjectionContainer | CastleWindsorDependencyInjectionContainer
RegisterServicesAction | **Optional:** Action that is called on server startup, to register services in the DI container | Action&lt;IDependencyInjectionContainer&gt; | null
SessionRepository | Specifies a repository to hold sessions | ISessionRepository | SessionRepository
Channel | A channel to handle network communication | IServerChannel | TcpServerChannel
ChannelConnectionName | **Optional:** Connection name for channels that require one (e.g. pipe name for the Named Pipe channel) | string | null
AuthenticationRequired | Specifies if authentication is required | bool | false
AuthenticationProvider | **Optional:** A provider to handle authentication requests<br>_See also: [Authentication](Security.md)_ | IAuthenticationProvider | null
UniqueServerInstanceName | **Optional:** Unique name of the server instance | string | _Guid generated at runtime_
InactiveSessionSweepInterval | Sweep interval for inactive sessions in seconds _(No session sweeping if set to 0)_ | int | 60
MaximumSessionInactivityTime | Maximum inactivity time in minutes before a session is swept | int | 30
IsDefault | Specifies if this is the default server instance _(only relevant when using Classic Remoting API of CoreRemoting)_ | bool | false
WaitTimeForCurrentlyProcessedMessagesOnDispose | Time in milliseconds that `Dispose` waits for currently processed messages to finish. Set -1 to wait forever | int | -1
HkdfProvider | **Optional:** HKDF algorithm provider for the negotiated shared key | IHkdfProvider | _built-in_

***

### ClientConfig
Property | Description | Type | Default value
---------|-------------|------|--------------
UniqueClientInstanceName | **Optional:** Unique name of the client instance | string | _Guid generated at runtime_
ConnectionTimeout | Connection timeout in seconds _(0 means infinite)_ | int | 120
AuthenticationTimeout | Authentication timeout in seconds _(0 means infinite)_ | int | 30
InvocationTimeout | Invocation timeout in seconds _(0 means infinite)_ | int | 0
SendTimeout | Send timeout in seconds _(0 means infinite)_ | int | 30
ServerHostName | Host name or IP address of the remote server | string | "localhost"
ServerPort | Network port of the remote server | int | 9090
Serializer | Specifies the serializer to be used | ISerializerAdapter | BsonSerializerAdapter
MessageEncryption | Specifies if communication should be encrypted on message level<br>_See also: [Message Encryption](Security.md)_ | bool | true
KeySize | Key size for asymmetric encryption _(only relevant, if message encryption is enabled)_ | int | 4096
SharedKeySize | Shared key size for symmetric encryption, in bits. Supported values: 128, 192, 256 _(only relevant, if message encryption is enabled)_ | int | 256
Channel | A channel to handle network communication | IClientChannel | TcpClientChannel
ChannelConnectionName | **Optional:** Connection name for channels that require one (e.g. pipe name for the Named Pipe channel) | string | null
Credentials | **Optional:** Array of credentials for authentication _(depends on the authentication provider used on server side)_<br>_See also: [Authentication](Security.md)_ | Credential[] | null
Authenticator | **Optional:** Client-side authenticator implementing the authentication protocol. The built-in `DefaultAuthenticator` performs a single-phase authentication and is used when set to null. Set this for multi-phase protocols such as SRP, J-PAKE or OIDC<br>_See also: [Authentication](Security.md), [OIDC](OIDC.md)_ | IAuthenticator | DefaultAuthenticator
KeepSessionAliveInterval | Interval in seconds to keep session alive, even on idle _(session is not kept alive if set to 0)_. Required to be &gt; 0 for automatic reconnect to detect a dead connection | int | 20
IsDefault | Specifies if this is the default client instance _(only relevant when using Classic Remoting API of CoreRemoting)_ | bool | false
ProxyBuilder | **Optional:** Utility class used to create remoting proxies | RemotingProxyBuilder | _built-in_
WaitTimeForCurrentlyProcessedMessagesOnDispose | Time in milliseconds that `Dispose` waits for currently processed messages to finish. Set -1 to wait forever | int | 500
WaitTimeForGoodbyeOnDisconnect | Time in milliseconds that `Disconnect` waits for the "goodbye" message from the server. Set -1 to wait forever | int | 10000
PrivateKeyBlob | **Optional:** Private key blob of the client session key pair. When specified, this key pair is used instead of a newly generated one, which allows resuming a session after a process restart in combination with `ResumableSessionId` (the key size must match `KeySize`) | byte[] | null
ResumableSessionId | **Optional:** ID of an existing server-side session that should be resumed when connecting | Guid? | null
HkdfProvider | **Optional:** HKDF algorithm provider for the negotiated shared key | IHkdfProvider | _built-in_
AutoReconnect | Whether the client automatically reconnects after an unexpected loss of connection (e.g. a server restart), resumes its session if possible and replays its event subscriptions. Manual `Disconnect` calls and explicit authentication failures suppress auto-reconnect<br>_See also: [Sessions](Sessions.md)_ | bool | true
ReconnectMinDelay | Initial delay between automatic reconnect attempts in seconds. The delay doubles after each failed attempt, up to `ReconnectMaxDelay` | int | 1
ReconnectMaxDelay | Maximum delay between automatic reconnect attempts in seconds | int | 30
