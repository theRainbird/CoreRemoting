# CoreRemoting.Authentication Namespace API Reference

This namespace contains the authentication framework for CoreRemoting, providing secure client authentication and identity management capabilities.

> **Breaking change (since 1.4):** `IAuthenticationProvider` now uses a message-based, multi-phase API. The old `bool Authenticate(Credential[] credentials, out RemotingIdentity identity)` signature no longer exists. See below for the current contract.

## Core Interfaces

### 🔄 IAuthenticationProvider
**Namespace:** `CoreRemoting.Authentication`

Server-side contract for validating client credentials and producing an authentication response.

#### Key Methods

| Method | Return Type | Description |
|--------|-------------|-------------|
| `Authenticate(AuthenticationRequestMessage request)` | `Task<AuthenticationResponseMessage>` | Validates the request and returns the authentication response (identity on success, error otherwise) |

#### Usage Example

```csharp
public class DatabaseAuthProvider : IAuthenticationProvider
{
    public Task<AuthenticationResponseMessage> Authenticate(AuthenticationRequestMessage request)
    {
        var username = request.Credentials?.FindByName("username");
        var password = request.Credentials?.FindByName("password");

        if (!ValidateUser(username, password))
            return Task.FromResult(AuthenticationResponseMessage.Error("Invalid credentials"));

        return Task.FromResult(new AuthenticationResponseMessage
        {
            IsAuthenticated = true,
            IsCompleted = true,
            AuthenticatedIdentity = new RemotingIdentity
            {
                Name = username,
                IsAuthenticated = true,
                AuthenticationType = "Database",
                Roles = GetUserRoles(username)
            }
        });
    }

    private bool ValidateUser(string username, string password) { /* ... */ }
    private string[] GetUserRoles(string username) { /* ... */ }
}
```

```csharp
// Wiring the provider into the server
var config = new ServerConfig()
{
    AuthenticationRequired = true,
    AuthenticationProvider = new DatabaseAuthProvider()
};

var server = new RemotingServer(config);
```

---

### 🔄 IAuthenticator
**Namespace:** `CoreRemoting.Authentication`

Client-side contract that drives the authentication protocol against the remote provider. For simple single-phase username/password authentication the built-in `DefaultAuthenticator` is used automatically; a custom `IAuthenticator` is only needed for multi-phase protocols (SRP, J-PAKE, OIDC).

#### Key Methods

| Method | Return Type | Description |
|--------|-------------|-------------|
| `Authenticate(Credential[] credentials, IAuthenticationProvider authProxy)` | `Task<AuthenticationResponseMessage>` | Runs the protocol against the remote provider proxy and returns the final response |

### 🏗️ DefaultAuthenticator
**Namespace:** `CoreRemoting.Authentication`

The default `IAuthenticator`. Wraps the client's credentials into a single `AuthenticationRequestMessage` and calls the remote provider once. Used when `ClientConfig.Authenticator` is `null`.

---

## Data Classes

### 🏗️ Credential
**Namespace:** `CoreRemoting.Authentication`
**Attributes:** `[DataContract]`, `[Serializable]`

A single name/value authentication credential.

#### Key Properties

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Name of the credential (e.g. "username", "password", "token") |
| `Value` | `string` | Value of the credential |

#### Usage Examples

```csharp
// Creating credentials
var credentials = new[]
{
    new Credential("username", "john.doe"),
    new Credential("password", "secretpassword")
};

// Client configuration with credentials
var clientConfig = new ClientConfig()
{
    ServerHostName = "localhost",
    ServerPort = 9090,
    Credentials = credentials
};
```

---

### 🏗️ RemotingIdentity
**Namespace:** `CoreRemoting.Authentication`
**Interfaces:** `IIdentity`
**Attributes:** `[DataContract]`, `[Serializable]`

Represents an authenticated identity on the server side.

#### Key Properties

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Name of the authenticated identity |
| `Domain` | `string` | Optional domain or realm name |
| `Roles` | `string[]` | Roles the identity is a member of |
| `AuthenticationType` | `string` | String describing the authentication type (e.g. "Database", "JWT", "LDAP") |
| `IsAuthenticated` | `bool` | Whether the identity was successfully authenticated |
| `Claims` | `IDictionary<string, string[]>` | Optional raw claims (e.g. OIDC JWT claims); `null` when the protocol provides no claim data |

---

## Message Classes

### 🏗️ AuthenticationRequestMessage
**Namespace:** `CoreRemoting.Authentication`
**Attributes:** `[DataContract]`, `[Serializable]`

Request sent from client to server carrying the credentials to validate.

#### Key Members

| Member | Type | Description |
|--------|------|-------------|
| `Credentials` | `Credential[]` | Array of credentials to be authenticated |
| `this[string name]` | `string` | Gets a credential value by name (case-insensitive), or null |

