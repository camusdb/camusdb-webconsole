using System.Globalization;
using CamusDB.Client;
using CamusDB.WebConsole.Models;

namespace CamusDB.WebConsole.Services;

/// <summary>
/// Runs the node-local administration statements — <c>SHOW ENGINE STATS</c>, <c>SHOW VARIABLES</c>,
/// <c>SHOW STATEMENT STATS</c> and <c>SHOW INDEX USAGE</c> — and shapes their rows for the
/// administration views.
///
/// <para>All of them answer for <em>the node that served them</em> and never forward to the leader, so these
/// views describe the node behind <see cref="CamusSessionService.Endpoint"/> and no other. Comparing a
/// cluster means pointing the console at each node in turn.</para>
///
/// <para>It also reads the node stats call (<see cref="LoadNodeStatsAsync"/>), which is not a statement
/// and which an account with the MONITOR privilege may also make.</para>
///
/// <para>All the statements require a superuser when the server has authentication enabled — no per-database grant
/// scopes down Raft topology or a node's whole security posture — and a non-superuser gets
/// <see cref="CamusSessionService.PrivilegeDeniedCode"/>.</para>
///
/// <para>The exception is the Activity tab (<see cref="LoadActivityAsync"/>, <see cref="KillTransactionAsync"/>
/// and <see cref="CancelQueryAsync"/>). Any user can run its statements. The server shows a user who is
/// not a superuser only the rows of that user, and lets that user end only those. Its cluster form asks
/// every node.</para>
/// </summary>
public sealed class AdminService
{
    private const string EngineStatsStatement = "SHOW ENGINE STATS";
    private const string VariablesStatement = "SHOW VARIABLES";
    private const string StatementStatsStatement = "SHOW STATEMENT STATS";
    private const string IndexUsageStatement = "SHOW INDEX USAGE";

    /// <summary>Shown next to the pattern box, and used as the rejection message.</summary>
    public const string PatternHelp =
        "LIKE pattern: % matches any run of characters, _ exactly one. Matching is case-sensitive and "
        + "names are lowercase, so 'TTL_%' matches nothing.";

    private const string InvalidPatternMessage =
        "A pattern may only contain letters, digits, and _ % . - , = : / and spaces.";

    private readonly CamusSessionService _session;

    public AdminService(CamusSessionService session)
    {
        _session = session;
    }

    public async Task<EngineStatsSnapshot> LoadEngineStatsAsync(
        string? pattern,
        CancellationToken cancellationToken = default)
    {
        List<EngineStatRow> rows = [];

        await ReadAsync(
            BuildStatement(EngineStatsStatement, pattern),
            (reader, ordinals) => rows.Add(new EngineStatRow
            {
                Node = ReadString(reader, ordinals, "node") ?? "",
                Source = ReadString(reader, ordinals, "source") ?? "",
                Metric = ReadString(reader, ordinals, "metric") ?? "",
                Tags = ReadString(reader, ordinals, "tags") ?? "",
                Kind = ReadString(reader, ordinals, "kind") ?? "",
                Count = ReadDouble(reader, ordinals, "count"),
                Total = ReadDouble(reader, ordinals, "total"),
                Min = ReadDouble(reader, ordinals, "min"),
                Max = ReadDouble(reader, ordinals, "max"),
                Last = ReadDouble(reader, ordinals, "last"),
            }),
            cancellationToken).ConfigureAwait(false);

        return new EngineStatsSnapshot { TakenAtUtc = DateTime.UtcNow, Rows = rows };
    }

    public async Task<IReadOnlyList<VariableRow>> LoadVariablesAsync(
        string? pattern,
        CancellationToken cancellationToken = default)
    {
        List<VariableRow> rows = [];

        await ReadAsync(
            BuildStatement(VariablesStatement, pattern),
            (reader, ordinals) =>
            {
                string name = ReadString(reader, ordinals, "variable") ?? "";
                if (name.Length == 0)
                    return;

                rows.Add(new VariableRow
                {
                    Variable = name,
                    Value = ReadString(reader, ordinals, "value"),
                    Type = ReadString(reader, ordinals, "type") ?? "",
                    Default = ReadString(reader, ordinals, "default"),
                    SourceLayer = ReadString(reader, ordinals, "source") ?? "",
                });
            },
            cancellationToken).ConfigureAwait(false);

        return rows;
    }

