using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Azure.Data.Tables;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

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
        private readonly IMemoryCache _cache;
        private readonly ILogger<StatisticsController> _logger;

        private const string CacheKey = "statistics:leaderboards";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        public StatisticsController(
            TableClientFactory tableFactory,
            TableStorageBatchService batchService,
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

                var driversStats = JsonSerializer.Deserialize<CategoryStats>(statsEntity.DriversJson) ?? new CategoryStats();
                var coDriversStats = JsonSerializer.Deserialize<CategoryStats>(statsEntity.CoDriversJson) ?? new CategoryStats();
                var carsStats = JsonSerializer.Deserialize<CarCategoryStats>(statsEntity.CarsJson) ?? new CarCategoryStats();
                var woodenSpoonsStats = JsonSerializer.Deserialize<WoodenSpoonsStats>(statsEntity.WoodenSpoonsJson) ?? new WoodenSpoonsStats();
                var bogeyTimesStats = JsonSerializer.Deserialize<BogeyTimesStats>(statsEntity.BogeyTimesJson) ?? new BogeyTimesStats();
                var eventsEnteredStats = JsonSerializer.Deserialize<EventsEnteredStats>(statsEntity.EventsEnteredJson) ?? new EventsEnteredStats();
                var eventsFinishedStats = JsonSerializer.Deserialize<EventsFinishedStats>(statsEntity.EventsFinishedJson) ?? new EventsFinishedStats();

                var response = new LeaderboardsResponse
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
                var empty = new LeaderboardsResponse { GeneratedAt = DateTimeOffset.UtcNow };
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
                var empty = new LeaderboardsResponse { GeneratedAt = DateTimeOffset.UtcNow };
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

            // 6. Compute statistics using the same logic as Admin (for fallback consistency)
            var response = ComputeGlobalStatistics(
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

        private LeaderboardsResponse ComputeGlobalStatistics(
            List<(string RallyRowKey, RallyLeaderboardEntity Entry)> allLeaderboardEntries,
            Dictionary<string, EventEntryTableEntity> entryDict,
            Dictionary<string, int> bogeyHitsByEntrant,
            Dictionary<string, (string FirstName, string Surname, string FlagCode)> personCache)
        {
            var driverStats = new Dictionary<string, PersonAggregator>();
            var coDriverStats = new Dictionary<string, PersonAggregator>();
            var carStats = new Dictionary<string, CarAggregator>();

            // Deduplication sets:
            // - People: (PersonRowKey, RallyId) for linked; (fallbackKey, RallyId) for unlinked
            // - Cars: (CarRowKey, RallyId) - using stable CarRowKey identifier
            var driverRallySeen = new HashSet<(string PersonKey, string RallyId)>();
            var coDriverRallySeen = new HashSet<(string PersonKey, string RallyId)>();
            var carRallySeen = new HashSet<(string CarKey, string RallyId)>();

            foreach (var (rallyRowKey, lb) in allLeaderboardEntries)
            {
                var entryKey = $"{rallyRowKey}_{lb.RowKey}";
                if (!entryDict.TryGetValue(entryKey, out var entry))
                    continue;

                bool driverHasPerson = !string.IsNullOrEmpty(entry.DriverPersonRowKey);
                bool coDriverHasPerson = !string.IsNullOrEmpty(entry.CoDriverPersonRowKey);
                bool carHasRowKey = !string.IsNullOrEmpty(entry.CarRowKey);

                // Determine identity keys for deduplication
                string driverKey = driverHasPerson
                    ? entry.DriverPersonRowKey
                    : BuildFallbackPersonKey(entry.DriverName, entry.DriverNat);
                string coDriverKey = coDriverHasPerson
                    ? entry.CoDriverPersonRowKey
                    : BuildFallbackPersonKey(entry.CoDriverName, entry.CoDriverNat);
                string carKey = carHasRowKey ? entry.CarRowKey : entry.VRM; // Fallback to VRM if no CarRowKey

                // Track whether this is the first time we see this entity in this rally
                bool isFirstDriverInRally = false;
                bool isFirstCoDriverInRally = false;
                bool isFirstCarInRally = false;

                if (!string.IsNullOrEmpty(driverKey))
                {
                    var key = (driverKey, rallyRowKey);
                    isFirstDriverInRally = !driverRallySeen.Contains(key);
                    if (isFirstDriverInRally) driverRallySeen.Add(key);
                }

                if (!string.IsNullOrEmpty(coDriverKey))
                {
                    var key = (coDriverKey, rallyRowKey);
                    isFirstCoDriverInRally = !coDriverRallySeen.Contains(key);
                    if (isFirstCoDriverInRally) coDriverRallySeen.Add(key);
                }

                if (!string.IsNullOrEmpty(carKey))
                {
                    var key = (carKey, rallyRowKey);
                    isFirstCarInRally = !carRallySeen.Contains(key);
                    if (isFirstCarInRally) carRallySeen.Add(key);
                }

                // Driver stats - aggregate for both linked and unlinked (using fallback key)
                if (!string.IsNullOrEmpty(driverKey))
                {
                    var agg = driverStats.GetValueOrDefault(driverKey);
                    if (agg == null)
                    {
                        if (driverHasPerson)
                        {
                            personCache.TryGetValue(entry.DriverPersonRowKey, out var person);
                            agg = new PersonAggregator
                            {
                                PersonRowKey = entry.DriverPersonRowKey,
                                FirstName = person.FirstName,
                                Surname = person.Surname,
                                FlagCode = person.FlagCode,
                                IsLinked = true
                            };
                        }
                        else
                        {
                            // Unlinked person - use fallback identity
                            agg = new PersonAggregator
                            {
                                PersonRowKey = driverKey,
                                FirstName = ExtractFirstName(entry.DriverName),
                                Surname = ExtractSurname(entry.DriverName),
                                FlagCode = FlagHelper.ParseFlagCode(entry.DriverNat, ""),
                                IsLinked = false
                            };
                        }
                        driverStats[driverKey] = agg;
                    }

                    agg.Starts++; // Every entry = one start

                    if (isFirstDriverInRally)
                    {
                        agg.EventsEntered++; // First time in this rally = one event entered
                        if (lb.Status == "Finished") agg.EventsFinished++;
                        // Only count as overall win if rally is finished AND position is 1
                        if (lb.Status == "Finished" && lb.OverallPosition == 1)
                        {
                            agg.OverallWins++;
                        }
                        // Only count as class win if rally is finished AND position is 1
                        if (lb.Status == "Finished" && lb.ClassPosition == 1)
                        {
                            agg.ClassWins++;
                        }
                        // Only genuine retirements
                        if (lb.Status == "Retired") agg.Retirements++;
                        var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                        agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                    }
                }

                // Co-Driver stats - aggregate for both linked and unlinked (using fallback key)
                if (!string.IsNullOrEmpty(coDriverKey))
                {
                    var agg = coDriverStats.GetValueOrDefault(coDriverKey);
                    if (agg == null)
                    {
                        if (coDriverHasPerson)
                        {
                            personCache.TryGetValue(entry.CoDriverPersonRowKey, out var person);
                            agg = new PersonAggregator
                            {
                                PersonRowKey = entry.CoDriverPersonRowKey,
                                FirstName = person.FirstName,
                                Surname = person.Surname,
                                FlagCode = person.FlagCode,
                                IsLinked = true
                            };
                        }
                        else
                        {
                            // Unlinked person - use fallback identity
                            agg = new PersonAggregator
                            {
                                PersonRowKey = coDriverKey,
                                FirstName = ExtractFirstName(entry.CoDriverName),
                                Surname = ExtractSurname(entry.CoDriverName),
                                FlagCode = FlagHelper.ParseFlagCode(entry.CoDriverNat, ""),
                                IsLinked = false
                            };
                        }
                        coDriverStats[coDriverKey] = agg;
                    }

                    agg.Starts++;

                    if (isFirstCoDriverInRally)
                    {
                        agg.EventsEntered++;
                        if (lb.Status == "Finished") agg.EventsFinished++;
                        if (lb.Status == "Finished" && lb.OverallPosition == 1)
                        {
                            agg.OverallWins++;
                        }
                        if (lb.Status == "Finished" && lb.ClassPosition == 1)
                        {
                            agg.ClassWins++;
                        }
                        if (lb.Status == "Retired") agg.Retirements++;
                        var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                        agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                    }
                }

                // Car stats - deduplicate by CarRowKey (stable identifier) per rally
                if (!string.IsNullOrEmpty(carKey))
                {
                    var agg = carStats.GetValueOrDefault(carKey);
                    if (agg == null)
                    {
                        agg = new CarAggregator
                        {
                            CarRowKey = carKey,
                            VRM = entry.VRM,
                            Make = entry.CarMake,
                            Model = entry.CarModel
                        };
                        carStats[carKey] = agg;
                    }
                    // Update display fields if we have better info
                    if (string.IsNullOrEmpty(agg.VRM) && !string.IsNullOrEmpty(entry.VRM)) agg.VRM = entry.VRM;
                    if (string.IsNullOrEmpty(agg.Make) && !string.IsNullOrEmpty(entry.CarMake)) agg.Make = entry.CarMake;
                    if (string.IsNullOrEmpty(agg.Model) && !string.IsNullOrEmpty(entry.CarModel)) agg.Model = entry.CarModel;

                    agg.Starts++;

                    if (isFirstCarInRally)
                    {
                        agg.EventsEntered++;
                        if (lb.Status == "Finished") agg.EventsFinished++;
                        if (lb.Status == "Finished" && lb.OverallPosition == 1)
                        {
                            agg.OverallWins++;
                        }
                        if (lb.Status == "Finished" && lb.ClassPosition == 1)
                        {
                            agg.ClassWins++;
                        }
                        if (lb.Status == "Retired") agg.Retirements++;
                        var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                        agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                    }
                }
            }

            // Build response
            return new LeaderboardsResponse
            {
                Drivers = BuildCategoryStats(driverStats.Values),
                CoDrivers = BuildCategoryStats(coDriverStats.Values),
                Cars = BuildCarCategoryStats(carStats.Values),
                WoodenSpoons = BuildWoodenSpoons(driverStats.Values, coDriverStats.Values, carStats.Values),
                BogeyTimes = BuildBogeyTimes(driverStats.Values, coDriverStats.Values, carStats.Values),
                EventsEntered = BuildEventsEntered(driverStats.Values, coDriverStats.Values, carStats.Values),
                EventsFinished = BuildEventsFinished(driverStats.Values, coDriverStats.Values, carStats.Values),
                GeneratedAt = DateTimeOffset.UtcNow
            };
        }

        private async Task WriteMaterializedStatisticsAsync(LeaderboardsResponse response)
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

        private static string BuildFallbackPersonKey(string? name, string? nationality)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var normalizedName = string.Join(" ", name.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
            var normNat = (nationality ?? "").ToLowerInvariant();
            return $"unlinked_{normNat}_{normalizedName}";
        }

        private static string ExtractFirstName(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "";
            var parts = fullName.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "";
        }

        private static string ExtractSurname(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "";
            var parts = fullName.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "";
        }

        private static CategoryStats BuildCategoryStats(IEnumerable<PersonAggregator> stats)
        {
            return new CategoryStats
            {
                OverallWins = RankTop10(stats.Where(s => s.OverallWins > 0).OrderByDescending(s => s.OverallWins).ThenBy(s => s.Starts).ThenByDescending(s => s.LastWinYear).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "overall"),
                ClassWins = RankTop10(stats.Where(s => s.ClassWins > 0).OrderByDescending(s => s.ClassWins).ThenBy(s => s.Starts).ThenByDescending(s => s.LastWinYear).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "class")
            };
        }

        private static CarCategoryStats BuildCarCategoryStats(IEnumerable<CarAggregator> stats)
        {
            return new CarCategoryStats
            {
                OverallWins = RankTop10Cars(stats.Where(s => s.OverallWins > 0).OrderByDescending(s => s.OverallWins).ThenBy(s => s.Starts).ThenByDescending(s => s.LastWinYear).ThenBy(s => s.Make).ThenBy(s => s.Model), "overall"),
                ClassWins = RankTop10Cars(stats.Where(s => s.ClassWins > 0).OrderByDescending(s => s.ClassWins).ThenBy(s => s.Starts).ThenByDescending(s => s.LastWinYear).ThenBy(s => s.Make).ThenBy(s => s.Model), "class")
            };
        }

        private static WoodenSpoonsStats BuildWoodenSpoons(
            IEnumerable<PersonAggregator> drivers,
            IEnumerable<PersonAggregator> coDrivers,
            IEnumerable<CarAggregator> cars)
        {
            return new WoodenSpoonsStats
            {
                Drivers = RankTop10(drivers.Where(s => s.Retirements > 0).OrderByDescending(s => s.Retirements).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "retirements"),
                CoDrivers = RankTop10(coDrivers.Where(s => s.Retirements > 0).OrderByDescending(s => s.Retirements).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "retirements"),
                Cars = RankTop10Cars(cars.Where(s => s.Retirements > 0).OrderByDescending(s => s.Retirements).ThenBy(s => s.Starts).ThenBy(s => s.Make).ThenBy(s => s.Model), "retirements")
            };
        }

        private static BogeyTimesStats BuildBogeyTimes(
            IEnumerable<PersonAggregator> drivers,
            IEnumerable<PersonAggregator> coDrivers,
            IEnumerable<CarAggregator> cars)
        {
            return new BogeyTimesStats
            {
                Drivers = RankTop10(drivers.Where(s => s.BogeyHits > 0).OrderByDescending(s => s.BogeyHits).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "bogey"),
                CoDrivers = RankTop10(coDrivers.Where(s => s.BogeyHits > 0).OrderByDescending(s => s.BogeyHits).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "bogey"),
                Cars = RankTop10Cars(cars.Where(s => s.BogeyHits > 0).OrderByDescending(s => s.BogeyHits).ThenBy(s => s.Starts).ThenBy(s => s.Make).ThenBy(s => s.Model), "bogey")
            };
        }

        private static EventsEnteredStats BuildEventsEntered(
            IEnumerable<PersonAggregator> drivers,
            IEnumerable<PersonAggregator> coDrivers,
            IEnumerable<CarAggregator> cars)
        {
            return new EventsEnteredStats
            {
                Drivers = RankTop10(drivers.Where(s => s.EventsEntered > 0).OrderByDescending(s => s.EventsEntered).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "events-entered"),
                CoDrivers = RankTop10(coDrivers.Where(s => s.EventsEntered > 0).OrderByDescending(s => s.EventsEntered).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "events-entered"),
                Cars = RankTop10Cars(cars.Where(s => s.EventsEntered > 0).OrderByDescending(s => s.EventsEntered).ThenBy(s => s.Starts).ThenBy(s => s.Make).ThenBy(s => s.Model), "events-entered")
            };
        }

        private static EventsFinishedStats BuildEventsFinished(
            IEnumerable<PersonAggregator> drivers,
            IEnumerable<PersonAggregator> coDrivers,
            IEnumerable<CarAggregator> cars)
        {
            return new EventsFinishedStats
            {
                Drivers = RankTop10(drivers.Where(s => s.EventsFinished > 0).OrderByDescending(s => s.EventsFinished).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "events-finished"),
                CoDrivers = RankTop10(coDrivers.Where(s => s.EventsFinished > 0).OrderByDescending(s => s.EventsFinished).ThenBy(s => s.Starts).ThenBy(s => s.Surname).ThenBy(s => s.FirstName), "events-finished"),
                Cars = RankTop10Cars(cars.Where(s => s.EventsFinished > 0).OrderByDescending(s => s.EventsFinished).ThenBy(s => s.Starts).ThenBy(s => s.Make).ThenBy(s => s.Model), "events-finished")
            };
        }

        private static List<RankedPerson> RankTop10(IOrderedEnumerable<PersonAggregator> ordered, string category)
        {
            return ordered
                .Take(10)
                .Select((s, i) => new RankedPerson
                {
                    Rank = i + 1,
                    PersonRowKey = s.PersonRowKey,
                    FirstName = s.FirstName,
                    Surname = s.Surname,
                    FlagCode = s.FlagCode,
                    Value = category switch
                    {
                        "overall" => s.OverallWins,
                        "class" => s.ClassWins,
                        "retirements" => s.Retirements,
                        "bogey" => s.BogeyHits,
                        "events-entered" => s.EventsEntered,
                        "events-finished" => s.EventsFinished,
                        _ => 0
                    },
                    Starts = s.Starts,
                    WinRate = s.Starts > 0 ? Math.Round((double)(category switch
                    {
                        "overall" => s.OverallWins,
                        "class" => s.ClassWins,
                        "retirements" => s.Retirements,
                        "bogey" => s.BogeyHits,
                        "events-entered" => s.EventsEntered,
                        "events-finished" => s.EventsFinished,
                        _ => 0
                    }) / s.Starts, 3) : 0,
                    IsLinked = s.IsLinked
                })
                .ToList();
        }

        private static List<RankedCar> RankTop10Cars(IOrderedEnumerable<CarAggregator> ordered, string category)
        {
            return ordered
                .Take(10)
                .Select((s, i) => new RankedCar
                {
                    Rank = i + 1,
                    CarRowKey = s.CarRowKey,
                    VRM = s.VRM,
                    Make = s.Make,
                    Model = s.Model,
                    Value = category switch
                    {
                        "overall" => s.OverallWins,
                        "class" => s.ClassWins,
                        "retirements" => s.Retirements,
                        "bogey" => s.BogeyHits,
                        "events-entered" => s.EventsEntered,
                        "events-finished" => s.EventsFinished,
                        _ => 0
                    },
                    Starts = s.Starts,
                    WinRate = s.Starts > 0 ? Math.Round((double)(category switch
                    {
                        "overall" => s.OverallWins,
                        "class" => s.ClassWins,
                        "retirements" => s.Retirements,
                        "bogey" => s.BogeyHits,
                        "events-entered" => s.EventsEntered,
                        "events-finished" => s.EventsFinished,
                        _ => 0
                    }) / s.Starts, 3) : 0
                })
                .ToList();
        }

        // Helper classes for aggregation
        private class PersonAggregator
        {
            public string PersonRowKey { get; set; } = "";
            public string FirstName { get; set; } = "";
            public string Surname { get; set; } = "";
            public string FlagCode { get; set; } = "";
            public int Starts { get; set; }
            public int OverallWins { get; set; }
            public int ClassWins { get; set; }
            public int Retirements { get; set; }
            public int BogeyHits { get; set; }
            public int EventsEntered { get; set; }
            public int EventsFinished { get; set; }
            public int LastWinYear { get; set; }
            public bool IsLinked { get; set; } = true;
        }

        private class CarAggregator
        {
            public string CarRowKey { get; set; } = "";
            public string VRM { get; set; } = "";
            public string Make { get; set; } = "";
            public string Model { get; set; } = "";
            public int Starts { get; set; }
            public int OverallWins { get; set; }
            public int ClassWins { get; set; }
            public int Retirements { get; set; }
            public int BogeyHits { get; set; }
            public int EventsEntered { get; set; }
            public int EventsFinished { get; set; }
            public int LastWinYear { get; set; }
        }

        // Response DTOs
        public class LeaderboardsResponse
        {
            public CategoryStats Drivers { get; set; } = new();
            public CategoryStats CoDrivers { get; set; } = new();
            public CarCategoryStats Cars { get; set; } = new();
            public WoodenSpoonsStats WoodenSpoons { get; set; } = new();
            public BogeyTimesStats BogeyTimes { get; set; } = new();
            public EventsEnteredStats EventsEntered { get; set; } = new();
            public EventsFinishedStats EventsFinished { get; set; } = new();
            public DateTimeOffset GeneratedAt { get; set; }
        }

        public class CategoryStats
        {
            public List<RankedPerson> OverallWins { get; set; } = new();
            public List<RankedPerson> ClassWins { get; set; } = new();
        }

        public class CarCategoryStats
        {
            public List<RankedCar> OverallWins { get; set; } = new();
            public List<RankedCar> ClassWins { get; set; } = new();
        }

        public class WoodenSpoonsStats
        {
            public List<RankedPerson> Drivers { get; set; } = new();
            public List<RankedPerson> CoDrivers { get; set; } = new();
            public List<RankedCar> Cars { get; set; } = new();
        }

        public class BogeyTimesStats
        {
            public List<RankedPerson> Drivers { get; set; } = new();
            public List<RankedPerson> CoDrivers { get; set; } = new();
            public List<RankedCar> Cars { get; set; } = new();
        }

        public class EventsEnteredStats
        {
            public List<RankedPerson> Drivers { get; set; } = new();
            public List<RankedPerson> CoDrivers { get; set; } = new();
            public List<RankedCar> Cars { get; set; } = new();
        }

        public class EventsFinishedStats
        {
            public List<RankedPerson> Drivers { get; set; } = new();
            public List<RankedPerson> CoDrivers { get; set; } = new();
            public List<RankedCar> Cars { get; set; } = new();
        }

        public class RankedPerson
        {
            public int Rank { get; set; }
            public string PersonRowKey { get; set; } = "";
            public string FirstName { get; set; } = "";
            public string Surname { get; set; } = "";
            public string FlagCode { get; set; } = "";
            public int Value { get; set; }
            public int Starts { get; set; }
            public double WinRate { get; set; }
            public bool IsLinked { get; set; } = true;
        }

        public class RankedCar
        {
            public int Rank { get; set; }
            public string CarRowKey { get; set; } = "";
            public string VRM { get; set; } = "";
            public string Make { get; set; } = "";
            public string Model { get; set; } = "";
            public int Value { get; set; }
            public int Starts { get; set; }
            public double WinRate { get; set; }
        }
    }
}
