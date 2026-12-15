using Azure.Data.Tables;

namespace App_API.Models
{
    /// <summary>
    /// Materialized statistics table for instant /statistics/leaderboards reads.
    /// Updated by App-Admin on result entry/update.
    /// </summary>
    public class StatisticsLeaderboardEntity : TableEntityBase
    {
        public string DriversJson { get; set; } = string.Empty;
        public string CoDriversJson { get; set; } = string.Empty;
        public string CarsJson { get; set; } = string.Empty;
        public string WoodenSpoonsJson { get; set; } = string.Empty;
        public string BogeyTimesJson { get; set; } = string.Empty;
        public string EventsEnteredJson { get; set; } = string.Empty;
        public string EventsFinishedJson { get; set; } = string.Empty;
        public DateTimeOffset GeneratedAt { get; set; }
        public int Version { get; set; }
    }
}