    /// <summary>
    /// Reads every statement shape this node recorded, in every database. The panel filters the rows
    /// itself: the server's LIKE matches the SQL text case-sensitively, and SQL text holds the quotes and
    /// punctuation that <see cref="IsValidPattern"/> refuses.
    /// </summary>
    public async Task<StatementStatsSnapshot> LoadStatementStatsAsync(CancellationToken cancellationToken = default)
    {
        List<StatementStatRow> rows = [];

        await ReadAsync(
            StatementStatsStatement,
            (reader, ordinals) => rows.Add(new StatementStatRow
            {
                Node = ReadString(reader, ordinals, "node") ?? "",
                Database = ReadString(reader, ordinals, "database") ?? "",
                ShapeId = ReadString(reader, ordinals, "shape_id") ?? "",
                Kind = ReadString(reader, ordinals, "kind") ?? "",
                SampleSql = ReadString(reader, ordinals, "sample_sql") ?? "",
                Calls = ReadLong(reader, ordinals, "calls"),
                Errors = ReadLong(reader, ordinals, "errors"),
                TotalMs = ReadDouble(reader, ordinals, "total_ms") ?? 0,
                SumSqMs = ReadDouble(reader, ordinals, "sum_sq_ms") ?? 0,
                MinMs = ReadDouble(reader, ordinals, "min_ms") ?? 0,
                MaxMs = ReadDouble(reader, ordinals, "max_ms") ?? 0,
                RowsRead = ReadLong(reader, ordinals, "rows_read"),
                RowsReturned = ReadLong(reader, ordinals, "rows_returned"),
                FullScans = ReadLong(reader, ordinals, "full_scans"),
                Spills = ReadLong(reader, ordinals, "spills"),
                Retries = ReadLong(reader, ordinals, "retries"),
                PlanChanges = ReadLong(reader, ordinals, "plan_changes"),
                LastSeenAt = ReadString(reader, ordinals, "last_seen_at"),
            }),
            cancellationToken).ConfigureAwait(false);

        return new StatementStatsSnapshot { TakenAtUtc = DateTime.UtcNow, Rows = rows };
    }

    /// <summary>
    /// Reads the use of every readable index in the session's current database. The server answers
    /// for the context database only, so the caller switches the session to the database it wants.
    /// </summary>
    public async Task<IndexUsageSnapshot> LoadIndexUsageAsync(CancellationToken cancellationToken = default)
    {
        string database = _session.Database;
        List<IndexUsageRow> rows = [];

        await ReadAsync(
            IndexUsageStatement,
            (reader, ordinals) => rows.Add(new IndexUsageRow
            {
                Node = ReadString(reader, ordinals, "node") ?? "",
                Database = ReadString(reader, ordinals, "database") ?? database,
                Table = ReadString(reader, ordinals, "table") ?? "",
                Index = ReadString(reader, ordinals, "index") ?? "",
                Unique = ReadValue(reader, ordinals, "unique") is true,
                Reads = ReadLong(reader, ordinals, "reads"),
                ConstraintReads = ReadLong(reader, ordinals, "constraint_reads"),
                EntriesRead = ReadLong(reader, ordinals, "entries_read"),
                Writes = ReadLong(reader, ordinals, "writes"),
                LastReadAt = ReadString(reader, ordinals, "last_read_at"),
                TrackedSince = ReadString(reader, ordinals, "tracked_since"),
            }),
            cancellationToken).ConfigureAwait(false);

        return new IndexUsageSnapshot { TakenAtUtc = DateTime.UtcNow, Database = database, Rows = rows };
    }

