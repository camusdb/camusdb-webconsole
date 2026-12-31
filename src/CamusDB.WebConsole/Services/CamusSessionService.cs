using System.Data;
using System.Globalization;
using CamusDB.Client;
using CamusDB.WebConsole.Models;
using CamusDB.WebConsole.Options;
using Microsoft.Extensions.Options;

namespace CamusDB.WebConsole.Services;

/// <summary>
/// Per-circuit CamusDB connection. OpenAsync only validates the connection string;
/// connectivity is proven with ping.
///
/// <para>Credentials are never put in the connection string: the driver's parser splits on ';', so a
/// password containing one would be mangled, and configured credentials make the driver share its token
/// process-wide. Instead the console opens an unauthenticated connection and calls
/// <see cref="CamusConnection.LoginAsync"/>, which keeps the minted token private to this circuit while
/// still letting the driver renew it and replay a statement whose token went stale.</para>
/// </summary>
public sealed class CamusSessionService : IAsyncDisposable
{
    /// <summary>Authentication failed — bad token, unknown user, or wrong password.</summary>
    public const string AuthFailedCode = "CADB0516";

    /// <summary>Authenticated, but lacking the privilege the statement needs on some table.</summary>
    public const string PrivilegeDeniedCode = "CADB0517";

    /// <summary>
    /// Too many login attempts for the account, or the server is too busy to check a password. The
    /// client retries the busy case three times, so the code reaches the console only when it lasts.
    /// </summary>
    public const string LoginRateLimitedCode = "CADB0518";

    /// <summary>Credentials sent over plaintext where the server requires TLS.</summary>
    public const string TlsRequiredCode = "CADB0519";

    /// <summary>The outcome of a COMMIT or ROLLBACK is not known. Send the same statement again on the same transaction.</summary>
    public const string FinalizeUnresolvedCode = "CADB0509";

    /// <summary>The node has no <c>kahuna.backup_dir</c>, so the whole backup surface is unavailable.</summary>
    public const string BackupNotConfiguredCode = "CADB0700";

    /// <summary>A chain does not start at a full backup, or has a gap, broken link, or cycle.</summary>
    public const string BackupChainInvalidCode = "CADB0701";

    /// <summary>An incremental's parent aged past the retention floor; take a full backup instead.</summary>
    public const string BackupNeedsFullBackupCode = "CADB0702";

    /// <summary>The parent named by an incremental request does not exist.</summary>
    public const string BackupParentMissingCode = "CADB0705";

    /// <summary>An artifact is missing, truncated, duplicated, or fails its recorded digest.</summary>
    public const string BackupCorruptArtifactCode = "CADB0706";

    /// <summary>A coordinated backup reached a node that does not lead the backup meta partition.</summary>
    public const string BackupNotCoordinatorCode = "CADB070E";

    /// <summary>
    /// Asks the server directly whether this session is a superuser. Returns true/false for the calling
    /// session and SQL NULL when authentication is disabled — there is no verified identity to report,
    /// and in that case the gated statements are open to any caller anyway. It needs no privilege, and
    /// a FROM-less SELECT opens no table, so it is allowed to any authenticated caller.
    /// </summary>
    private const string SuperuserProbeSql = "SELECT is_superuser()";

    /// <summary>
    /// Fallback for a server too old to know <c>is_superuser()</c>. It infers the same bit the only way
    /// available there: run something carrying the identical superuser gate and see whether it is
    /// refused. A pattern matching nothing returns zero rows rather than raising, so a superuser pays
    /// one empty result set and anyone else is refused with CADB0517.
    /// </summary>
    private const string AdminProbeFallbackSql = "SHOW VARIABLES LIKE 'camus_console_admin_probe_%'";

    /// <summary>
    /// Ceiling on <see cref="MaxRows"/>, and on the rows one result may hold after Fetch more. The
    /// driver buffers a whole response, so this is a memory bound, not only a display one — and it
    /// keeps <c>MaxRows + 1</c> far from <see cref="int.MaxValue"/>.
    /// </summary>
    public const int MaxRowsLimit = 100_000;

    /// <summary>Ceiling on <see cref="TimeoutSeconds"/>: a request held open longer holds a circuit and a connection.</summary>
    public const int MaxTimeoutSeconds = 600;

    private readonly object _gate = new();
    private CamusConnection? _connection;
    private CamusConnectionStringBuilder? _builder;
    private bool _connected;
    private string? _lastError;

    // Held for the circuit's lifetime so a reconnect (or a database switch while disconnected)
    // re-authenticates without asking again. Never persisted anywhere.
    private string? _password;
    private string? _accessToken;

    private readonly EndpointAllowList _allowList;
    private readonly LoginAttemptThrottle _throttle;
    private readonly ILogger<CamusSessionService> _logger;

    // The endpoints this deployment was configured with. They stay acceptable whatever the allowlist
    // says: an operator who wrote an endpoint into configuration has already decided it, and refusing
    // it here would turn one missing list entry into a console that cannot reach its own server.
    private readonly string _configuredEndpoint;
    private readonly string _configuredBackupEndpoint;

    public CamusSessionService(
        IOptions<CamusDbOptions> options,
        EndpointAllowList allowList,
        LoginAttemptThrottle throttle,
        ILogger<CamusSessionService> logger)
    {
        _allowList = allowList;
        _throttle = throttle;
        _logger = logger;

        CamusDbOptions o = options.Value;
        Endpoint = o.Endpoint;
        Database = o.Database;
        if (TrySplitDatabaseName(o.Database, out string configuredDatabase, out string? configuredEdition))
        {
            Database = configuredDatabase;
            Edition = configuredEdition;
        }
        Protocol = NormalizeProtocol(o.Protocol);
        TimeoutSeconds = ClampTimeout(o.TimeoutSeconds);
        MaxRows = ClampMaxRows(o.MaxRows);
        TokenLifetimeSeconds = o.TokenLifetimeSeconds;
        EndpointLocked = o.LockEndpoint;
        AllowInsecureCredentials = o.AllowInsecureCredentials;

        BackupEndpoint = o.BackupEndpoint.Trim();
        BackupTimeoutSeconds = o.BackupTimeoutSeconds;

        _configuredEndpoint = Endpoint.Trim();
        _configuredBackupEndpoint = BackupEndpoint;

        RequiresAccessToken = o.RequireAccessToken;

        // Startup already refuses this combination, so reaching here with credentials means the
        // service was built outside the host. Dropping them keeps the one invariant the flag states.
        User = RequiresAccessToken ? "" : o.User.Trim();
        _password = RequiresAccessToken || string.IsNullOrEmpty(o.Password) ? null : o.Password;
        _accessToken = string.IsNullOrWhiteSpace(o.AccessToken) ? null : o.AccessToken.Trim();
    }

    public string Endpoint { get; private set; }

    /// <summary>
    /// The database of the session, by its name or by an alias. It never holds an edition: see
    /// <see cref="Edition"/> and <see cref="ConnectionDatabase"/>.
    /// </summary>
    public string Database { get; private set; }

