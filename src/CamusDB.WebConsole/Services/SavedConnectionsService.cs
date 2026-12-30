using CamusDB.WebConsole.Models;
using Microsoft.JSInterop;

namespace CamusDB.WebConsole.Services;

/// <summary>
/// Keeps the connections that the user saved, in the browser's localStorage. The list is per browser,
/// like the open tabs and the query history. It never holds a password or a token.
///
/// <para>The connection that the console is on is kept in sessionStorage, which belongs to one browser
/// tab. A reload then opens the same server again, and a connect in one tab does not move another tab
/// to a different server.</para>
/// </summary>
public sealed class SavedConnectionsService
{
    public const string StorageKey = "camusdb.webconsole.connections";

    public const string ActiveKey = "camusdb.webconsole.connection";

    public const int MaxEntries = 100;

    public const int MaxNameLength = 80;

    private readonly IJSRuntime _js;
    private readonly CamusSessionService _session;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<SavedConnection> _entries = [];
    private bool _restoreTried;

    public SavedConnectionsService(IJSRuntime js, CamusSessionService session)
    {
        _js = js;
        _session = session;
    }

    /// <summary>The saved connections, by name.</summary>
    public IReadOnlyList<SavedConnection> Entries => _entries;

    /// <summary>The saved connection that the session is on, or null.</summary>
    public SavedConnection? Active { get; private set; }

    /// <summary>Raised when the list or <see cref="Active"/> changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Reads the list from the browser. It reads each time, because another tab of the same browser can
    /// have changed the list.
    /// </summary>
    public async Task LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _entries = await ReadAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>Adds the connection, or replaces the saved one that has the same id.</summary>
    /// <exception cref="ArgumentException">A value is not valid. The message is for the user.</exception>
    /// <exception cref="InvalidOperationException">The name is taken, the list is full, or the browser refused the write.</exception>
    public async Task SaveAsync(SavedConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        connection.Name = connection.Name.Trim();
        if (connection.Name.Length == 0)
            throw new ArgumentException("Give the connection a name.");
        if (connection.Name.Length > MaxNameLength)
            throw new ArgumentException($"A connection name has at most {MaxNameLength} characters.");

        _session.CheckTarget(connection.Endpoint, connection.Database, connection.Protocol, connection.BackupEndpoint);

        // http://user:password@host is a valid URL, and it would put the password in localStorage.
        if (HasUserInfo(connection.Endpoint) || HasUserInfo(connection.BackupEndpoint))
            throw new ArgumentException("An endpoint cannot hold a user or a password. Use the fields under Authentication.");

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<SavedConnection> next = await ReadAsync().ConfigureAwait(false);

            if (next.Any(c => c.Id != connection.Id
                && string.Equals(c.Name, connection.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"A saved connection has the name '{connection.Name}' already.");
            }

            next.RemoveAll(c => c.Id == connection.Id);
            if (next.Count >= MaxEntries)
                throw new InvalidOperationException($"The browser keeps at most {MaxEntries} connections. Delete one first.");

            next.Add(connection);
            _entries = await WriteAsync(next).ConfigureAwait(false);

            if (Active?.Id == connection.Id)
                Active = connection;
        }
        finally
        {
            _gate.Release();
        }

        // An edit can point the active connection at another server than the one the session is on.
        await TrackAsync(opened: null).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<SavedConnection> next = await ReadAsync().ConfigureAwait(false);
            next.RemoveAll(c => c.Id == id);
            _entries = await WriteAsync(next).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (Active?.Id == id)
            await SetActiveAsync(null).ConfigureAwait(false);
        else
            Changed?.Invoke();
    }

    /// <summary>
    /// Opens the connection with no credentials. A server that needs a sign-in refuses it, and
    /// <see cref="CamusSessionService.RequiresAuthentication"/> is then true. It never tries the user of
    /// the connection with an empty password: that would count as a failed sign-in.
    /// </summary>
    public async Task ConnectWithoutSecretAsync(SavedConnection connection)
    {
        try
        {
            await _session.ConfigureAndConnectAsync(
                connection.Endpoint,
                connection.Database,
                connection.Protocol,
                connection.TimeoutSeconds,
                connection.MaxRows,
                backupEndpoint: connection.BackupEndpoint).ConfigureAwait(false);
        }
        finally
        {
            await TrackAsync(connection).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records which saved connection the session is on. Call it after each attempt to connect, also a
    /// failed one: the session then points at the new server, and the old connection must not keep its
    /// name on the screen.
    /// </summary>
    /// <param name="opened">The saved connection that the attempt used, or null when it used none.</param>
    public Task TrackAsync(SavedConnection? opened)
    {
        SavedConnection? next = new[] { opened, Active }.FirstOrDefault(c => c is not null && IsSessionOn(c));
        return SetActiveAsync(next);
    }

    /// <summary>
    /// The saved connection that this browser tab was on before a reload, or null. It gives an answer
    /// once: later in the life of the circuit, the session knows its own connection.
    /// </summary>
    public async Task<SavedConnection?> TakeRestorableAsync()
    {
        if (_restoreTried || Active is not null)
            return null;

        _restoreTried = true;

        string? id = await _js.InvokeAsync<string?>("camusStorage.getTabValue", ActiveKey).ConfigureAwait(false);
        if (string.IsNullOrEmpty(id))
            return null;

        await LoadAsync().ConfigureAwait(false);
        return _entries.FirstOrDefault(c => c.Id == id);
    }

    private bool IsSessionOn(SavedConnection connection) =>
        string.Equals(connection.Endpoint, _session.Endpoint, StringComparison.OrdinalIgnoreCase)
        && string.Equals(connection.Protocol, _session.Protocol, StringComparison.OrdinalIgnoreCase);

    private async Task SetActiveAsync(SavedConnection? connection)
    {
        Active = connection;

        try
        {
            await _js.InvokeVoidAsync("camusStorage.setTabValue", ActiveKey, connection?.Id).ConfigureAwait(false);
        }
        catch (JSException)
        {
            // Without sessionStorage, a reload opens the configured server.
        }
        catch (InvalidOperationException)
        {
            // Ignore when the circuit is disposing.
        }

        Changed?.Invoke();
    }

    private async Task<List<SavedConnection>> ReadAsync()
    {
        try
        {
            List<SavedConnection?>? stored = await _js
                .InvokeAsync<List<SavedConnection?>?>("camusStorage.getJson", StorageKey)
                .ConfigureAwait(false);

            return (stored ?? [])
                .OfType<SavedConnection>()
                .Where(c => !string.IsNullOrEmpty(c.Id) && !string.IsNullOrWhiteSpace(c.Name))
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JSException ex)
        {
            // Not an empty list: the next save would then replace the connections that are stored.
            throw new InvalidOperationException("The saved connections of this browser could not be read.", ex);
        }
    }

    private async Task<List<SavedConnection>> WriteAsync(List<SavedConnection> entries)
    {
        List<SavedConnection> sorted = entries.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();

        // The history and the tabs can lose a write without a message. A connection that the user saved
        // by hand cannot.
        if (!await _js.InvokeAsync<bool>("camusStorage.setJson", StorageKey, sorted).ConfigureAwait(false))
            throw new InvalidOperationException("The browser refused to store the connection. Its storage is full or turned off.");

        return sorted;
    }

    private static bool HasUserInfo(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.UserInfo.Length > 0;
}