    /// <summary>
    /// Reads the open transactions and the running statements, of this node or of the cluster. Any
    /// user can run the two statements. The server shows a user who is not a superuser only the rows
    /// of that user. The panel's own <c>SHOW QUERIES</c> is not in the result.
    /// </summary>
    /// <param name="cluster">True for <c>SHOW CLUSTER …</c>, which asks every node.</param>
    public async Task<ActivitySnapshot> LoadActivityAsync(bool cluster, CancellationToken cancellationToken = default)
    {
        string scope = cluster ? "SHOW CLUSTER" : "SHOW";
        List<ActivityTransactionRow> transactions = [];
        List<ActivityStatementRow> statements = [];
        List<ActivityNodeError> errors = [];

        await ReadAsync(
            $"{scope} TRANSACTIONS",
            (reader, ordinals) =>
            {
                string node = ReadString(reader, ordinals, "node") ?? "";
                if (ReadString(reader, ordinals, "error") is { } error)
                {
                    errors.Add(new ActivityNodeError(node, error));
                    return;
                }

                transactions.Add(new ActivityTransactionRow
                {
                    TransactionId = ReadString(reader, ordinals, "transaction_id") ?? "",
                    Node = node,
                    Database = ReadString(reader, ordinals, "database_name"),
                    UserName = ReadString(reader, ordinals, "user_name"),
                    ClientAddress = ReadString(reader, ordinals, "client_address"),
                    Transport = ReadString(reader, ordinals, "transport"),
                    Isolation = ReadString(reader, ordinals, "isolation"),
                    Locking = ReadString(reader, ordinals, "locking"),
                    Mode = ReadString(reader, ordinals, "mode"),
                    StartedAt = ReadString(reader, ordinals, "started_at"),
                    AgeMs = ReadDouble(reader, ordinals, "age_ms") ?? 0,
                    IdleMs = ReadDouble(reader, ordinals, "idle_ms") ?? 0,
                    State = ReadString(reader, ordinals, "state") ?? "",
                    QueryId = ReadString(reader, ordinals, "query_id"),
                    LastSql = ReadString(reader, ordinals, "last_sql"),
                    ModifiedKeys = ReadLong(reader, ordinals, "modified_keys"),
                    HoldsDdlLock = ReadValue(reader, ordinals, "holds_ddl_lock") is true,
                });
            },
            cancellationToken).ConfigureAwait(false);

        // The server lists the statement that asks too. A comment that only this reading holds marks
        // it, and the server keeps the comment in the sql column, so the panel can leave the row out.
        string marker = $"/* console activity {Guid.NewGuid():N} */";
        string queriesSql = $"{scope} QUERIES {marker}";

        await ReadAsync(
            queriesSql,
            (reader, ordinals) =>
            {
                string node = ReadString(reader, ordinals, "node") ?? "";
                if (ReadString(reader, ordinals, "error") is { } error)
                {
                    errors.Add(new ActivityNodeError(node, error));
                    return;
                }

                string sql = ReadString(reader, ordinals, "sql") ?? "";
                if (sql.Contains(marker, StringComparison.Ordinal))
                    return;

                statements.Add(new ActivityStatementRow
                {
                    QueryId = ReadString(reader, ordinals, "query_id") ?? "",
                    Node = node,
                    ClientAddress = ReadString(reader, ordinals, "client_address"),
                    Transport = ReadString(reader, ordinals, "transport"),
                    UserName = ReadString(reader, ordinals, "user_name"),
                    Database = ReadString(reader, ordinals, "database_name"),
                    TransactionHandle = ReadString(reader, ordinals, "transaction_id"),
                    Isolation = ReadString(reader, ordinals, "isolation"),
                    Kind = ReadString(reader, ordinals, "kind"),
                    Phase = ReadString(reader, ordinals, "phase"),
                    StartedAt = ReadString(reader, ordinals, "started_at"),
                    ElapsedMs = ReadDouble(reader, ordinals, "elapsed_ms") ?? 0,
                    RowsReturned = ReadLong(reader, ordinals, "rows_returned"),
                    Cancellable = ReadValue(reader, ordinals, "cancellable") is true,
                    CancelRequested = ReadValue(reader, ordinals, "cancel_requested") is true,
                    Sql = sql,
                });
            },
            cancellationToken).ConfigureAwait(false);

        return new ActivitySnapshot
        {
            TakenAtUtc = DateTime.UtcNow,
            Cluster = cluster,
            Transactions = transactions,
            Statements = statements,
            Errors = errors.DistinctBy(e => (e.Node, e.Error)).ToList(),
        };
    }

