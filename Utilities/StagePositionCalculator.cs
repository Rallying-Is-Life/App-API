using App_API.Models;

namespace App_API.Utilities
{
    /// <summary>
    /// Computes per-stage overall and class positions for rally stage results.
    /// Shared by LeaderboardController endpoints so ranking semantics stay identical.
    /// Dense ranking on TimeSeconds (ties share a position); untimed rows (DNS/DNF)
    /// rank after all timed rows. Class ties broken deterministically by RowKey order.
    /// </summary>
    public static class StagePositionCalculator
    {
        public sealed class RankedRow
        {
            public required StageResultEntity Result { get; init; }
            public required string EntrantId { get; init; }
            public required int OverallPosition { get; init; }
            /// <summary>Null when the entrant has no resolvable class.</summary>
            public int? ClassPosition { get; init; }
        }

        public static List<RankedRow> Rank(
            IEnumerable<StageResultEntity> stageResults,
            IReadOnlyDictionary<string, EventEntryTableEntity> entries)
        {
            var rows = new List<(StageResultEntity Result, string EntrantId, string? Class)>();
            foreach (var sr in stageResults)
            {
                var entrantId = sr.RowKey.Split('_')[0];
                if (!entries.TryGetValue(entrantId, out var entry))
                    continue;
                rows.Add((sr, entrantId, entry.Class ?? entry.RaceClass));
            }

            // Sort: timed asc, nulls last, RowKey as deterministic tie-break.
            var sorted = rows.OrderBy(r => r.Result.TimeSeconds ?? double.MaxValue)
                             .ThenBy(r => r.Result.RowKey, StringComparer.Ordinal)
                             .ToList();

            var timedCount = sorted.Count(r => r.Result.TimeSeconds.HasValue);

            var result = new List<RankedRow>(sorted.Count);
            var untimedOrdinal = 0;
            string? previousTimeKey = null;
            var previousPosition = 0;

            for (var i = 0; i < sorted.Count; i++)
            {
                var (sr, entrantId, cls) = sorted[i];
                int overallPosition;
                if (sr.TimeSeconds.HasValue)
                {
                    var timeKey = sr.TimeSeconds.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    if (previousTimeKey == timeKey)
                    {
                        overallPosition = previousPosition; // tie - dense ranking
                    }
                    else
                    {
                        overallPosition = sorted.Count(s => s.Result.TimeSeconds.HasValue
                                && s.Result.TimeSeconds.Value < sr.TimeSeconds.Value) + 1;
                        previousTimeKey = timeKey;
                        previousPosition = overallPosition;
                    }
                }
                else
                {
                    overallPosition = timedCount + 1 + untimedOrdinal;
                    untimedOrdinal++;
                }

                int? classPosition = null;
                if (!string.IsNullOrEmpty(cls))
                {
                    var classPos = 1;
                    foreach (var other in sorted)
                    {
                        if (!string.Equals(other.Class, cls, StringComparison.Ordinal))
                            continue;
                        if (other.Result.TimeSeconds.HasValue && sr.TimeSeconds.HasValue)
                        {
                            if (other.Result.TimeSeconds.Value < sr.TimeSeconds.Value)
                                classPos++;
                            else if (other.Result.TimeSeconds.Value == sr.TimeSeconds.Value
                                     && string.CompareOrdinal(other.Result.RowKey, sr.RowKey) < 0)
                                classPos++;
                        }
                    }
                    classPosition = classPos;
                }

                result.Add(new RankedRow
                {
                    Result = sr,
                    EntrantId = entrantId,
                    OverallPosition = overallPosition,
                    ClassPosition = classPosition
                });
            }

            return result;
        }
    }
}
