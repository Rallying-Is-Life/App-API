using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Azure.Data.Tables;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using App_API.Utilities;

namespace App_API.Controllers
{
    [Route("statistics")]
    [AllowAnonymous]
    public class StatisticsController : CachedControllerBase
    {
        private readonly TableClient _rallyClient;
        private readonly TableClient _leaderboardClient;
        private readonly TableClient _entriesClient;
        private readonly TableClient _stageResultsClient;
        private readonly TableClient _peopleClient;
        private readonly TableClient _carsClient;
        private readonly TableClient _statisticsClient;
        private readonly TableStorageBatchService _batchService;
        private readonly StatisticsCalculationService _calculationService;
        private readonly IMemoryCache _cache;
        private readonly ILogger<StatisticsController> _logger;

        private const string CacheKey = "statistics:leaderboards";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        public StatisticsController(
            TableClientFactory tableFactory,
            TableStorageBatchService batchService,
            StatisticsCalculationService calculationService,
            IMemoryCache cache,
            ILogger<StatisticsController> logger)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _leaderboardClient = tableFactory.GetClient(TableNames.tblRallyLeaderboard);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _stageResultsClient = tableFactory.GetClient(TableNames.tblStageResults);
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
            _carsClient = tableFactory.GetClient(TableNames.tblCars);
            _statisticsClient = tableFactory.GetClient(TableNames.tblStatisticsLeaderboards);
            _batchService = batchService;
            _calculationService = calculationService;
            _cache = cache;
            _logger = logger;
        }

        [HttpGet("leaderboards")]
        public async Task<IActionResult> GetLeaderboards()
        {
            // Try to read from materialized statistics table first (instant read)
            var statsResp = await _statisticsClient.GetEntityIfExistsAsync<StatisticsLeaderboardEntity>("leaderboards", "v1");

            if (statsResp.HasValue)
            {
                var statsEntity = statsResp.Value;
                _logger.LogDebug("Returning materialized statistics from tblStatisticsLeaderboards");

                var driversStats = JsonSerializer.Deserialize<StatisticsCalculationService.CategoryStats>(statsEntity.DriversJson) ?? new StatisticsCalculationService.CategoryStats();
                var coDriversStats = JsonSerializer.Deserialize<StatisticsCalculationService.CategoryStats>(statsEntity.CoDriversJson) ?? new StatisticsCalculationService.CategoryStats();
                var carsStats = JsonSerializer.Deserialize<StatisticsCalculationService.CarCategoryStats>(statsEntity.CarsJson) ?? new StatisticsCalculationService.CarCategoryStats();
                var woodenSpoonsStats = JsonSerializer.Deserialize<StatisticsCalculationService.WoodenSpoonsStats>(statsEntity.WoodenSpoonsJson) ?? new StatisticsCalculationService.WoodenSpoonsStats();
                var bogeyTimesStats = JsonSerializer.Deserialize<StatisticsCalculationService.BogeyTimesStats>(statsEntity.BogeyTimesJson) ?? new StatisticsCalculationService.BogeyTimesStats();
                var eventsEnteredStats = JsonSerializer.Deserialize<StatisticsCalculationService.EventsEnteredStats>(statsEntity.EventsEnteredJson) ?? new StatisticsCalculationService.EventsEnteredStats();
                var eventsFinishedStats = JsonSerializer.Deserialize<StatisticsCalculationService.EventsFinishedStats>(statsEntity.EventsFinishedJson) ?? new StatisticsCalculationService.EventsFinishedStats();

                var response = new StatisticsCalculationService.LeaderboardsResponse
                {
                    Drivers = driversStats,
                    CoDrivers = coDriversStats,
                    Cars = carsStats,
                    WoodenSpoons = woodenSpoonsStats,
                    BogeyTimes = bogeyTimesStats,
                    EventsEntered = eventsEnteredStats,
                    EventsFinished = eventsFinishedStats,
                    GeneratedAt = statsEntity.GeneratedAt,
                };

                // Use ETag from Table Storage entity for 304 support
                return CachedResult(response, statsEntity, isLiveData: false);
            }

            _logger.LogInformation("Materialized statistics not found, computing from table storage (fallback)");

            // Fallback: compute from table storage
            return await ComputeAndCacheLeaderboardsAsync();
        }

        private async Task<IActionResult> ComputeAndCacheLeaderboardsAsync()
        {
            _logger.LogInformation("Computing leaderboards from table storage (fallback computation)");

            // 1. Get all rally RowKeys
            var rallyRowKeys = new List<string>();
            await foreach (var rally in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 500))
            {
                rallyRowKeys.Add(rally.RowKey);
            }

            if (rallyRowKeys.Count == 0)
            {
                var empty = new StatisticsCalculationService.LeaderboardsResponse { GeneratedAt = DateTimeOffset.UtcNow };
                return CachedResult(empty, isLiveData: false);
            }

            // 2. Fetch all leaderboard entries across all rallies
            var allLeaderboardEntries = new List<(string RallyRowKey, RallyLeaderboardEntity Entry)>();
            foreach (var rallyRowKey in rallyRowKeys)
            {
                await foreach (var lb in _leaderboardClient.QueryAsync<RallyLeaderboardEntity>(filter: $"PartitionKey eq '{rallyRowKey}'", maxPerPage: 500))
                {
                    allLeaderboardEntries.Add((rallyRowKey, lb));
                }
            }

