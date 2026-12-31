using System.Text.Json.Serialization;

namespace CamusDB.WebConsole.Models;

/// <summary>
/// One connection that the user saved under a name. It is kept in the browser's localStorage, so it
/// has no field for a password or a token: <see cref="User"/> and <see cref="UsesToken"/> only tell
/// the console which secret to ask for.
/// </summary>
public sealed class SavedConnection
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Endpoint { get; set; } = "";

    /// <summary>A database name, or <c>database@edition</c>. Empty opens the first database of the server.</summary>
    public string Database { get; set; } = "";

    /// <summary><c>rest</c> or <c>grpc</c>.</summary>
    public string Protocol { get; set; } = "rest";

    /// <summary>The user to sign in as, or null when the connection has no user.</summary>
    public string? User { get; set; }

    /// <summary>True when the connection signs in with an access token.</summary>
    public bool UsesToken { get; set; }

    public string? BackupEndpoint { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    public int MaxRows { get; set; } = 1000;

    /// <summary>True when the console must ask for a password or a token before it connects.</summary>
    [JsonIgnore]
    public bool NeedsSecret => UsesToken || !string.IsNullOrEmpty(User);
}

/// <summary>What the connection dialog is open for.</summary>
public enum ConnectionFormMode
{
    /// <summary>Changes the connection of the session. Saving it is an option.</summary>
    Configure,

    /// <summary>Adds a saved connection, or changes one.</summary>
    Edit,

    /// <summary>Asks for the credentials of a saved connection, and connects.</summary>
    SignIn,
}
