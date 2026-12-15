using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Azure.Data.Tables;
using System.Collections.Generic;
using System.Linq;
using App_API.Utilities;

namespace App_API.Controllers
{
    [Route("statistics")]
    [AllowAnonymous]
    public class StatisticsController : ControllerBase
    {
        private readonly TableClient _rallyClient;
        private readonly TableClient _leaderboardClient;
        private readonly TableClient _entriesClient;
        private readonly TableClient _stageResultsClient;
        private readonly TableClient _peopleClient;
        private readonly TableClient _carsClient;
        private readonly IMemoryCache _cache;
        private readonly ILogger<StatisticsController> _logger;

        private const string CacheKey = "statistics:leaderboards";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        public StatisticsController(
            TableClientFactory tableFactory,
            IMemoryCache cache,
            ILogger<StatisticsController> logger)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _leaderboardClient = tableFactory.GetClient(TableNames.tblRallyLeaderboard);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _stageResultsClient = tableFactory.GetClient(TableNames.tblStageResults);
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
            _carsClient = tableFactory.GetClient(TableNames.tblCars);
            _cache = cache;
            _logger = logger;
        }

        [HttpGet("leaderboards")]
        public async Task<IActionResult> GetLeaderboards()
        {
            if (_cache.TryGetValue(CacheKey, out LeaderboardsResponse? cached))
            {
                _logger.LogDebug("Returning cached leaderboards");
                return Ok(cached);
            }

            _logger.LogInformation("Computing leaderboards from table storage");

            // 1. Get all rally RowKeys
            var rallyRowKeys = new List<string>();
            await foreach (var rally in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 500))
            {
                rallyRowKeys.Add(rally.RowKey);
            }

            if (rallyRowKeys.Count == 0)
            {
                return Ok(new LeaderboardsResponse
                {
                    Drivers = new CategoryStats(),
                    CoDrivers = new CategoryStats(),
                    Cars = new CarCategoryStats(),
                    WoodenSpoons = new WoodenSpoonsStats(),
                    BogeyTimes = new BogeyTimesStats(),
                    GeneratedAt = DateTimeOffset.UtcNow
                });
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
                var empty = new LeaderboardsResponse
                {
                    Drivers = new CategoryStats(),
                    CoDrivers = new CategoryStats(),
                    Cars = new CarCategoryStats(),
                    WoodenSpoons = new WoodenSpoonsStats(),
                    BogeyTimes = new BogeyTimesStats(),
                    GeneratedAt = DateTimeOffset.UtcNow
                };
                _cache.Set(CacheKey, empty, CacheTtl);
                return Ok(empty);
            }

