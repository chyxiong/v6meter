using V6Meter.Core.Etw;

namespace V6Meter.Core.Aggregation;

/// <summary>
/// Select rows before the table applies the user's column sort.
/// </summary>
public static class ProcessRanking
{
    /// <summary>Floor for the cumulative download list only.</summary>
    public const long MinTotalBytes = 10L * 1024 * 1024;

    public const int MaxRows = 20;

    /// <summary>The "总流量" column: IPv4 plus IPv6 download since start (all categories of each family).</summary>
    public static long TotalDown(TrafficCounters t) => t.V4(NetDirection.Recv) + t.V6(NetDirection.Recv);

    public static IReadOnlyList<ProcessRow> Visible(IEnumerable<ProcessRow> rows, long minBytes = MinTotalBytes, int maxRows = MaxRows) =>
        Rank(rows, p => p.Total, minBytes, maxRows);

    /// <summary>Show active downloads immediately, even in the first second of a new process.</summary>
    public static IReadOnlyList<ProcessRow> Live(IEnumerable<ProcessRow> rows, int maxRows = MaxRows) =>
        Rank(rows, p => p.LastSecond, 1, maxRows);

    private static IReadOnlyList<ProcessRow> Rank(IEnumerable<ProcessRow> rows, Func<ProcessRow, TrafficCounters> sample,
        long minBytes, int maxRows) =>
        rows.Select(p => (p, total: TotalDown(sample(p))))
            .Where(x => x.total >= minBytes)
            .OrderByDescending(x => x.total)
            .ThenBy(x => x.p.Identity.Key, StringComparer.Ordinal) // stable on ties, so rows do not swap in and out
            .Take(Math.Max(0, maxRows))
            .Select(x => x.p)
            .ToList();
}