    /// <summary>
    /// The schema edition that the session selects, or null for a request with no edition. During a
    /// migration, a request with no edition finds each name in the previous edition first, then in the
    /// new one. A switch to another database clears the edition, because an edition belongs to its
    /// database.
    /// </summary>
    public string? Edition { get; private set; }

    /// <summary>
    /// The name that the driver sends: <c>database</c>, or <c>database@edition</c> when the session
    /// selects an edition. Each statement, transaction and schema read of the session uses it.
    /// </summary>
    public string ConnectionDatabase => Edition is null ? Database : $"{Database}@{Edition}";

    /// <summary>
    /// True when the statements of the session go to <paramref name="connectionDatabase"/>, an earlier
    /// value of <see cref="ConnectionDatabase"/>.
    /// </summary>
    public bool IsOnDatabase(string connectionDatabase) =>
        string.Equals(ConnectionDatabase, connectionDatabase, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Splits <c>database@edition</c> into its two parts. A text without <c>@</c> is a database name
    /// with no edition. The server refuses a malformed selector such as <c>shop@</c> or
    /// <c>shop@a@b</c> with <c>CADB0400</c>, so it is refused here too.
    /// </summary>
    public static bool TrySplitDatabaseName(string? text, out string database, out string? edition)
    {
        database = (text ?? "").Trim();
        edition = null;

        int at = database.IndexOf('@', StringComparison.Ordinal);
        if (at < 0)
            return database.Length > 0;

        string name = database[..at].Trim();
        string selected = database[(at + 1)..].Trim();
        if (name.Length == 0 || !SqlBuilder.IsValidEditionName(selected))
            return false;

        database = name;
        edition = selected;
        return true;
    }

    /// <summary>The database and edition of <paramref name="text"/>, or an <see cref="ArgumentException"/>.</summary>
    private static (string Database, string? Edition) SplitDatabaseName(string text, string parameter)
    {
        if (!TrySplitDatabaseName(text, out string database, out string? edition))
            throw new ArgumentException(
                $"'{text.Trim()}' is not a valid database name. Write database or database@edition. An edition name "
                + "has ASCII letters, digits and _ only.", parameter);

        return (database, edition);
    }

    public string Protocol { get; private set; }

    public int TimeoutSeconds { get; private set; }

    public int MaxRows { get; private set; }

    public int TokenLifetimeSeconds { get; private set; }

    /// <summary>See <see cref="Options.CamusDbOptions.AllowInsecureCredentials"/>.</summary>
    public bool AllowInsecureCredentials { get; }

    /// <summary>
    /// Explicit backup administration endpoint, or empty to let the driver fall back to
    /// <see cref="Endpoint"/>. See <see cref="Options.CamusDbOptions.BackupEndpoint"/>.
    /// </summary>
    public string BackupEndpoint { get; private set; }

    public int BackupTimeoutSeconds { get; private set; }

    /// <summary>
    /// The endpoint backup calls will actually reach. The backup API is REST-only, so a gRPC
    /// connection has nowhere to send them unless <see cref="BackupEndpoint"/> is set — that case
    /// reports null so the UI can say which key to set instead of surfacing a driver error per click.
    /// </summary>
    public string? EffectiveBackupEndpoint =>
        !string.IsNullOrEmpty(BackupEndpoint) ? BackupEndpoint
        : string.Equals(Protocol, "grpc", StringComparison.OrdinalIgnoreCase) ? null
        : Endpoint;

    /// <summary>True when server configuration pins the endpoint and protocol — see <see cref="CamusDbOptions.LockEndpoint"/>.</summary>
    public bool EndpointLocked { get; private set; }

    /// <summary>
    /// True when this deployment accepts a supplied access token as the only way to authenticate —
    /// see <see cref="CamusDbOptions.RequireAccessToken"/>. It does not require authentication: an
    /// unauthenticated connection to a server that permits one is still allowed.
    /// </summary>
    public bool RequiresAccessToken { get; }

    /// <summary>
    /// True when this circuit was opened by a vendor launch. The console then holds a token it did
    /// not mint and cannot show, and its database was chosen by the vendor rather than by the
    /// visitor — so remembered browser preferences must not override it.
    /// </summary>
    public bool IsVendorSession { get; private set; }

    /// <summary>
    /// Address of the browser this circuit belongs to, used to count failed sign-in attempts across
    /// circuits. <see cref="LoginAttemptThrottle.UnknownClient"/> until the root component supplies
    /// it — the request that carries the address is finished before the circuit starts, so the value
    /// has to be handed down rather than read here.
    /// </summary>
    public string ClientKey { get; private set; } = LoginAttemptThrottle.UnknownClient;

    /// <summary>
    /// Applies the client address for this circuit. Called once, from the root component. Later calls
    /// are ignored: a circuit belongs to one browser for its whole life, and a second value could only
    /// come from something trying to trade a counted address for a fresh one.
    /// </summary>
    public void SetClientKey(string? clientKey)
    {
        if (!string.Equals(ClientKey, LoginAttemptThrottle.UnknownClient, StringComparison.Ordinal))
            return;

        if (!string.IsNullOrWhiteSpace(clientKey))
            ClientKey = clientKey.Trim();
    }

    /// <summary>User the console authenticates as, or empty when connecting unauthenticated.</summary>
    public string User { get; private set; }

    public bool IsConnected => _connected && _connection?.State == ConnectionState.Open;

    /// <summary>True when a bearer token has been minted (or supplied) for this session.</summary>
    public bool IsAuthenticated => IsConnected && _connection?.AccessToken is not null;

    /// <summary>
    /// True when the session can actually authenticate. A remembered user name alone does not count —
    /// the password is never persisted, so it has to be supplied again.
    /// </summary>
    public bool HasCredentials =>
        (!string.IsNullOrEmpty(User) && _password is not null) || !string.IsNullOrEmpty(_accessToken);

    /// <summary>True when a token was supplied verbatim rather than minted from a password.</summary>
    public bool UsesSuppliedToken => !string.IsNullOrEmpty(_accessToken);

    /// <summary>
    /// Set when the last connect attempt failed because the server has authentication enabled and this
    /// session had no usable credentials. The UI uses it to prompt for a login rather than just
    /// reporting an error.
    /// </summary>
    public bool RequiresAuthentication { get; private set; }

    /// <summary>
    /// True when the probe run at connect time showed this session may run the administration
    /// statements — a superuser, or any caller against a server with authentication disabled.
    /// </summary>
    public bool HasAdminAccess { get; private set; }

    /// <summary>
    /// True when the probe reached a verdict. It stays false when the probe failed for a reason that
    /// says nothing about privilege (an older server that does not know SHOW VARIABLES, a transport
    /// hiccup), so the console can offer the views anyway and let the statement report the problem.
    /// </summary>
    public bool AdminAccessProbed { get; private set; }

    /// <summary>
    /// Whether this session is a superuser, as the server reports it. Null means the question does not
    /// apply — authentication is disabled, so there is no verified identity and the gated statements
    /// are open to everyone — or that the probe reached no verdict.
    /// </summary>
    public bool? IsSuperuser { get; private set; }

    /// <summary>
    /// True when this session may read the node stats (disk, CPU and memory). A superuser may, and so
    /// may every caller when authentication is off. An account that is not a superuser may when it
    /// holds the MONITOR privilege (<c>GRANT MONITOR ON *.* TO user</c>), which no SQL function
    /// reports, so the connect makes one node stats call to find out.
    /// </summary>
    public bool HasMonitorAccess { get; private set; }

    /// <summary>
    /// True when the administration page is worth offering. Each connected user gets it: the Activity
    /// tab shows any user that user's own statements and transactions. A MONITOR account also gets the
    /// Node tab, and a superuser gets each tab. See <see cref="AdminAccessProbed"/>.
    /// </summary>
    public bool ShowAdministration => IsConnected;

    public string? LastError => _lastError;

    public string ServerVersion => _connection?.ServerVersion ?? "";

    public event Action? Changed;

    // The session's explicit transaction, between BEGIN and COMMIT or ROLLBACK. The driver keeps it on
    // the session connection and sends its identifiers with each statement that has it as its
    // Transaction. Null in autocommit.
    private CamusTransaction? _transaction;

    // Statements of one transaction go to the server one at a time. A script, a dialog and the grid can
    // run statements at the same time, and the server does not run two statements of one transaction
    // in parallel.
    private readonly SemaphoreSlim _transactionGate = new(1, 1);

    /// <summary>
    /// Raised when a transaction starts or ends, and when a statement runs in it. It is separate from
    /// <see cref="Changed"/>, because a change of the session reloads the schema tree, and a
    /// transaction does not change what the tree shows.
    /// </summary>
    public event Action? TransactionChanged;

    /// <summary>True between a <c>BEGIN</c> and its <c>COMMIT</c> or <c>ROLLBACK</c>.</summary>
    public bool InTransaction => _transaction is not null;

    /// <summary>
    /// The database of the open transaction. The session does not switch to another database while
    /// the transaction is open (<see cref="ChangeDatabaseAsync"/>).
    /// </summary>
    public string? TransactionDatabase { get; private set; }

    /// <summary>When the open transaction started.</summary>
    public DateTimeOffset? TransactionStartedAt { get; private set; }

    /// <summary>The number of statements that ran with success in the open transaction.</summary>
    public int TransactionStatements { get; private set; }

    /// <summary>
    /// The value of the cluster setting <c>transactional_ddl_enabled</c> when the open transaction
    /// started. When it is on, schema DDL in the transaction commits and rolls back with the
    /// transaction. When it is off, CamusDB commits each schema DDL statement at once. Null when the
    /// console could not read the setting: <c>SHOW VARIABLES</c> needs a superuser, and an older
    /// server does not know the setting.
    /// </summary>
    public bool? TransactionalDdl { get; private set; }

    /// <summary>
    /// True when a statement of the open transaction changed the schema. When the transaction ends,
    /// the schema tree must load again: with transactional DDL, the change becomes visible to other
    /// sessions at <c>COMMIT</c>, and a <c>ROLLBACK</c> removes it.
    /// </summary>
    public bool TransactionChangedSchema { get; private set; }

    /// <summary>The open transaction, or null. Statements that run in it hold <see cref="TransactionGate"/>.</summary>
    internal CamusTransaction? Transaction => _transaction;

    /// <summary>
    /// The handle <c>{pt}.{counter}</c> of the open transaction, or null. <c>SHOW QUERIES</c> gives it
    /// as <c>transaction_id</c>, and the <c>transaction_id</c> of <c>SHOW TRANSACTIONS</c> ends with
    /// <c>-t{pt}.{counter}</c>. The Activity tab uses it to mark the console's own transaction.
    /// </summary>
    public string? TransactionHandle =>
        _transaction is { } transaction
            ? string.Create(CultureInfo.InvariantCulture, $"{transaction.TxnIdPT}.{transaction.TxnIdCounter}")
            : null;

    internal SemaphoreSlim TransactionGate => _transactionGate;

    /// <summary>Starts an explicit transaction in the current database.</summary>
    /// <exception cref="InvalidOperationException">A transaction is already open.</exception>
    internal async Task BeginTransactionAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
            throw new InvalidOperationException(
                $"A transaction is already open in database '{TransactionDatabase}'. Commit it or roll it back first.");

        bool? transactionalDdl = await ReadTransactionalDdlAsync(cancellationToken).ConfigureAwait(false);
        CamusTransaction transaction = await GetConnection().BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        _transaction = transaction;
        TransactionDatabase = Database;
        TransactionStartedAt = DateTimeOffset.Now;
        TransactionStatements = 0;
        TransactionalDdl = transactionalDdl;
        TransactionChangedSchema = false;
        UnresolvedFinalize = null;
        TransactionChanged?.Invoke();
    }

