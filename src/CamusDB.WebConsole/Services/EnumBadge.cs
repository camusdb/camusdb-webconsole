namespace CamusDB.WebConsole.Services;

/// <summary>
/// The CSS class of the badge that the results grid shows for a value of an enum column. A value that
/// is a common status word gets the color of its meaning: green, amber or red. Each other value gets
/// a color by its position in the list, so that a value keeps its color in every row and every run.
/// </summary>
public static class EnumBadge
{
    /// <summary>The number of <c>enum-N</c> classes in console.css.</summary>
    private const int NeutralColors = 4;

    private static readonly HashSet<string> Good = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "approved", "available", "complete", "completed", "confirmed", "delivered",
        "done", "enabled", "healthy", "ok", "online", "paid", "passed", "published", "ready", "resolved",
        "running", "succeeded", "success", "successful", "valid", "verified",
    };

    private static readonly HashSet<string> Waiting = new(StringComparer.OrdinalIgnoreCase)
    {
        "awaiting payment", "degraded", "in progress", "in review", "on hold", "partial", "partially paid",
        "paused", "pending", "processing", "queued", "retrying", "scheduled", "unpaid", "unverified",
        "waiting", "warning",
    };

    private static readonly HashSet<string> Bad = new(StringComparer.OrdinalIgnoreCase)
    {
        "aborted", "banned", "blocked", "canceled", "cancelled", "declined", "deleted",
        "denied", "disabled", "error", "expired", "failed", "invalid", "offline", "overdue", "rejected",
        "revoked", "suspended", "unhealthy",
    };

    /// <summary>The class of each value of an enum column.</summary>
    public static IReadOnlyDictionary<string, string> Classes(IReadOnlyList<string> values)
    {
        Dictionary<string, string> classes = new(StringComparer.Ordinal);
        int neutral = 0;

        foreach (string value in values)
        {
            // "in_progress", "in-progress" and "in progress" are the same status.
            string word = value.Trim().Replace('_', ' ').Replace('-', ' ');
            classes[value] = Good.Contains(word) ? "enum-good"
                : Waiting.Contains(word) ? "enum-waiting"
                : Bad.Contains(word) ? "enum-bad"
                : $"enum-{neutral++ % NeutralColors}";
        }

        return classes;
    }
}