### 🏗️ AuthenticationResponseMessage
**Namespace:** `CoreRemoting.Authentication`
**Attributes:** `[DataContract]`, `[Serializable]`

Response sent from server to client with the result of an authentication round.

#### Key Properties

| Property | Type | Description |
|----------|------|-------------|
| `IsAuthenticated` | `bool` | Whether authentication was successful |
| `IsCompleted` | `bool` | Whether the authentication is finished (default `true`; set `false` to request another round) |
| `AuthenticatedIdentity` | `RemotingIdentity` | The authenticated identity (null if failed) |
| `Parameters` | `AuthenticationResponseParameter[]` | Optional parameters for advanced / multi-phase protocols |
| `ErrorMessage` | `string` | Optional error message |
| `NegotiatedSharedKey` | `NegotiatedSharedKey` | Optional key negotiated during authentication (e.g. SRP session key) |
| `this[string name]` | `string` | Gets a response parameter value by name (case-insensitive), or null |

#### Static Helpers

| Method | Description |
|--------|-------------|
| `AuthenticationResponseMessage.Error(string errorMessage = "Authentication failed")` | Builds a failed, completed response |

### 🏗️ AuthenticationResponseParameter
**Namespace:** `CoreRemoting.Authentication`
**Attributes:** `[DataContract]`, `[Serializable]`

A name/value parameter used by multi-phase authentication protocols.

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Parameter name (e.g. "salt") |
| `Value` | `string` | Parameter value |

### 🏗️ NegotiatedSharedKey
**Namespace:** `CoreRemoting.Authentication`
**Attributes:** `[DataContract]`, `[Serializable]`

Carries keying material negotiated during authentication. When present in the final response, both endpoints switch to this key for symmetric message encryption as soon as authentication completes, replacing the handshake session key.

#### Key Members

| Member | Type | Description |
|--------|------|-------------|
| `InputKeyMaterial` | `byte[]` | Keying material used for session key derivation |
| `IsSerialized` | `bool` | Whether the keying material is serialized and sent over the wire (protocols like SRP/J-PAKE derive it independently on both sides, so it is not serialized) |
| `ContainsKeyMaterial` | `bool` | Whether input keying material exists |
| `GetSerializableCopy()` | `NegotiatedSharedKey` | Returns a copy prepared for serialization (excludes key material when `IsSerialized` is false) |

---

## Authentication Flow

### Single-phase (default)

1. **Client Configuration**: Client sets `Credentials` in `ClientConfig` (uses `DefaultAuthenticator`).
2. **Connection**: Client connects to the server.
3. **Request**: Client sends an `AuthenticationRequestMessage` with the credentials.
4. **Validation**: Server calls `IAuthenticationProvider.Authenticate()`.
5. **Response**: Server returns an `AuthenticationResponseMessage` with `IsCompleted = true`.
6. **Session**: On success, the `RemotingIdentity` is stored in the session.

### Multi-phase

Same as above, except the provider returns `IsCompleted = false` with challenge data in `Parameters`. The client's `IAuthenticator` sends another request, repeating until `IsCompleted = true`. The final response may carry a `NegotiatedSharedKey` that replaces the session key.

```
Client                                   Server
  |                                        |
  |-- Connect() -------------------------->|
  |                                        |
  |-- AuthenticationRequestMessage ------->|
  |                                        |-- Authenticate()
  |<-- Response (IsCompleted=false, ------|   (challenge in Parameters)
  |      Parameters)                       |
  |-- AuthenticationRequestMessage ------->|   (response to challenge)
  |                                        |-- Authenticate()
  |<-- Response (IsCompleted=true, -------|   (identity + optional
  |      NegotiatedSharedKey)              |    NegotiatedSharedKey)
  |                                        |
  |                                        |-- Store RemotingIdentity in session
```

---

## Security Considerations

### Best Practices

1. **Secure Transport**: Always use message encryption (`MessageEncryption = true`)
2. **Credential Validation**: Validate all input parameters and handle null/empty values
3. **Error Handling**: Don't reveal specific authentication failures (user not found vs wrong password)
4. **Rate Limiting**: Implement rate limiting to prevent brute force attacks
5. **Session Management**: Use appropriate session timeouts and cleanup
6. **Password Storage**: Never store plain text passwords, always use salted hashes
7. **Key Exchange**: Prefer password-authenticated key-exchange providers (SRP, J-PAKE) so the password is never transmitted

---

## See Also

- [CoreRemoting](CoreRemoting.md) - Core client and server classes
- [CoreRemoting.Channels](CoreRemoting-Channels.md) - Transport layer
- [CoreRemoting.RpcMessaging](CoreRemoting-RpcMessaging.md) - Message types
- [Security](../Security.md) - Security overview and best practices
- [OIDC](../OIDC.md) - OpenID Connect authentication
