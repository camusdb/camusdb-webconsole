using System.Globalization;
using CamusDB.WebConsole.Models;

namespace CamusDB.WebConsole.Services;

/// <summary>
/// The text that the results grid shows for a cell. The grid's filter and sort read the same text, and
/// a plain copy of cells writes it, so that a copy holds what the screen shows.
/// </summary>
public static class CellText
{
    public static string Format(object? value)
    {
        if (value is null)
            return "NULL";

        return value switch
        {
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            byte[] bytes => $"0x{Convert.ToHexString(bytes)}",
            bool b => b ? "true" : "false",
            Array arr => $"[{string.Join(", ", arr.Cast<object?>().Select(Format))}]",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
    }

    /// <summary>
    /// The text that an editor of a value starts with: the edit dialog and the editor in a grid cell.
    /// SQL <c>NULL</c> starts as empty text. A <c>JSONB</c> document starts indented, for the dialog's
    /// multi-line field.
    /// </summary>
    public static string EditText(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        JsonbText document => document.Indented(),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}
