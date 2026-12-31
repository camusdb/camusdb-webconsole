namespace CamusDB.WebConsole.Services;

/// <summary>What a run of statements changed in the schema tree. See <see cref="SchemaEffect"/>.</summary>
public sealed class SchemaChange
{
    /// <summary>True when a database was created, dropped or renamed.</summary>
    public bool DatabaseList { get; init; }

    /// <summary>The databases whose tables, views, indexes or sequences changed.</summary>
    public IReadOnlyCollection<string> Databases { get; init; } = [];
}

/// <summary>
/// Tells the schema explorer that SQL from the query workspace changed the schema, so the tree can load
/// it again. The workspace and the explorer do not reference each other, and one instance serves one
/// circuit, so a change in one browser tab never reaches another.
///
/// <para>The explorer's own dialogs do not use <see cref="Changed"/>: each one reloads the part of the
/// tree it changed. A rename of a database is the one change that goes the other way, because the open
/// tabs know the database of their rows by its name.</para>
/// </summary>
public sealed class SchemaChangeNotifier
{
    public event Action<SchemaChange>? Changed;

    public void Notify(SchemaChange change) => Changed?.Invoke(change);

    /// <summary>Raised with the old and the new name after the explorer renamed a database.</summary>
    public event Action<string, string>? DatabaseRenamed;

    public void NotifyDatabaseRenamed(string oldName, string newName) => DatabaseRenamed?.Invoke(oldName, newName);
}
