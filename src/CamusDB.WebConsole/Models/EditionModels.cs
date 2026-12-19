namespace CamusDB.WebConsole.Models;

/// <summary>
/// One row of <c>SHOW EDITIONS</c>: a named version of the catalog of a database. Each database starts
/// with the edition <c>base</c>. The server's docs/schema-editions.md describes the columns.
/// </summary>
public sealed class EditionInfo
{
    /// <summary>The number of the edition in the database. <c>base</c> is 0.</summary>
    public long Number { get; init; }

    public required string Name { get; init; }

    /// <summary><c>Active</c>, <c>Completing</c>, <c>Current</c>, <c>RollingBack</c>, <c>RolledBack</c> or <c>Retired</c>.</summary>
    public required string State { get; init; }

    /// <summary>The edition that was current when this edition started, or null for <c>base</c>.</summary>
    public string? Parent { get; init; }

    public string? CreatedAt { get; init; }

    public string? StateChangedAt { get; init; }

    /// <summary>When the server closes the previous edition, or null for no deadline.</summary>
    public string? Deadline { get; init; }

    /// <summary>When the deadline closed the previous edition, or null while it is open.</summary>
    public string? PreviousRefusedAt { get; init; }

    /// <summary>True for the edition that a request with no edition gets.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The error that stopped a completion or a rollback, or null.</summary>
    public string? LastError { get; init; }

    /// <summary>The statements that named the edition, summed over the nodes.</summary>
    public long Requests { get; init; }

    public string? LastRequestAt { get; init; }

    /// <summary>The statements with no edition during the migration that created this edition.</summary>
    public long UnnamedRequests { get; init; }

    public string? LastUnnamedRequestAt { get; init; }

    /// <summary>The nodes that did not send their counts.</summary>
    public long UnansweredNodes { get; init; }

    /// <summary>The new edition of a live migration: the one that COMPLETE or ROLLBACK EDITION names.</summary>
    public bool IsMigration => State is EditionStates.Active or EditionStates.Completing or EditionStates.RollingBack;

    /// <summary>
    /// True when a request can name this edition in its state. A request that names a
    /// <c>Retired</c>, <c>RolledBack</c> or <c>RollingBack</c> edition gets <c>CADB0853</c>. The deadline
    /// can also close a <c>Current</c> edition: see <see cref="EditionList.PreviousClosed"/>.
    /// </summary>
    public bool IsSelectable => State is EditionStates.Current or EditionStates.Active or EditionStates.Completing;
}

/// <summary>The state names of <c>SHOW EDITIONS</c>.</summary>
public static class EditionStates
{
    public const string Active = "Active";
    public const string Completing = "Completing";
    public const string Current = "Current";
    public const string RollingBack = "RollingBack";
    public const string RolledBack = "RolledBack";
    public const string Retired = "Retired";
}

/// <summary>The editions of one database, the newest first, as <c>SHOW EDITIONS</c> lists them.</summary>
public sealed class EditionList
{
    public required string Database { get; init; }

    public IReadOnlyList<EditionInfo> Editions { get; init; } = [];

    /// <summary>The new edition of the live migration, or null when no migration is live.</summary>
    public EditionInfo? Migration => Editions.FirstOrDefault(e => e.IsMigration);

    /// <summary>
    /// True when the deadline of the live migration closed the previous edition. Requests for the
    /// previous edition and requests with no edition then get <c>CADB0858</c>.
    /// </summary>
    public bool PreviousClosed => Migration is { State: EditionStates.Active, PreviousRefusedAt: not null };

    /// <summary>True when the database had a migration: it has an edition other than <c>base</c>.</summary>
    public bool HasHistory => Editions.Count > 1;
}

/// <summary>One row of <c>SHOW EDITION 'name'</c>: one change of the live migration.</summary>
public sealed class EditionChange
{
    /// <summary>For example <c>renamed_table</c>, <c>added_column</c> or <c>column_expression</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>The relation, with its name in the new edition.</summary>
    public string? Object { get; init; }

    public string? Name { get; init; }

    public string? PreviousName { get; init; }

    public string? Detail { get; init; }

    /// <summary>What a rollback of the edition does to the change.</summary>
    public string? OnRollback { get; init; }
}

/// <summary>
/// One row of <c>SHOW DATABASE ALIASES</c>: an old name that a <c>RENAME DATABASE … WITH (ALIAS = true)</c>
/// kept. A request with the alias reaches the renamed database.
/// </summary>
public sealed class DatabaseAliasInfo
{
    public required string Alias { get; init; }

    /// <summary>The current name of the database.</summary>
    public required string Database { get; init; }

    public string? CreatedAt { get; init; }

    /// <summary>When the server removes the alias, or null when it has no deadline.</summary>
    public string? Deadline { get; init; }
}

/// <summary>What the Editions dialog asks of the schema tree when it closes.</summary>
public sealed class EditionsDialogResult
{
    /// <summary>True when the dialog ran a statement or changed the edition of the session.</summary>
    public bool Changed { get; init; }

    /// <summary>An edition block to put into the active tab, or null.</summary>
    public string? Script { get; init; }
}