    /// <summary>
    /// Runs <c>KILL TRANSACTION @id</c>. The id is a bound parameter, so the server never reads it as
    /// SQL. The statement runs outside the session's transaction: the server runs it outside every
    /// transaction.
    /// </summary>
    public Task KillTransactionAsync(string transactionId, CancellationToken cancellationToken = default) =>
        RunWithIdAsync("KILL TRANSACTION @id", transactionId, cancellationToken);

    /// <summary>Runs <c>CANCEL QUERY @id</c>, with the id as a bound parameter. A cancel stops reads only.</summary>
    public Task CancelQueryAsync(string queryId, CancellationToken cancellationToken = default) =>
        RunWithIdAsync("CANCEL QUERY @id", queryId, cancellationToken);

    private async Task RunWithIdAsync(string sql, string id, CancellationToken cancellationToken)
    {
        await using CamusCommand command = _session.GetConnection().CreateCamusCommand(sql);
        command.Parameters.Add("@id", ColumnType.String, id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The endpoints of the session's connection. Each node answers the node stats call for itself
    /// only, so the Node tab asks one of these at a time.
    /// </summary>
    public IReadOnlyList<string> NodeEndpoints => _session.GetConnection().Endpoints;

    /// <summary>
    /// The disk, CPU and memory of the node at <paramref name="endpoint"/>, or of the next node in the
    /// connection's rotation when it is null. This is not a SQL statement: it is the server's
    /// <c>GET /v1/admin/stats</c> call (gRPC <c>GetNodeStats</c>). A superuser may make it, and so may
    /// an account with the MONITOR privilege.
    /// </summary>
    public async Task<CamusNodeStats> LoadNodeStatsAsync(string? endpoint, CancellationToken cancellationToken = default)
    {
        CamusConnection connection = _session.GetConnection();

        return string.IsNullOrEmpty(endpoint)
            ? await connection.GetNodeStatsAsync(cancellationToken).ConfigureAwait(false)
            : await connection.GetNodeStatsAsync(endpoint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The pattern reaches the server inside a SQL string literal, and these statements have no
    /// parameter form, so the console constrains what may go in rather than escaping its way out.
    /// Variable and metric names are lowercase identifiers and tags are <c>k=v</c> pairs, so nothing
    /// legitimate needs a quote or a backslash.
    /// </summary>
    public static bool IsValidPattern(string pattern) =>
        pattern.All(c =>
            char.IsAsciiLetterOrDigit(c) || c is '_' or '%' or '.' or '-' or ',' or '=' or ':' or '/' or ' ');

    private static string BuildStatement(string statement, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return statement;

        string trimmed = pattern.Trim();
        if (!IsValidPattern(trimmed))
            throw new ArgumentException(InvalidPatternMessage, nameof(pattern));

        return $"{statement} LIKE '{trimmed}'";
    }

    private async Task ReadAsync(
        string sql,
        Action<CamusDataReader, Dictionary<string, int>> readRow,
        CancellationToken cancellationToken)
    {
        await using CamusCommand command = _session.GetConnection().CreateCamusCommand(sql);
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
            ordinals[reader.GetName(i)] = i;

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            readRow(reader, ordinals);
    }

    private static object? ReadValue(CamusDataReader reader, Dictionary<string, int> ordinals, string name)
    {
        if (!ordinals.TryGetValue(name, out int ordinal))
            return null;

        object value = reader.GetValue(ordinal);
        return value is DBNull ? null : value;
    }

    private static string? ReadString(CamusDataReader reader, Dictionary<string, int> ordinals, string name) =>
        ReadValue(reader, ordinals, name) is object value
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : null;

    private static long ReadLong(CamusDataReader reader, Dictionary<string, int> ordinals, string name) =>
        ReadValue(reader, ordinals, name) switch
        {
            long l => l,
            int i => i,
            double d when double.IsFinite(d) => (long)d,
            decimal m => (long)m,
            string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
            _ => 0,
        };

    private static double? ReadDouble(CamusDataReader reader, Dictionary<string, int> ordinals, string name)
    {
        object? value = ReadValue(reader, ordinals, name);

        return value switch
        {
            null => null,
            double d => d,
            float f => f,
            long l => l,
            int i => i,
            decimal m => (double)m,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => null,
        };
    }
}
