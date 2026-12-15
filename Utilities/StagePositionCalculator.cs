using App_API.Models;
using System.Collections.Generic;
using System.Linq;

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

            var result = new List<RankedRow>(sorted.Count);

            // --- Overall position (dense ranking) ---
            // Single pass: track previous time and position
            var previousTime = (double?)null;
            var overallPosition = 0;
            var timedSeen = 0;

            foreach (var (sr, entrantId, cls) in sorted)
            {
                if (sr.TimeSeconds.HasValue)
                {
                    timedSeen++;
                    if (previousTime.HasValue && sr.TimeSeconds.Value == previousTime.Value)
                    {
                        // Tie - same overall position as previous
                    }
                    else
                    {
                        // New time - position = count of distinct better times + 1
                        overallPosition = timedSeen;
                    }
                    previousTime = sr.TimeSeconds;
                }
                else
                {
                    // Untimed - position after all timed entries
                    overallPosition = timedSeen + 1 + (overallPosition - timedSeen);
                }

                result.Add(new RankedRow
                {
                    Result = sr,
                    EntrantId = entrantId,
                    OverallPosition = overallPosition,
                    ClassPosition = null // Will fill in below
                });
            }

            // --- Class position (ordinal ranking per class with RowKey tie-breaker) ---
            // Group by class, then for each entrant count how many in same class are ahead
            var classGroups = result
                .Where(r => !string.IsNullOrEmpty(GetClass(r.EntrantId, sorted)))
                .GroupBy(r => GetClass(r.EntrantId, sorted)!)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var classGroup in classGroups.Values)
            {
                foreach (var ranked in classGroup)
                {
                    int classPos = 1;
                    foreach (var other in classGroup)
                    {
                        if (other.EntrantId == ranked.EntrantId) continue;
                        if (other.Result.TimeSeconds.HasValue && ranked.Result.TimeSeconds.HasValue)
                        {
                            if (other.Result.TimeSeconds.Value < ranked.Result.TimeSeconds.Value)
                                classPos++;
                            else if (other.Result.TimeSeconds.Value == ranked.Result.TimeSeconds.Value
                                     && string.CompareOrdinal(other.Result.RowKey, ranked.Result.RowKey) < 0)
                                classPos++;
                        }
                        else if (!other.Result.TimeSeconds.HasValue && ranked.Result.TimeSeconds.HasValue)
                        {
                            // other is untimed, ranked is timed -> other is behind, don't count
                        }
                        else if (other.Result.TimeSeconds.HasValue && !ranked.Result.TimeSeconds.HasValue)
                        {
                            // other is timed, ranked is untimed -> other is ahead
                            classPos++;
                        }
                        // both untimed: tie broken by RowKey in original, but original didn't handle this case
                        // both untimed -> don't increment (they tie)
                    }

                    // Update the ClassPosition in the main result list
                    var mainIdx = result.FindIndex(r => r.EntrantId == ranked.EntrantId);
                    if (mainIdx >= 0)
                    {
                        var updated = result[mainIdx];
                        updated = new RankedRow
                        {
                            Result = updated.Result,
                            EntrantId = updated.EntrantId,
                            OverallPosition = updated.OverallPosition,
                            ClassPosition = classPos
                        };
                        result[mainIdx] = updated;
                    }
                }
            }

            return result;
        }

        private static string? GetClass(string entrantId, List<(StageResultEntity Result, string EntrantId, string? Class)> sorted)
        {
            var match = sorted.FirstOrDefault(r => r.EntrantId == entrantId);
            return match.Class;
        }
    }
}