    /// <summary>
    /// Reads <c>transactional_ddl_enabled</c> from this node with <c>SHOW VARIABLES</c>. The value
    /// merges the cluster setting over the node's file configuration. Null when the session is not a
    /// superuser, when the server does not know the setting, or when the read fails. The read has a
    /// short limit, because BEGIN waits for it.
    /// </summary>
    private async Task<bool?> ReadTransactionalDdlAsync(CancellationToken cancellationToken)
    {
        if (!HasAdminAccess)
            return null;

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            await using CamusCommand command =
                GetConnection().CreateCamusCommand("SHOW VARIABLES LIKE 'transactional_ddl_enabled'");
            await using CamusDataReader reader =
                await command.ExecuteReaderAsync(limit.Token).ConfigureAwait(false);

            int nameOrdinal = -1;
            int valueOrdinal = -1;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string field = reader.GetName(i);
                if (string.Equals(field, "variable", StringComparison.OrdinalIgnoreCase))
                    nameOrdinal = i;
                else if (string.Equals(field, "value", StringComparison.OrdinalIgnoreCase))
                    valueOrdinal = i;
            }

            if (nameOrdinal < 0 || valueOrdinal < 0)
                return null;

            while (await reader.ReadAsync(limit.Token).ConfigureAwait(false))
            {
                if (!string.Equals(Convert.ToString(reader.GetValue(nameOrdinal)), "transactional_ddl_enabled", StringComparison.OrdinalIgnoreCase))
                    continue;

                return Convert.ToString(reader.GetValue(valueOrdinal))?.Trim().ToLowerInvariant() switch
                {
                    "true" or "on" or "1" => true,
                    "false" or "off" or "0" => false,
                    _ => null,
                };
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (CamusException)
        {
            return null;
        }
    }

    /// <summary>Records that a statement of the open transaction changed the schema.</summary>
    internal void MarkTransactionSchemaChange()
    {
        if (_transaction is not null)
            TransactionChangedSchema = true;
    }