            // 3. Fetch all event entries for these leaderboard entries - BATCH FETCH
            var entryDict = new Dictionary<string, EventEntryTableEntity>(); // key: {rallyRowKey}_{entrantId}
            var entrantIdsByRally = allLeaderboardEntries
                .GroupBy(x => x.RallyRowKey)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Entry.RowKey).ToList());

            foreach (var (rallyRowKey, entrantIds) in entrantIdsByRally)
            {
                var entries = await FetchEntriesBatch(rallyRowKey, entrantIds);
                foreach (var kvp in entries)
                {
                    entryDict[$"{rallyRowKey}_{kvp.Key}"] = kvp.Value;
                }
            }

            // 4. Fetch all stage results for bogey time hits (SKIPPED - table query issues in dev)
            // TODO: Re-enable when tblStageResults query works reliably
            var bogeyHitsByEntrant = new Dictionary<string, int>(); // key: {rallyRowKey}_{entrantId}
            _logger.LogInformation("Skipping bogey time query for statistics");

            // 5. Fetch people for flag codes - BATCH FETCH
            var personRowKeys = new HashSet<string>();
            foreach (var entry in entryDict.Values)
            {
                if (!string.IsNullOrEmpty(entry.DriverPersonRowKey)) personRowKeys.Add(entry.DriverPersonRowKey);
                if (!string.IsNullOrEmpty(entry.CoDriverPersonRowKey)) personRowKeys.Add(entry.CoDriverPersonRowKey);
            }

            var personCache = await FetchPeopleBatch(personRowKeys);

            // 6. Aggregate statistics
            var driverStats = new Dictionary<string, PersonAggregator>(); // key: personRowKey
            var coDriverStats = new Dictionary<string, PersonAggregator>();
            var carStats = new Dictionary<string, CarAggregator>(); // key: VRM

            foreach (var (rallyRowKey, lb) in allLeaderboardEntries)
            {
                var entryKey = $"{rallyRowKey}_{lb.RowKey}";
                if (!entryDict.TryGetValue(entryKey, out var entry))
                    continue;

                // Driver stats
                if (!string.IsNullOrEmpty(entry.DriverPersonRowKey))
                {
                    var agg = driverStats.GetValueOrDefault(entry.DriverPersonRowKey);
                    if (agg == null)
                    {
                        personCache.TryGetValue(entry.DriverPersonRowKey, out var person);
                        agg = new PersonAggregator
                        {
                            PersonRowKey = entry.DriverPersonRowKey,
                            FirstName = person.FirstName,
                            Surname = person.Surname,
                            FlagCode = person.FlagCode
                        };
                        driverStats[entry.DriverPersonRowKey] = agg;
                    }
                    agg.Starts++;
                    agg.EventsEntered++;
                    if (lb.Status == "Finished") agg.EventsFinished++;
                    if (lb.OverallPosition == 1) agg.OverallWins++;
                    if (lb.ClassPosition == 1) agg.ClassWins++;
                    if (lb.Status != "Finished") agg.Retirements++;
                    var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                    agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                }
                else if (!string.IsNullOrEmpty(entry.DriverName))
                {
                    // Fallback: use DriverName as key (no personRowKey)
                    var nameKey = $"name_{entry.DriverName}";
                    var agg = driverStats.GetValueOrDefault(nameKey);
                    if (agg == null)
                    {
                        agg = new PersonAggregator
                        {
                            PersonRowKey = nameKey,
                            FirstName = entry.DriverName.Split(' ')[0],
                            Surname = entry.DriverName.Split(' ').Length > 1 ? entry.DriverName.Split(' ')[1] : "",
                            FlagCode = FlagHelper.ParseFlagCode(entry.DriverNat, "")
                        };
                        driverStats[nameKey] = agg;
                    }
                    agg.Starts++;
                    agg.EventsEntered++;
                    if (lb.Status == "Finished") agg.EventsFinished++;
                    if (lb.OverallPosition == 1) agg.OverallWins++;
                    if (lb.ClassPosition == 1) agg.ClassWins++;
                    if (lb.Status != "Finished") agg.Retirements++;
                    var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                    agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                }

                // Co-Driver stats
                if (!string.IsNullOrEmpty(entry.CoDriverPersonRowKey))
                {
                    var agg = coDriverStats.GetValueOrDefault(entry.CoDriverPersonRowKey);
                    if (agg == null)
                    {
                        personCache.TryGetValue(entry.CoDriverPersonRowKey, out var person);
                        agg = new PersonAggregator
                        {
                            PersonRowKey = entry.CoDriverPersonRowKey,
                            FirstName = person.FirstName,
                            Surname = person.Surname,
                            FlagCode = person.FlagCode
                        };
                        coDriverStats[entry.CoDriverPersonRowKey] = agg;
                    }
                    agg.Starts++;
                    agg.EventsEntered++;
                    if (lb.Status == "Finished") agg.EventsFinished++;
                    if (lb.OverallPosition == 1) agg.OverallWins++;
                    if (lb.ClassPosition == 1) agg.ClassWins++;
                    if (lb.Status != "Finished") agg.Retirements++;
                    var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                    agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                }
                else if (!string.IsNullOrEmpty(entry.CoDriverName))
                {
                    var nameKey = $"name_{entry.CoDriverName}";
                    var agg = coDriverStats.GetValueOrDefault(nameKey);
                    if (agg == null)
                    {
                        agg = new PersonAggregator
                        {
                            PersonRowKey = nameKey,
                            FirstName = entry.CoDriverName.Split(' ')[0],
                            Surname = entry.CoDriverName.Split(' ').Length > 1 ? entry.CoDriverName.Split(' ')[1] : "",
                            FlagCode = FlagHelper.ParseFlagCode(entry.CoDriverNat, "")
                        };
                        coDriverStats[nameKey] = agg;
                    }
                    agg.Starts++;
                    agg.EventsEntered++;
                    if (lb.Status == "Finished") agg.EventsFinished++;
                    if (lb.OverallPosition == 1) agg.OverallWins++;
                    if (lb.ClassPosition == 1) agg.ClassWins++;
                    if (lb.Status != "Finished") agg.Retirements++;
                    var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                    agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                }

                // Car stats (by VRM)
                if (!string.IsNullOrEmpty(entry.VRM))
                {
                    var agg = carStats.GetValueOrDefault(entry.VRM);
                    if (agg == null)
                    {
                        agg = new CarAggregator
                        {
                            VRM = entry.VRM,
                            Make = entry.CarMake,
                            Model = entry.CarModel,
                            CarRowKey = entry.CarRowKey
                        };
                        carStats[entry.VRM] = agg;
                    }
                    // Update CarRowKey if we have a better one (first non-empty wins)
                    if (string.IsNullOrEmpty(agg.CarRowKey) && !string.IsNullOrEmpty(entry.CarRowKey))
                    {
                        agg.CarRowKey = entry.CarRowKey;
                    }
                    agg.Starts++;
                    agg.EventsEntered++;
                    if (lb.Status == "Finished") agg.EventsFinished++;
                    if (lb.OverallPosition == 1) agg.OverallWins++;
                    if (lb.ClassPosition == 1) agg.ClassWins++;
                    if (lb.Status != "Finished") agg.Retirements++;
                    var bogeyKey = $"{rallyRowKey}_{lb.RowKey}";
                    agg.BogeyHits += bogeyHitsByEntrant.GetValueOrDefault(bogeyKey, 0);
                }
            }

            // 7. Build response
            var response = new LeaderboardsResponse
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

            _cache.Set(CacheKey, response, CacheTtl);
            return Ok(response);
        }

        /// <summary>
        /// Batch fetches event entries for the given entrantIds in a single PartitionKey with chunked OR filters on RowKey.
        /// Returns a dictionary keyed by entrantId (RowKey) for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, EventEntryTableEntity>> FetchEntriesBatch(string partitionKey, IEnumerable<string> entrantIds)
        {
            var result = new Dictionary<string, EventEntryTableEntity>(StringComparer.OrdinalIgnoreCase);
            var keys = entrantIds.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (keys.Count == 0)
                return result;

            // Azure Table Storage filter length limit ~2KB. RowKey values are GUIDs (~36 chars).
            // Each "RowKey eq 'guid'" is ~44 chars. With " or " separators (~4 chars),
            // we can fit roughly 50 keys per filter safely.
            const int batchSize = 50;

            for (int i = 0; i < keys.Count; i += batchSize)
            {
                var batch = keys.Skip(i).Take(batchSize).ToList();
                var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                var filter = ODataFilter.And(ODataFilter.PartitionKeyEq(partitionKey), ODataFilter.Or(rowKeyFilters.ToArray()));

                await foreach (var entity in _entriesClient.QueryAsync<EventEntryTableEntity>(filter: filter))
                {
                    result[entity.RowKey] = entity;
                }
            }

            return result;
        }

        /// <summary>
        /// Batch fetches person details (FirstName, Surname, Country, Region) by RowKey using chunked OR filters.
        /// Returns a dictionary keyed by personRowKey for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, (string FirstName, string Surname, string FlagCode)>> FetchPeopleBatch(IEnumerable<string> personRowKeys)
        {
            var result = new Dictionary<string, (string FirstName, string Surname, string FlagCode)>(StringComparer.OrdinalIgnoreCase);
            var keys = personRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (keys.Count == 0)
                return result;

            const int batchSize = 50;

            for (int i = 0; i < keys.Count; i += batchSize)
            {
                var batch = keys.Skip(i).Take(batchSize).ToList();
                var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                await foreach (var entity in _peopleClient.QueryAsync<TableEntity>(filter: filter))
                {
                    var firstName = entity.GetString("FirstName") ?? "";
                    var surname = entity.GetString("Surname") ?? "";
                    var country = entity.GetString("Country") ?? "";
                    var region = entity.GetString("Region") ?? "";
                    var flagCode = FlagHelper.ParseFlagCode(country, region);
                    result[entity.RowKey] = (firstName, surname, flagCode);
                }
            }

            return result;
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
                    }) / s.Starts, 3) : 0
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
                    VRM = s.VRM,
                    Make = s.Make,
                    Model = s.Model,
                    CarRowKey = s.CarRowKey,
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

        // REMOVED: GetPrimaryValue method - no longer needed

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
            public int LastWinYear { get; set; } // Not tracked yet, could be added
        }

        private class CarAggregator
        {
            public string VRM { get; set; } = "";
            public string Make { get; set; } = "";
            public string Model { get; set; } = "";
            public string CarRowKey { get; set; } = "";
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
            public int Value { get; set; } // wins, retirements, or bogey hits
            public int Starts { get; set; }
            public double WinRate { get; set; }
        }

        public class RankedCar
        {
            public int Rank { get; set; }
            public string VRM { get; set; } = "";
            public string Make { get; set; } = "";
            public string Model { get; set; } = "";
            public string CarRowKey { get; set; } = "";
            public int Value { get; set; }
            public int Starts { get; set; }
            public double WinRate { get; set; }
        }
    }
}