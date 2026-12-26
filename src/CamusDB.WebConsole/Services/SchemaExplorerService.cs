using CamusDB.Client;
using CamusDB.WebConsole.Models;

namespace CamusDB.WebConsole.Services;

public sealed class SchemaExplorerService(CamusSessionService session)
{
    public async Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        List<object?[]> rows = await QueryAsync("SHOW DATABASES", cancellationToken).ConfigureAwait(false);
        
        return rows
            .Select(r => GetString(r, 0))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Lists the aliases of the databases that the caller can see (<c>SHOW DATABASE ALIASES</c>). A
    /// server older than aliases refuses the statement, so a failure gives an empty list.
    /// </summary>
    public async Task<IReadOnlyList<DatabaseAliasInfo>> ListDatabaseAliasesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using CamusCommand command = session.GetConnection().CreateCamusCommand("SHOW DATABASE ALIASES");
            await using CamusDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
            List<DatabaseAliasInfo> aliases = [];

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string alias = ReadField(reader, ordinals, "alias") ?? "";
                string database = ReadField(reader, ordinals, "database") ?? "";
                if (alias.Length == 0 || database.Length == 0)
                    continue;

                string? deadline = ReadField(reader, ordinals, "deadline");
                aliases.Add(new DatabaseAliasInfo
                {
                    Alias = alias,
                    Database = database,
                    CreatedAt = ReadField(reader, ordinals, "created_at"),
                    // The server writes "never" for an alias with no deadline.
                    Deadline = string.Equals(deadline, "never", StringComparison.OrdinalIgnoreCase) ? null : deadline,
                });
            }

            return aliases.OrderBy(a => a.Alias, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>
    /// Lists the editions of the session database, the newest first (<c>SHOW EDITIONS</c>). The
    /// statement needs <c>SELECT</c> on the database. It works with the database name alone, also
    /// after the deadline closed the previous edition.
    /// </summary>
    public async Task<EditionList> ListEditionsAsync(CancellationToken cancellationToken = default)
    {
        string database = session.Database;
        await using CamusCommand command = session.GetConnection().CreateCamusCommand("SHOW EDITIONS");
        await using CamusDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<EditionInfo> editions = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "name") ?? "";
            if (name.Length == 0)
                continue;

            editions.Add(new EditionInfo
            {
                Number = ReadLong(reader, ordinals, "number"),
                Name = name,
                State = ReadField(reader, ordinals, "state") ?? "",
                Parent = ReadField(reader, ordinals, "parent"),
                CreatedAt = ReadField(reader, ordinals, "created_at"),
                StateChangedAt = ReadField(reader, ordinals, "state_changed_at"),
                Deadline = ReadField(reader, ordinals, "deadline"),
                PreviousRefusedAt = ReadField(reader, ordinals, "previous_refused_at"),
                IsDefault = string.Equals(ReadField(reader, ordinals, "is_default"), "true", StringComparison.OrdinalIgnoreCase),
                LastError = ReadField(reader, ordinals, "last_error"),
                Requests = ReadLong(reader, ordinals, "requests"),
                LastRequestAt = ReadField(reader, ordinals, "last_request_at"),
                UnnamedRequests = ReadLong(reader, ordinals, "unnamed_requests"),
                LastUnnamedRequestAt = ReadField(reader, ordinals, "last_unnamed_request_at"),
                UnansweredNodes = ReadLong(reader, ordinals, "unanswered_nodes"),
            });
        }

        return new EditionList
        {
            Database = database,
            Editions = editions.OrderByDescending(e => e.Number).ToList(),
        };
    }

    /// <summary>Lists the changes of the live migration of an edition (<c>SHOW EDITION 'name'</c>).</summary>
    public async Task<IReadOnlyList<EditionChange>> ListEditionChangesAsync(string edition, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(edition);

        await using CamusCommand command = session.GetConnection().CreateCamusCommand($"SHOW EDITION {SqlBuilder.QuoteString(edition)}");
        await using CamusDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<EditionChange> changes = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            changes.Add(new EditionChange
            {
                Kind = ReadField(reader, ordinals, "kind") ?? "",
                Object = ReadField(reader, ordinals, "object"),
                Name = ReadField(reader, ordinals, "name"),
                PreviousName = ReadField(reader, ordinals, "previous_name"),
                Detail = ReadField(reader, ordinals, "detail"),
                OnRollback = ReadField(reader, ordinals, "on_rollback"),
            });
        }

        return changes;
    }

    public async Task<IReadOnlyList<string>> ListTablesAsync(CancellationToken cancellationToken = default)
    {
        List<object?[]> rows = await QueryAsync("SHOW TABLES", cancellationToken).ConfigureAwait(false);
        
        return rows
            .Select(r => GetString(r, 0))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<ColumnSchemaInfo>> ListColumnsAsync(
        string table,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string sql = $"SHOW COLUMNS FROM {SqlBuilder.QuoteIdent(table)}";

        await using CamusCommand command = session.GetConnection().CreateCamusCommand(sql);
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<ColumnSchemaInfo> columns = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "Field", "Column", "column", "name", "tables") ?? "";
            if (name.Length == 0 && reader.FieldCount > 0)
                name = Convert.ToString(reader.GetValue(0)) ?? "";
            if (name.Length == 0)
                continue;

            string? type = ReadField(reader, ordinals, "Type", "type", "DataType");
            string? nullable = ReadField(reader, ordinals, "Null", "Nullable", "nullable");
            string? defaultValue = ReadField(reader, ordinals, "Default", "default");
            string? key = ReadField(reader, ordinals, "Key", "key");

            columns.Add(new ColumnSchemaInfo
            {
                Name = name,
                Type = type,
                Nullable = nullable,
                Default = defaultValue,
                IsPrimaryKey = string.Equals(key, "PRI", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "PRIMARY", StringComparison.OrdinalIgnoreCase)
                    || (key?.Contains("PRIMARY", StringComparison.OrdinalIgnoreCase) ?? false),
            });
        }

        return columns;
    }

    /// <summary>
    /// Reads the table's DDL. SHOW CREATE TABLE yields one row of (Table, Create Table); the second
    /// value is the statement text.
    /// </summary>
    private async Task<string?> ShowCreateTableAsync(
        string table,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        List<object?[]> rows = await QueryAsync(SqlBuilder.BuildShowCreateTable(table), cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
            return null;

        object?[] row = rows[0];
        return row.Length > 1 ? Convert.ToString(row[1]) : Convert.ToString(row.ElementAtOrDefault(0));
    }

    /// <summary>
    /// Table and per-column comments. SHOW COLUMNS does not carry them, so they are recovered from
    /// the DDL that SHOW CREATE TABLE emits.
    /// </summary>
    public async Task<TableCommentInfo> GetTableCommentsAsync(
        string table,
        CancellationToken cancellationToken = default)
    {
        string? ddl = await ShowCreateTableAsync(table, cancellationToken).ConfigureAwait(false);
        return ShowCreateTableParser.Parse(ddl);
    }

    /// <summary>
    /// The foreign keys this table declares and the values its CHECKs allow, recovered from SHOW CREATE
    /// TABLE. The server renders a foreign key only once it is Public, so one that ADD CONSTRAINT is
    /// still validating is absent.
    /// </summary>
    public async Task<TableConstraintInfo> GetTableConstraintsAsync(
        string table,
        CancellationToken cancellationToken = default)
    {
        string? ddl = await ShowCreateTableAsync(table, cancellationToken).ConfigureAwait(false);
        return new TableConstraintInfo
        {
            ForeignKeys = ShowCreateTableParser.ParseForeignKeys(ddl),
            AllowedValues = ShowCreateTableParser.ParseAllowedValues(ddl),
        };
    }

    public async Task<IReadOnlyList<IndexSchemaInfo>> ListIndexesAsync(
        string table,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string sql = $"SHOW INDEXES FROM {SqlBuilder.QuoteIdent(table)}";

        await using CamusCommand command = session.GetConnection().CreateCamusCommand(sql);
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<IndexSchemaInfo> indexes = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "Key_name", "Index", "index", "Name", "name") ?? "";
            if (name.Length == 0 && reader.FieldCount > 0)
                name = Convert.ToString(reader.GetValue(0)) ?? "";
            if (name.Length == 0)
                continue;

            string? cols = ReadField(reader, ordinals, "Column_name", "Columns", "columns", "Column");
            string? uniqueRaw = ReadField(reader, ordinals, "Unique", "unique");
            string? nonUnique = ReadField(reader, ordinals, "Non_unique", "non_unique");
            string? method = ReadField(reader, ordinals, "Index_type", "index_type");

            bool unique = uniqueRaw is "1" or "true" or "True" or "UNIQUE"
                || nonUnique is "0" or "false" or "False";

            indexes.Add(new IndexSchemaInfo
            {
                Name = name,
                Columns = cols,
                Unique = unique,
                Method = method,
            });
        }

        return indexes;
    }

    /// <summary>
    /// Lists the sequences of the current database. SHOW SEQUENCES arrived with CamusDB's sequence
    /// support, so an older server rejects it; callers treat a failure as "no sequences".
    /// </summary>
    public async Task<IReadOnlyList<SequenceSchemaInfo>> ListSequencesAsync(CancellationToken cancellationToken = default)
    {
        await using CamusCommand command = session.GetConnection().CreateCamusCommand("SHOW SEQUENCES");
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<SequenceSchemaInfo> sequences = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "sequence") ?? "";
            if (name.Length == 0 && reader.FieldCount > 0)
                name = Convert.ToString(reader.GetValue(0)) ?? "";
            if (name.Length == 0)
                continue;

            sequences.Add(new SequenceSchemaInfo
            {
                Name = name,
                StartValue = ReadField(reader, ordinals, "start_value"),
                Increment = ReadField(reader, ordinals, "increment"),
                MinValue = ReadField(reader, ordinals, "min_value"),
                MaxValue = ReadField(reader, ordinals, "max_value"),
                Cache = ReadField(reader, ordinals, "cache"),
                OwnedBy = ReadField(reader, ordinals, "owned_by"),
                Comment = ReadField(reader, ordinals, "comment"),
            });
        }

        return sequences
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Lists the inline functions of the current database. SHOW FUNCTIONS arrived with inline C#
    /// functions, so an older server rejects it; callers treat a failure as "no functions".
    ///
    /// <para>The server also lists the compiled code of a dropped or replaced function that a running
    /// statement still holds, with the state <c>unloading</c> and NULL in every other column. That
    /// code is not a function of the database, so it is left out.</para>
    /// </summary>
    public async Task<IReadOnlyList<FunctionSchemaInfo>> ListFunctionsAsync(CancellationToken cancellationToken = default)
    {
        await using CamusCommand command = session.GetConnection().CreateCamusCommand("SHOW FUNCTIONS");
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<FunctionSchemaInfo> functions = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "name") ?? "";
            string? state = ReadField(reader, ordinals, "state");
            if (name.Length == 0 || string.Equals(state, "unloading", StringComparison.OrdinalIgnoreCase))
                continue;

            functions.Add(new FunctionSchemaInfo
            {
                Name = name,
                Arguments = ReadField(reader, ordinals, "arguments"),
                Returns = ReadField(reader, ordinals, "returns"),
                NullInput = ReadField(reader, ordinals, "null_input"),
                Language = ReadField(reader, ordinals, "language"),
                Owner = ReadField(reader, ordinals, "owner"),
                State = state,
            });
        }

        return functions
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Lists the row triggers of <paramref name="table"/>, in both forms, in the order they fire. SHOW
    /// TRIGGERS arrived with inline C# triggers, so an older server rejects it; callers treat a failure
    /// as "no triggers".
    /// </summary>
    public async Task<IReadOnlyList<TriggerSchemaInfo>> ListTriggersAsync(
        string table,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string sql = $"SHOW TRIGGERS ON {SqlBuilder.QuoteIdent(table)}";

        await using CamusCommand command = session.GetConnection().CreateCamusCommand(sql);
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, int> ordinals = BuildOrdinalMap(reader);
        List<TriggerSchemaInfo> triggers = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = ReadField(reader, ordinals, "name") ?? "";
            if (name.Length == 0)
                continue;

            triggers.Add(new TriggerSchemaInfo
            {
                Name = name,
                Table = ReadField(reader, ordinals, "table") ?? table,
                Timing = ReadField(reader, ordinals, "timing"),
                Events = ReadField(reader, ordinals, "events"),
                Form = ReadField(reader, ordinals, "form"),
                TypeName = ReadField(reader, ordinals, "type_name"),
                Extension = ReadField(reader, ordinals, "extension"),
                Owner = ReadField(reader, ordinals, "owner"),
            });
        }

        return triggers;
    }

    public async Task<IReadOnlyList<CamusBranchRow>> ListBranchesAsync(
        string database,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        return await session.GetConnection().ShowBranchesAsync(database, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CamusSchemaNode> BuildRootAsync(CancellationToken cancellationToken = default)
    {
        CamusSchemaNode root = new()
        {
            Id = "root",
            Name = "Databases",
            Kind = CamusSchemaNodeKind.Root,
            ChildrenLoaded = true,
        };

        IReadOnlyList<string> databases = await ListDatabasesAsync(cancellationToken).ConfigureAwait(false);
        foreach (string db in databases)
        {
            root.Children.Add(new CamusSchemaNode
            {
                Id = $"db:{db}",
                Name = db,
                Kind = CamusSchemaNodeKind.Database,
                Database = db,
            });
        }

        return root;
    }

    /// <summary>
    /// Loads tables (and branches) directly under the database node.
    /// </summary>
    public async Task LoadDatabaseChildrenAsync(
        CamusSchemaNode databaseNode,
        bool forceReload = false,
        CancellationToken cancellationToken = default)
    {
        if (databaseNode.Kind != CamusSchemaNodeKind.Database || databaseNode.Database is null)
            return;

        if (databaseNode.ChildrenLoaded && !forceReload)
            return;

        string database = databaseNode.Database;

        // Switch without notifying — callers own UI refresh. Avoids tearing down the tree mid-load.
        await session.ChangeDatabaseAsync(database, notify: false, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<string> tables = await ListTablesAsync(cancellationToken).ConfigureAwait(false);

        List<CamusSchemaNode> children = [];
        foreach (string table in tables)
        {
            children.Add(new CamusSchemaNode
            {
                Id = $"db:{database}:table:{table}",
                Name = table,
                Kind = CamusSchemaNodeKind.Table,
                Database = database,
                Table = table,
            });
        }

        try
        {
            IReadOnlyList<CamusBranchRow> branches =
                await ListBranchesAsync(database, cancellationToken).ConfigureAwait(false);
            if (branches.Count > 0)
            {
                CamusSchemaNode branchesFolder = new()
                {
                    Id = $"db:{database}:branches",
                    Name = $"Branches ({branches.Count})",
                    Kind = CamusSchemaNodeKind.BranchesFolder,
                    Database = database,
                    ChildrenLoaded = true,
                };

                foreach (CamusBranchRow branch in branches)
                {
                    string name = branch.Database ?? branch.Id ?? "(branch)";
                    branchesFolder.Children.Add(new CamusSchemaNode
                    {
                        Id = $"db:{database}:branch:{name}",
                        Name = name,
                        Kind = CamusSchemaNodeKind.Branch,
                        Database = database,
                        Detail = branch.Parent is null ? null : $"parent: {branch.Parent}",
                        ChildrenLoaded = true,
                    });
                }

                children.Add(branchesFolder);
            }
        }
        catch
        {
            // Branches are optional; table list is the important part.
        }

        databaseNode.Children.Clear();
        databaseNode.Children.AddRange(children);
        databaseNode.Name = $"{database} ({tables.Count})";
        databaseNode.ChildrenLoaded = true;
    }

    public async Task LoadTableChildrenAsync(
        CamusSchemaNode tableNode,
        bool forceReload = false,
        CancellationToken cancellationToken = default)
    {
        if (tableNode.Kind != CamusSchemaNodeKind.Table || tableNode.Table is null || tableNode.Database is null)
            return;

        if (tableNode.ChildrenLoaded && !forceReload)
            return;

        await session.ChangeDatabaseAsync(tableNode.Database, notify: false, cancellationToken)
            .ConfigureAwait(false);

        string table = tableNode.Table;
        string database = tableNode.Database;

        CamusSchemaNode columnsFolder = new()
        {
            Id = $"{tableNode.Id}:columns",
            Name = "Columns",
            Kind = CamusSchemaNodeKind.ColumnsFolder,
            Database = database,
            Table = table,
            ChildrenLoaded = true,
        };

        // SHOW COLUMNS / SHOW INDEXES need SELECT on the table. A least-privilege user can see the
        // table name from SHOW TABLES but not its shape, so a denial marks the folder instead of
        // failing the whole expand.
        IReadOnlyList<ColumnSchemaInfo> columns = [];
        try
        {
            columns = await ListColumnsAsync(table, cancellationToken).ConfigureAwait(false);
            columnsFolder.Name = $"Columns ({columns.Count})";
        }
        catch (CamusException ex) when (ex.Code == CamusSessionService.PrivilegeDeniedCode)
        {
            columnsFolder.Name = "Columns (no privilege)";
        }

        foreach (ColumnSchemaInfo column in columns)
        {
            columnsFolder.Children.Add(new CamusSchemaNode
            {
                Id = $"{tableNode.Id}:col:{column.Name}",
                Name = column.Name,
                Kind = CamusSchemaNodeKind.Column,
                Database = database,
                Table = table,
                Detail = column.Type,
                ChildrenLoaded = true,
            });
        }

        CamusSchemaNode indexesFolder = new()
        {
            Id = $"{tableNode.Id}:indexes",
            Name = "Indexes",
            Kind = CamusSchemaNodeKind.IndexesFolder,
            Database = database,
            Table = table,
            ChildrenLoaded = true,
        };

        IReadOnlyList<IndexSchemaInfo> indexes = [];
        try
        {
            indexes = await ListIndexesAsync(table, cancellationToken).ConfigureAwait(false);
            indexesFolder.Name = $"Indexes ({indexes.Count})";
        }
        catch (CamusException ex) when (ex.Code == CamusSessionService.PrivilegeDeniedCode)
        {
            indexesFolder.Name = "Indexes (no privilege)";
        }

        foreach (IndexSchemaInfo index in indexes)
        {
            indexesFolder.Children.Add(new CamusSchemaNode
            {
                Id = $"{tableNode.Id}:idx:{index.Name}",
                Name = index.Name,
                Kind = CamusSchemaNodeKind.Index,
                Database = database,
                Table = table,
                Detail = index.Detail,
                ChildrenLoaded = true,
            });
        }

        tableNode.Children.Clear();
        tableNode.Children.Add(columnsFolder);
        tableNode.Children.Add(indexesFolder);
        tableNode.ChildrenLoaded = true;
    }

    private async Task<List<object?[]>> QueryAsync(string sql, CancellationToken cancellationToken)
    {
        await using CamusCommand command = session.GetConnection().CreateCamusCommand(sql);
        await using CamusDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        List<object?[]> rows = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            object?[] values = new object?[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                object value = reader.GetValue(i);
                values[i] = value is DBNull ? null : value;
            }

            rows.Add(values);
        }

        return rows;
    }

    private static Dictionary<string, int> BuildOrdinalMap(CamusDataReader reader)
    {
        Dictionary<string, int> map = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
            map[reader.GetName(i)] = i;
        return map;
    }

    private static string? ReadField(CamusDataReader reader, Dictionary<string, int> ordinals, params string[] names)
    {
        foreach (string name in names)
        {
            if (ordinals.TryGetValue(name, out int ordinal))
            {
                object value = reader.GetValue(ordinal);
                return value is DBNull or null ? null : Convert.ToString(value);
            }
        }

        return null;
    }

    private static long ReadLong(CamusDataReader reader, Dictionary<string, int> ordinals, string name) =>
        long.TryParse(ReadField(reader, ordinals, name), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out long value) ? value : 0;

    private static string GetString(object?[] row, int index)
    {
        if (index < 0 || index >= row.Length || row[index] is null)
            return "";
        return Convert.ToString(row[index]) ?? "";
    }

}