    /// <summary>
    /// The finalize statement, <c>COMMIT</c> or <c>ROLLBACK</c>, whose outcome is not known, or null.
    /// The driver retries a finalize that fails with <c>CADB0509</c> on the same transaction, and it
    /// gives up after a limit. The server then keeps the transaction, and the write can already be
    /// committed. So the session keeps the transaction open, and only the same finalize can run in it.
    /// </summary>
    public string? UnresolvedFinalize { get; private set; }

    /// <summary>
    /// Commits the open transaction. The transaction is closed also when the commit fails: the server
    /// rolls back a transaction whose commit it refuses. A commit that fails with <c>CADB0509</c> keeps
    /// the transaction open (<see cref="UnresolvedFinalize"/>).
    /// </summary>
    /// <returns>The commit timestamp, or null when the server sent none (a transaction that wrote nothing).</returns>
    internal async Task<CamusHlcTimestamp?> CommitTransactionAsync()
    {
        CamusTransaction transaction = _transaction
            ?? throw new InvalidOperationException("No transaction is open, so there is nothing to commit.");

        // No cancellation: a commit that the client stops halfway has an unknown outcome, and it can
        // leave locks on the server until their lease expires.
        await FinalizeAsync(transaction, "COMMIT", t => t.CommitAsync(CancellationToken.None)).ConfigureAwait(false);
        return transaction.CommitTimestamp;
    }

    /// <summary>
    /// Rolls back the open transaction. The transaction is closed also when the rollback fails, except
    /// for <c>CADB0509</c> (<see cref="UnresolvedFinalize"/>).
    /// </summary>
    internal Task RollbackTransactionAsync()
    {
        CamusTransaction transaction = _transaction
            ?? throw new InvalidOperationException("No transaction is open, so there is nothing to roll back.");

        return FinalizeAsync(transaction, "ROLLBACK", t => t.RollbackAsync(CancellationToken.None));
    }

    private async Task FinalizeAsync(CamusTransaction transaction, string statement, Func<CamusTransaction, Task> finalize)
    {
        try
        {
            await finalize(transaction).ConfigureAwait(false);
        }
        catch (CamusException ex) when (ex.Code == FinalizeUnresolvedCode && ReferenceEquals(_transaction, transaction))
        {
            UnresolvedFinalize = statement;
            TransactionChanged?.Invoke();
            throw;
        }
        catch
        {
            await CloseTransactionAsync(transaction).ConfigureAwait(false);
            throw;
        }

        await CloseTransactionAsync(transaction).ConfigureAwait(false);
    }

    /// <summary>Stops holding <paramref name="transaction"/> and disposes it.</summary>
    private async Task CloseTransactionAsync(CamusTransaction transaction)
    {
        if (ReferenceEquals(_transaction, transaction))
            TakeTransaction();

        await DisposeTransactionAsync(transaction).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the open transaction after a failure, and rolls it back. A statement that fails on the
    /// server makes the server roll the transaction back. A statement that the driver refuses before it
    /// sends it, such as <c>TRUNCATE</c> in a transaction (<c>CADB0538</c>), leaves the transaction open
    /// on the server with its locks, so the rollback here ends it.
    /// </summary>
    internal async Task DiscardTransactionAsync()
    {
        if (TakeTransaction() is { } transaction)
            await DisposeTransactionAsync(transaction).ConfigureAwait(false);
    }

    /// <summary>
    /// Disposes a transaction that the session no longer holds. The driver rolls back a transaction
    /// that did not commit or roll back when it disposes it, and it ignores the failure of that
    /// rollback: the usual cause is a transaction that the server ended already. The wait has a limit,
    /// because the server can be gone. A transaction that is still open on the server then ends at the
    /// server's idle timeout.
    /// </summary>
    private static async Task DisposeTransactionAsync(CamusTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // The rollback goes on without the session, or it failed. Nothing is left to do here.
        }
    }

    /// <summary>Counts a statement that ran with success in the open transaction.</summary>
    internal void CountTransactionStatement()
    {
        if (_transaction is null)
            return;

        TransactionStatements++;
        TransactionChanged?.Invoke();
    }

    private CamusTransaction? TakeTransaction()
    {
        CamusTransaction? transaction = Interlocked.Exchange(ref _transaction, null);
        if (transaction is null)
            return null;

        TransactionDatabase = null;
        TransactionStartedAt = null;
        TransactionStatements = 0;
        TransactionalDdl = null;
        TransactionChangedSchema = false;
        UnresolvedFinalize = null;
        TransactionChanged?.Invoke();
        return transaction;
    }

    /// <summary>
    /// Applies a preferred database name before the first connect (e.g. from localStorage).
    /// Ignored once a connection is open.
    /// </summary>
    public void PreferDatabase(string database)
    {
        if (IsConnected || string.IsNullOrWhiteSpace(database) || database.Contains(';', StringComparison.Ordinal))
            return;

        if (!TrySplitDatabaseName(database, out string name, out string? edition))
            return;

        Database = name;
        Edition = edition;
    }

    /// <summary>
    /// Applies a remembered user name before the first connect. The password is never remembered, so
    /// this only prefills the Configure dialog — it does not make the session able to authenticate.
    /// </summary>
    public void PreferUser(string user)
    {
        // A remembered name would prefill a dialog that no longer offers the field, and would then
        // be reported as this session's identity while the token is what actually authenticated it.
        if (RequiresAccessToken)
            return;

        if (IsConnected || string.IsNullOrWhiteSpace(user) || !string.IsNullOrEmpty(User))
            return;

        User = user.Trim();
    }

