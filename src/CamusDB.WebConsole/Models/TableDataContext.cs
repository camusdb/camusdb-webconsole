namespace CamusDB.WebConsole.Models;

public sealed class TableDataContext
{
    /// <summary>
    /// The database that the rows come from, as the session names it: <c>database</c>, or
    /// <c>database@edition</c>. The rows can change only while the session is on it. A rename of the
    /// database changes it.
    /// </summary>
    public required string Database { get; set; }

    public required string Table { get; init; }

    public required IReadOnlyList<ColumnSchemaInfo> Columns { get; init; }

    public TableConstraintInfo Constraints { get; init; } = new();

    public IReadOnlyList<ColumnSchemaInfo> PrimaryKeyColumns =>
        Columns.Where(c => c.IsPrimaryKey).ToList();

    public bool HasPrimaryKey => PrimaryKeyColumns.Count > 0;
}