            if (allLeaderboardEntries.Count == 0)
            {
                var empty = new StatisticsCalculationService.LeaderboardsResponse { GeneratedAt = DateTimeOffset.UtcNow };
                return CachedResult(empty, isLiveData: false);
            }

            // 3. Fetch all event entries for these leaderboard entries - BATCH FETCH
            var entryDict = new Dictionary<string, EventEntryTableEntity>(); // key: {rallyRowKey}_{entrantId}
            var entrantIdsByRally = allLeaderboardEntries
                .GroupBy(x => x.RallyRowKey)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Entry.RowKey).ToList());

            foreach (var (rallyRowKey, entrantIds) in entrantIdsByRally)
            {
                var entries = await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                    TableNames.tblEventEntries, rallyRowKey, entrantIds);
                foreach (var kvp in entries)
                {
                    entryDict[$"{rallyRowKey}_{kvp.Key}"] = kvp.Value;
                }
            }

            // 4. Fetch all stage results for bogey time hits
            var bogeyHitsByEntrant = new Dictionary<string, int>(); // key: {rallyRowKey}_{entrantId}
            try
            {
                foreach (var rallyRowKey in rallyRowKeys)
                {
                    await foreach (var sr in _stageResultsClient.QueryAsync<StageResultEntity>(filter: $"PartitionKey eq '{rallyRowKey}'", maxPerPage: 500))
                    {
                        if (sr.BogeyTimeHit == true)
                        {
                            var key = $"{rallyRowKey}_{sr.RowKey.Split('_')[0]}";
                            bogeyHitsByEntrant[key] = bogeyHitsByEntrant.GetValueOrDefault(key, 0) + 1;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query bogey time hits for statistics");
            }

            // 5. Fetch people for flag codes - BATCH FETCH
            var personRowKeys = new HashSet<string>();
            foreach (var entry in entryDict.Values)
            {
                if (!string.IsNullOrEmpty(entry.DriverPersonRowKey)) personRowKeys.Add(entry.DriverPersonRowKey);
                if (!string.IsNullOrEmpty(entry.CoDriverPersonRowKey)) personRowKeys.Add(entry.CoDriverPersonRowKey);
            }

            var personCache = await _batchService.BatchFetchPeopleDetailsAsync(personRowKeys);
            var personCacheDict = personCache.ToDictionary(
                kvp => kvp.Key,
                kvp => (kvp.Value.FirstName, kvp.Value.Surname, kvp.Value.FlagCode));

            // 6. Delegate calculation to the service
            var response = _calculationService.Calculate(
                allLeaderboardEntries,
                entryDict,
                bogeyHitsByEntrant,
                personCacheDict);

            // 7. Write to materialized statistics table for instant future reads
            await WriteMaterializedStatisticsAsync(response);

            // Cache in memory as well
            _cache.Set("statistics:leaderboards", response, TimeSpan.FromHours(1));

            return CachedResult(response, isLiveData: false);
        }

        private async Task WriteMaterializedStatisticsAsync(StatisticsCalculationService.LeaderboardsResponse response)
        {
            try
            {
                var entity = new StatisticsLeaderboardEntity
                {
                    PartitionKey = "leaderboards",
                    RowKey = "v1",
                    DriversJson = JsonSerializer.Serialize(response.Drivers),
                    CoDriversJson = JsonSerializer.Serialize(response.CoDrivers),
                    CarsJson = JsonSerializer.Serialize(response.Cars),
                    WoodenSpoonsJson = JsonSerializer.Serialize(response.WoodenSpoons),
                    BogeyTimesJson = JsonSerializer.Serialize(response.BogeyTimes),
                    EventsEnteredJson = JsonSerializer.Serialize(response.EventsEntered),
                    EventsFinishedJson = JsonSerializer.Serialize(response.EventsFinished),
                    GeneratedAt = response.GeneratedAt,
                    Version = 1
                };

                await _statisticsClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
                _logger.LogInformation("Materialized statistics written to tblStatisticsLeaderboards");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write materialized statistics");
            }
        }

        /// <summary>
        /// Explicit endpoint for Admin to trigger global statistics recomputation.
        /// Deletes the existing materialized entity and recomputes from scratch.
        /// </summary>
        [HttpPost("leaderboards/recompute")]
        [AllowAnonymous] // Admin auth is handled by EasyAuth at platform level
        public async Task<IActionResult> RecomputeGlobalStatistics()
        {
            _logger.LogInformation("Admin triggered global statistics recomputation");

            try
            {
                // Delete existing global entity to force clean recomputation
                await _statisticsClient.DeleteEntityAsync("leaderboards", "v1");
                _logger.LogInformation("Deleted existing global statistics entity");

                // Clear memory cache
                _cache.Remove("statistics:leaderboards");

                // Trigger recomputation (will write new entity)
                var result = await ComputeAndCacheLeaderboardsAsync();

                _logger.LogInformation("Global statistics recomputation completed successfully");
                return Ok(new { success = true, message = "Global statistics recomputed successfully", generatedAt = DateTimeOffset.UtcNow });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Global statistics recomputation failed");
                return StatusCode(500, new { success = false, message = "Recomputation failed", error = ex.Message });
            }
        }
    }
}