    /// <summary>
    /// Applies a vendor launch ticket before the first connect. Called once, from the interactive
    /// circuit, with a ticket that never left the server.
    ///
    /// <para>The token is stored in the same private field a configured <c>AccessToken</c> uses, so
    /// it is reachable only through <see cref="UsesSuppliedToken"/> — there is no getter that hands
    /// it back, and the Configure dialog never prefills it.</para>
    ///
    /// <para>A ticket that pins the endpoint also locks it: the visitor of a vendor-provisioned
    /// console must not be able to repoint it at another server and carry the vendor's token there.</para>
    /// </summary>
    public void ApplyLaunchTicket(ConsoleLaunchTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        // Arriving after a connection is open would mean a second handoff into a live circuit;
        // there is no such path, and honouring it would swap credentials underneath open state.
        if (IsConnected)
            return;

        IsVendorSession = true;

        if (!string.IsNullOrEmpty(ticket.AccessToken))
        {
            // A supplied token and a user/password pair are exclusive in the driver.
            _accessToken = ticket.AccessToken;
            User = "";
            _password = null;
        }

        if (!string.IsNullOrWhiteSpace(ticket.Database))
        {
            // A ticket can name an edition, as a client does: shop@v2.
            if (TrySplitDatabaseName(ticket.Database, out string ticketDatabase, out string? ticketEdition))
            {
                Database = ticketDatabase;
                Edition = ticketEdition;
            }
            else
            {
                Database = ticket.Database.Trim();
                Edition = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(ticket.Protocol))
            Protocol = ticket.Protocol.Trim();

        if (!string.IsNullOrWhiteSpace(ticket.Endpoint))
        {
            Endpoint = ticket.Endpoint.Trim();
            EndpointLocked = true;
        }

        NotifyChanged();
    }

    public CamusConnection GetConnection()
    {
        if (_connection is null || _connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Not connected to CamusDB. Open Configure and connect first.");

        return _connection;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        // Only an attempt that presents a secret is counted. The console autoconnects without
        // credentials on every page load, and counting that would let an ordinary visitor lock out
        // the address they share with everyone else behind the same proxy.
        bool credentialed = HasCredentials;

        if (credentialed)
            await AwaitLoginThrottleAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            _builder = new CamusConnectionStringBuilder(BuildConnectionString());
            _connection = new CamusConnection(_builder);
            await _connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            // Authenticate before anything else: on an auth-enabled server even ping needs a token.
            if (!string.IsNullOrEmpty(User) && _password is not null)
                await _connection.LoginAsync(User, _password, cancellationToken).ConfigureAwait(false);

            await using CamusCommand ping = _connection.CreatePingCommand();
            await ping.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _connected = true;
            _lastError = null;
            RequiresAuthentication = false;

            // Cleared here, not at the end of the method: the ping is the point at which the
            // credentials are proven. What follows can still fail for reasons that say nothing about
            // them, and a proven password must not go on paying for earlier wrong ones.
            if (credentialed)
                _throttle.RecordSuccess(ClientKey, User);

            // Configured DB may not exist (ping still succeeds). Prefer a real database.
            await ResolveExistingDatabaseAsync(cancellationToken).ConfigureAwait(false);

            // The ping opens no database, so it accepts an edition that does not exist.
            if (Edition is not null)
                await CheckEditionAsync(_connection, cancellationToken).ConfigureAwait(false);

            await ProbeAdminAccessAsync(cancellationToken).ConfigureAwait(false);
            await ProbeMonitorAccessAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CamusException ex)
        {
            await CleanupConnectionAsync().ConfigureAwait(false);
            _connected = false;
            _lastError = $"{ex.Code}: {Describe(ex, RequiresAccessToken)}";
            RequiresAuthentication = ex.Code == AuthFailedCode;

            if (credentialed && ex.Code is AuthFailedCode or LoginRateLimitedCode)
                RecordLoginFailure(ex.Code);

            throw new CamusException(ex.Code, Describe(ex, RequiresAccessToken));
        }
        catch (Exception ex)
        {
            await CleanupConnectionAsync().ConfigureAwait(false);
            _connected = false;
            _lastError = ex.Message;
            RequiresAuthentication = false;
            throw;
        }
        finally
        {
            NotifyChanged();
        }
    }

    /// <summary>
    /// Pays whatever this client owes for its earlier failures before the attempt is made, and
    /// refuses outright once it has spent its allowance.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client is inside a lockout.</exception>
    private async Task AwaitLoginThrottleAsync(CancellationToken cancellationToken)
    {
        LoginAttemptThrottle.ThrottleDecision decision = _throttle.Check(ClientKey, User);

        if (!decision.Allowed)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds));

            _logger.LogWarning(
                "Refused a sign-in attempt from {ClientKey} for user '{User}': too many failures{Scope}. "
                + "Blocked for another {Seconds}s.",
                ClientKey, User, decision.AddressWide ? " across user names from this address" : "", seconds);

            // The address-wide counter is shared with everyone behind the same NAT or proxy, so its
            // refusal says whose failures it counts. Without that, a person who typed nothing wrong
            // cannot tell another user's guessing from their own mistake.
            string message = decision.AddressWide
                ? $"Sign-in from this network address is paused for {seconds} seconds after many failed "
                    + "attempts for different user names. Somebody else on the same network or proxy can "
                    + "cause this."
                : $"Too many failed sign-in attempts from this address. Try again in {seconds} seconds.";

            _lastError = message;
            NotifyChanged();

            throw new InvalidOperationException(message);
        }

        // The wait is served here rather than after the failure so that a caller which abandons the
        // circuit mid-wait still pays for its next attempt.
        if (decision.Delay > TimeSpan.Zero)
            await Task.Delay(decision.Delay, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts one failure and writes it to the log. The log line is the only durable record of a
    /// guessing run — <see cref="LastError"/> lives in one circuit's memory and is gone with it.
    /// </summary>
    private void RecordLoginFailure(string code)
    {
        _throttle.RecordFailure(ClientKey, User);

        _logger.LogWarning(
            "Failed CamusDB sign-in from {ClientKey} for user '{User}' at {Endpoint} ({Code}).",
            ClientKey, string.IsNullOrEmpty(User) ? "(token)" : User, Endpoint, code);
    }

    /// <summary>
    /// Credentials are deliberately absent here — see the type remarks. A supplied
    /// <c>AccessToken</c> has no other way in, so it is validated rather than escaped.
    /// </summary>
    private string BuildConnectionString()
    {
        string connectionString =
            $"Endpoint={Endpoint};Database={ConnectionDatabase};Timeout={TimeoutSeconds};Protocol={Protocol}";

        if (!string.IsNullOrEmpty(_accessToken))
            connectionString += $";AccessToken={_accessToken}";

        if (TokenLifetimeSeconds > 0)
            connectionString += $";TokenLifetime={TokenLifetimeSeconds}";

        if (!string.IsNullOrEmpty(BackupEndpoint))
            connectionString += $";BackupEndpoint={BackupEndpoint}";

        if (BackupTimeoutSeconds > 0)
            connectionString += $";BackupTimeout={BackupTimeoutSeconds}";

        if (AllowInsecureCredentials)
            connectionString += ";AllowInsecureCredentials=true";

        return connectionString;
    }

    /// <summary>
    /// Turns the driver's authentication codes into something a console user can act on. Everything
    /// else keeps the driver's own wording. The code is not included — callers that show it separately
    /// would otherwise repeat it.
    /// </summary>
    /// <param name="ex">The driver's exception.</param>
    /// <param name="tokenOnly">
    /// Whether this console refuses user/password sign-in. It changes only the wording, and it has to:
    /// telling somebody to sign in, on a console with no field to sign in with, sends them looking for
    /// a password box that does not exist.
    /// </param>
    public static string Describe(CamusException ex, bool tokenOnly = false) => ex.Code switch
    {
        AuthFailedCode when tokenOnly =>
            "Authentication failed. The access token was missing, rejected, or has expired — open "
            + "Configure and supply a current one.",
        AuthFailedCode =>
            "Authentication failed. The server rejected the credentials, or has authentication enabled "
            + "and this session sent none — open Configure and sign in.",
        // Two different refusals share this code. A table-grant miss is fixed with GRANT; a
        // superuser-only surface is not, and offering GRANT there sends the operator down a dead end.
        PrivilegeDeniedCode when ex.Message.Contains("superuser", StringComparison.OrdinalIgnoreCase) =>
            $"Insufficient privilege: {Sentence(ex.Message)} No per-database grant covers this — it "
            + "needs a superuser account.",
        PrivilegeDeniedCode =>
            $"Insufficient privilege: {ex.Message}. Every table a statement touches needs the privilege; "
            + "grant it with GRANT … ON database.table TO user.",
        LoginRateLimitedCode =>
            "The server refused the login: too many attempts for that account, or too many logins at "
            + "once. Wait a minute and try again.",
        // Two different refusals share this code: the driver's own check, raised before anything is
        // sent, and the server's. Pointing only at the server flag leaves the driver one unexplained.
        TlsRequiredCode =>
            "Credentials were refused over a plaintext connection. Use an https:// endpoint. If the path "
            + "to the server is protected some other way, set CamusDB__AllowInsecureCredentials=true for "
            + "the console, and start the server with --require-tls-when-auth-enabled false.",
        BackupNotConfiguredCode =>
            "Backups are not configured on this node. Set kahuna.backup_dir in the server's config.yml "
            + "and restart it; until then the whole backup surface is unavailable.",
        BackupChainInvalidCode =>
            $"The backup chain could not be assembled: {ex.Message}. It does not start at a full backup, "
            + "or has a gap, a broken parent link, or a cycle — this backup would not restore.",
        BackupNeedsFullBackupCode =>
            "That parent has aged past the retention floor, so a contiguous incremental is impossible. "
            + "Take a full backup instead.",
        BackupParentMissingCode =>
            "The parent backup named by this request is no longer in the catalog.",
        BackupCorruptArtifactCode =>
            $"A backup artifact is missing, truncated, or fails its recorded digest: {ex.Message}.",
        BackupNotCoordinatorCode =>
            "A coordinated backup must be taken on the coordinator node. Point the backup endpoint at "
            + "the current coordinator and retry.",
        _ => ex.Message,
    };

    /// <summary>
    /// Ends a server message with a period so console prose can continue after it. Server messages are
    /// inconsistent about trailing punctuation, and the two run together without this.
    /// </summary>
    private static string Sentence(string message)
    {
        string trimmed = message.TrimEnd();

        return trimmed.Length == 0 || trimmed[^1] is '.' or '!' or '?' or ':' ? trimmed : trimmed + ".";
    }

    /// <summary>
    /// If the configured database is missing, switch to the first name from SHOW DATABASES.
    /// </summary>
    private async Task ResolveExistingDatabaseAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
            return;

        await using CamusCommand command = _connection.CreateCamusCommand("SHOW DATABASES");
        await using CamusDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        List<string> names = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.FieldCount == 0)
                continue;
            object value = reader.GetValue(0);
            if (value is DBNull)
                continue;
            string name = Convert.ToString(value) ?? "";
            if (name.Length > 0)
                names.Add(name);
        }

        if (names.Count == 0)
            return;

        if (names.Any(n => string.Equals(n, Database, StringComparison.OrdinalIgnoreCase)))
            return;

        // An alias that a rename kept is not in SHOW DATABASES, but it reaches the renamed database.
        if (await IsDatabaseAliasAsync(_connection, Database, cancellationToken).ConfigureAwait(false))
            return;

        string fallback = names[0];
        Edition = null;
        _connection.ChangeDatabase(fallback);
        Database = fallback;
    }

    /// <summary>
    /// True when <paramref name="name"/> is an alias in <c>SHOW DATABASE ALIASES</c>. A server older
    /// than aliases refuses the statement, and then the name is not an alias.
    /// </summary>
    private static async Task<bool> IsDatabaseAliasAsync(CamusConnection connection, string name, CancellationToken cancellationToken)
    {
        try
        {
            await using CamusCommand command = connection.CreateCamusCommand("SHOW DATABASE ALIASES");
            await using CamusDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.FieldCount > 0
                    && string.Equals(Convert.ToString(reader.GetValue(0)), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (CamusException)
        {
        }

        return false;
    }

    /// <summary>
    /// Runs <c>SELECT 1</c> in the session database and edition. The server answers <c>CADB0853</c> for
    /// an edition that does not exist or that a completion or a rollback removed, and <c>CADB0858</c>
    /// for a previous edition that the deadline closed. The ping opens no database, so it does not see
    /// these errors.
    /// </summary>
    private static async Task CheckEditionAsync(CamusConnection connection, CancellationToken cancellationToken)
    {
        await using CamusCommand check = connection.CreateCamusCommand("SELECT 1");
        await using CamusDataReader reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
        }
    }

    /// <summary>
    /// Decides whether this session may reach the administration statements. Never throws: a session
    /// that cannot run them is a normal state, not a failed connection.
    /// </summary>
    private async Task ProbeAdminAccessAsync(CancellationToken cancellationToken)
    {
        HasAdminAccess = false;
        HasMonitorAccess = false;
        AdminAccessProbed = false;
        IsSuperuser = null;

        if (_connection is null)
            return;

        try
        {
            await using CamusCommand command = _connection.CreateCamusCommand(SuperuserProbeSql);
            await using CamusDataReader reader =
                await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
            {
                object value = reader.GetValue(0);

                // NULL means authentication is disabled, and then every caller may run these
                // statements — so "no identity" is access, not the absence of it.
                IsSuperuser = value is DBNull ? null : Convert.ToBoolean(value);
                HasAdminAccess = IsSuperuser ?? true;
                AdminAccessProbed = true;
                return;
            }
        }
        catch (CamusException ex) when (ex.Code == PrivilegeDeniedCode)
        {
            // Not expected — the function needs no privilege — but a refusal is still a definitive no.
            AdminAccessProbed = true;
            IsSuperuser = false;
            return;
        }
        catch
        {
            // Most likely a server that predates is_superuser(); fall through and infer it instead.
        }

        await ProbeAdminAccessLegacyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Decides whether this session may read the node stats. Runs after
    /// <see cref="ProbeAdminAccessAsync"/>, and never throws.
    /// </summary>
    private async Task ProbeMonitorAccessAsync(CancellationToken cancellationToken)
    {
        if (HasAdminAccess)
        {
            HasMonitorAccess = true;
            return;
        }

        // No verdict on the superuser question: the views are offered anyway (see
        // ShowAdministration), and the Node tab reports what the server says.
        if (_connection is null || !AdminAccessProbed)
            return;

        try
        {
            await _connection.GetNodeStatsAsync(cancellationToken).ConfigureAwait(false);
            HasMonitorAccess = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CADB0517 is the definitive no. Any other failure (a server older than the call, a
            // transport fault) also leaves the tab hidden, because this account is not a superuser
            // and no other privilege opens anything on the page.
            HasMonitorAccess = false;
        }
    }

    private async Task ProbeAdminAccessLegacyAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
            return;

        try
        {
            await using CamusCommand command = _connection.CreateCamusCommand(AdminProbeFallbackSql);
            await using CamusDataReader reader =
                await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // The pattern matches nothing by construction; draining is just protocol hygiene.
            }

            HasAdminAccess = true;
            AdminAccessProbed = true;
        }
        catch (CamusException ex) when (ex.Code == PrivilegeDeniedCode)
        {
            // A definitive "not a superuser".
            AdminAccessProbed = true;
            IsSuperuser = false;
        }
        catch
        {
            // Says nothing about privilege — leave the verdict open.
        }
    }

    public async Task ConfigureAndConnectAsync(
        string endpoint,
        string database,
        string protocol,
        int timeoutSeconds,
        int maxRows,
        string? user = null,
        string? password = null,
        string? accessToken = null,
        string? backupEndpoint = null,
        CancellationToken cancellationToken = default)
    {
        string? token = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();
        if (token is not null && token.Contains(';', StringComparison.Ordinal))
            throw new ArgumentException("An access token cannot contain ';'.", nameof(accessToken));

        // The dialog hides the user and password fields under this flag, but the dialog is not the
        // boundary — this method is. Refusing here is what keeps a password out of the console for
        // any caller, and turns a stale prefill into a visible error instead of a silent sign-in.
        if (RequiresAccessToken && (!string.IsNullOrWhiteSpace(user) || !string.IsNullOrEmpty(password)))
        {
            throw new InvalidOperationException(
                "This console accepts an access token only (CamusDB:RequireAccessToken). "
                + "User and password sign-in is disabled.");
        }

        ConnectionTarget target = ParseTarget(endpoint, database, protocol, backupEndpoint);

        if (EndpointLocked
            && (!string.Equals(target.Endpoint, Endpoint, StringComparison.Ordinal)
                || !string.Equals(target.Protocol, Protocol, StringComparison.Ordinal)
                || !string.Equals(target.BackupEndpoint, BackupEndpoint, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The endpoint is locked by server configuration (CamusDB:LockEndpoint) and cannot be changed.");
        }

        BackupEndpoint = target.BackupEndpoint;
        Endpoint = target.Endpoint;
        Database = target.Database;
        Edition = target.Edition;
        Protocol = target.Protocol;
        TimeoutSeconds = ClampTimeout(timeoutSeconds);
        MaxRows = ClampMaxRows(maxRows);

        // A supplied token wins over a user/password pair — the driver treats them as exclusive.
        _accessToken = token;
        User = token is null ? (user ?? "").Trim() : "";
        _password = token is null && !string.IsNullOrEmpty(User) ? password ?? "" : null;

        await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The part of a connection that names a server and a database, after the checks of <see cref="ParseTarget"/>.</summary>
    private readonly record struct ConnectionTarget(
        string Endpoint, string Database, string? Edition, string Protocol, string BackupEndpoint);

    /// <summary>
    /// Runs the checks that <see cref="ConfigureAndConnectAsync"/> runs on these values, and opens
    /// nothing. A saved connection goes through it before it is stored, so the list does not keep a
    /// connection that this console would refuse.
    /// </summary>
    /// <exception cref="ArgumentException">A value is malformed, or an endpoint is not on the allowlist.</exception>
    public void CheckTarget(string endpoint, string database, string protocol, string? backupEndpoint) =>
        _ = ParseTarget(endpoint, database, protocol, backupEndpoint);

    private ConnectionTarget ParseTarget(string endpoint, string database, string protocol, string? backupEndpoint)
    {
        string newEndpoint = endpoint.Trim();
        string newProtocol = NormalizeProtocol(protocol);
        string newDatabase = database.Trim();

        // The protocol reaches the connection string like the endpoint does, so it is held to a
        // whitelist rather than a ';' check: two values are valid, and anything else is an attempt to
        // append keys the checks below never saw.
        if (newProtocol is not ("rest" or "grpc"))
            throw new ArgumentException("Protocol must be 'rest' or 'grpc'.", nameof(protocol));

        // The endpoint reaches the driver via a ';'-separated connection string, and the server —
        // not the visitor's browser — opens it. Validate the shape, and honour the deployment lock.
        if (!Uri.TryCreate(newEndpoint, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Endpoint must be an absolute http:// or https:// URL.", nameof(endpoint));
        }

        if (newEndpoint.Contains(';', StringComparison.Ordinal))
            throw new ArgumentException("Endpoint cannot contain ';'.", nameof(endpoint));

        // The allowlist governs this path too, not only a vendor launch payload. A shape check says
        // the string is a URL; it does not say the console is willing to open it, and the console —
        // not the visitor's browser — is what opens it.
        if (!IsEndpointAllowed(newEndpoint, uri, _configuredEndpoint))
        {
            throw new ArgumentException(
                "That endpoint is not in this console's allowed endpoint list "
                + "(ConsoleLaunch:AllowedEndpoints).", nameof(endpoint));
        }

        if (newDatabase.Contains(';', StringComparison.Ordinal))
            throw new ArgumentException("A database name cannot contain ';'.", nameof(database));

        (string newDatabaseName, string? newEdition) = newDatabase.Length == 0
            ? ("", null)
            : SplitDatabaseName(newDatabase, nameof(database));

        // The backup endpoint is a second URL the server opens on the visitor's behalf, so it gets the
        // same shape check and the same deployment lock as the main endpoint.
        string newBackupEndpoint = (backupEndpoint ?? "").Trim();
        if (newBackupEndpoint.Length > 0)
        {
            if (!Uri.TryCreate(newBackupEndpoint, UriKind.Absolute, out Uri? backupUri)
                || (backupUri.Scheme != Uri.UriSchemeHttp && backupUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException(
                    "The backup endpoint must be an absolute http:// or https:// URL.", nameof(backupEndpoint));
            }

            if (newBackupEndpoint.Contains(';', StringComparison.Ordinal))
                throw new ArgumentException("A backup endpoint cannot contain ';'.", nameof(backupEndpoint));

            if (!IsEndpointAllowed(newBackupEndpoint, backupUri, _configuredBackupEndpoint))
            {
                throw new ArgumentException(
                    "That backup endpoint is not in this console's allowed endpoint list "
                    + "(ConsoleLaunch:AllowedEndpoints).", nameof(backupEndpoint));
            }
        }

        return new ConnectionTarget(newEndpoint, newDatabaseName, newEdition, newProtocol, newBackupEndpoint);
    }

    /// <summary>
    /// Whether the console may open this URL. The deployment's own configured value always passes;
    /// anything else has to be on the allowlist, which permits everything while it is empty.
    /// </summary>
    /// <param name="raw">The URL as typed, compared against the configured value.</param>
    /// <param name="parsed">The same URL parsed, which is what the allowlist matches on.</param>
    /// <param name="configured">The value this deployment was started with, or empty.</param>
    private bool IsEndpointAllowed(string raw, Uri parsed, string configured) =>
        (configured.Length > 0 && string.Equals(raw, configured, StringComparison.OrdinalIgnoreCase))
        || _allowList.IsAllowed(parsed);

    /// <summary>
    /// Lower case, so the lock comparison in <see cref="ConfigureAndConnectAsync"/> does not tell a
    /// configured <c>REST</c> from the dialog's <c>rest</c>.
    /// </summary>
    private static string NormalizeProtocol(string? protocol) =>
        string.IsNullOrWhiteSpace(protocol) ? "rest" : protocol.Trim().ToLowerInvariant();

    // The dialog enforces the same ranges, but the dialog is not the boundary.
    private static int ClampTimeout(int seconds) => seconds > 0 ? Math.Min(seconds, MaxTimeoutSeconds) : 30;

    private static int ClampMaxRows(int rows) => rows > 0 ? Math.Min(rows, MaxRowsLimit) : 1000;

    /// <summary>
    /// Revokes the session's token server-side, forgets the credentials, and drops the connection.
    /// A token supplied verbatim is only forgotten, not revoked — the console does not own it, and
    /// another process may still be using it.
    /// </summary>
    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        // Before the revoke: the rollback needs the token.
        await DiscardTransactionAsync().ConfigureAwait(false);

        await RevokeTokenAsync(cancellationToken).ConfigureAwait(false);

        User = "";
        _password = null;
        _accessToken = null;

        await CleanupConnectionAsync().ConfigureAwait(false);
    }

    private async Task RevokeTokenAsync(CancellationToken cancellationToken)
    {
        if (UsesSuppliedToken || _connection is null || _connection.AccessToken is null)
            return;

        try
        {
            await _connection.LogoutAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The token expires on its own; a failed revoke must not block signing out.
        }
    }

    /// <param name="databaseName">
    /// A database name, or <c>database@edition</c>. A plain name of another database clears the edition,
    /// and a plain name of the session database keeps it.
    /// </param>
    /// <param name="notify">
    /// When false, updates the active database without raising <see cref="Changed"/>
    /// (used while loading schema so the tree is not rebuilt mid-expand).
    /// </param>
    /// <param name="keepEdition">
    /// True when <paramref name="databaseName"/> is the session database under another name, such as
    /// the current name of a database that the session reached by an alias. The edition then stays.
    /// </param>
    public async Task ChangeDatabaseAsync(
        string databaseName,
        bool notify = true,
        CancellationToken cancellationToken = default,
        bool keepEdition = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        string trimmed = databaseName.Trim();
        if (trimmed.Contains(';', StringComparison.Ordinal))
            throw new ArgumentException("A database name cannot contain ';'.", nameof(databaseName));

        (string name, string? edition) = SplitDatabaseName(trimmed, nameof(databaseName));
        bool sameDatabase = string.Equals(Database, name, StringComparison.OrdinalIgnoreCase);

        // An edition belongs to its database, so a plain name of another database selects no edition.
        if (edition is null && (sameDatabase || keepEdition))
            edition = Edition;

        if (!IsConnected)
        {
            Database = name;
            Edition = edition;
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(Database, name, StringComparison.Ordinal)
            && string.Equals(Edition, edition, StringComparison.OrdinalIgnoreCase))
            return;

        // The transaction reads its database from the connection at each statement and at its commit.
        // After a switch, its statements and its commit would go to the other database.
        if (_transaction is not null)
        {
            if (sameDatabase && string.Equals(Edition, edition, StringComparison.OrdinalIgnoreCase))
                return;

            throw new InvalidOperationException(
                $"A transaction is open in database '{TransactionDatabase}'. Commit it or roll it back before you switch to database '{trimmed}'.");
        }

        await SwitchDatabaseAsync(name, edition, notify, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Selects a schema edition of the session database, or no edition when <paramref name="edition"/>
    /// is null. The statements of the session then name <c>database@edition</c>. The server checks the
    /// edition, and the session keeps its edition when the check fails.
    /// </summary>
    /// <exception cref="InvalidOperationException">The session is not connected, or a transaction is open.</exception>
    public async Task ChangeEditionAsync(string? edition, CancellationToken cancellationToken = default)
    {
        string? target = string.IsNullOrWhiteSpace(edition) ? null : edition.Trim();
        if (target is not null && !SqlBuilder.IsValidEditionName(target))
            throw new ArgumentException("An edition name has ASCII letters, digits and _ only.", nameof(edition));

        if (string.Equals(Edition, target, StringComparison.OrdinalIgnoreCase))
            return;

        if (!IsConnected)
            throw new InvalidOperationException("Connect first, then select an edition.");

        // A transaction belongs to the edition of its first statement.
        if (_transaction is not null)
            throw new InvalidOperationException(
                $"A transaction is open in database '{TransactionDatabase}'. Commit it or roll it back before you select another edition.");

        await SwitchDatabaseAsync(Database, target, notify: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Points the connection at <paramref name="database"/> and <paramref name="edition"/>, and checks
    /// that the server answers for them. When the check fails, the session goes back to the database and
    /// edition that it had, so a bad edition does not leave it on a name that each statement refuses.
    /// </summary>
    private async Task SwitchDatabaseAsync(string database, string? edition, bool notify, CancellationToken cancellationToken)
    {
        string previousDatabase = Database;
        string? previousEdition = Edition;
        CamusConnection connection = GetConnection();

        Database = database;
        Edition = edition;
        connection.ChangeDatabase(ConnectionDatabase);

        try
        {
            await using (CamusCommand ping = connection.CreatePingCommand())
                await ping.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (Edition is not null)
                await CheckEditionAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (CamusException) when (Edition is not null)
        {
            Database = previousDatabase;
            Edition = previousEdition;
            connection.ChangeDatabase(ConnectionDatabase);
            throw;
        }

        if (notify)
            NotifyChanged();
    }

    public Task DisconnectAsync()
    {
        return CleanupConnectionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        // A transaction left open keeps its locks until the server's idle timeout ends it. The rollback
        // goes first, because it needs the token that the revoke below ends.
        await DiscardTransactionAsync().ConfigureAwait(false);

        // Best effort on circuit teardown: a token left alive is valid until the server expires it.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
        try
        {
            await RevokeTokenAsync(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Nothing left to do while the circuit is going away.
        }

        await CleanupConnectionAsync().ConfigureAwait(false);
    }

    private async Task CleanupConnectionAsync()
    {
        // A new connection cannot finish the transaction of this one.
        await DiscardTransactionAsync().ConfigureAwait(false);

        lock (_gate)
        {
            if (_connection is not null)
            {
                try
                {
                    _connection.Close();
                    _connection.Dispose();
                }
                catch
                {
                    // ignore dispose races on circuit teardown
                }

                _connection = null;
                _builder = null;
            }

            _connected = false;

            // The verdict belongs to the connection that was probed, not to the console.
            HasAdminAccess = false;
            HasMonitorAccess = false;
            AdminAccessProbed = false;
            IsSuperuser = null;
        }

        NotifyChanged();
    }

    private void NotifyChanged() => Changed?.Invoke();
}
