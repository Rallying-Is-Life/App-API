using App_API.Models;
using App_API.Utilities;
using System.Collections.Generic;
using System.Linq;

namespace App_API.Services
{
    /// <summary>
    /// Encapsulates the global statistics calculation logic for testing and reuse.
    /// This service is used by both the API fallback and Admin global recomputation.
    /// </summary>
    public class StatisticsCalculationService
    {
        public LeaderboardsResponse Calculate(
            List<(string RallyRowKey, RallyLeaderboardEntity Entry)> allLeaderboardEntries,
            Dictionary<string, EventEntryTableEntity> entryDict,
            Dictionary<string, int> bogeyHitsByEntrant,
            Dictionary<string, (string FirstName, string Surname, string FlagCode)> personCache)
        {
            var driverStats = new Dictionary<string, PersonAggregator>();
            var coDriverStats = new Dictionary<string, PersonAggregator>();
            var carStats = new Dictionary<string, CarAggregator>();

            // Deduplication sets: track (PersonRowKey, RallyId) and (VRM, RallyId) pairs
            var driverRallySeen = new HashSet<(string PersonRowKey, string RallyId)>();
            var coDriverRallySeen = new HashSet<(string PersonRowKey, string RallyId)>();
            var carRallySeen = new HashSet<(string VRM, string RallyId)>();

            foreach (var (rallyRowKey, lb) in allLeaderboardEntries)
            {
                var entryKey = $"{rallyRowKey}_{lb.RowKey}";
                if (!entryDict.TryGetValue(entryKey, out var entry))
                    continue;

                bool driverHasPerson = !string.IsNullOrEmpty(entry.DriverPersonRowKey);
                bool coDriverHasPerson = !string.IsNullOrEmpty(entry.CoDriverPersonRowKey);
                bool carHasVrm = !string.IsNullOrEmpty(entry.VRM);

                // Track whether this is the first time we see this entity in this rally
                bool isFirstDriverInRally = false;
                bool isFirstCoDriverInRally = false;
                bool isFirstCarInRally = false;

                if (driverHasPerson)
                {
                    var driverKey = (entry.DriverPersonRowKey, rallyRowKey);
                    isFirstDriverInRally = !driverRallySeen.Contains(driverKey);
                    if (isFirstDriverInRally) driverRallySeen.Add(driverKey);
                }

                if (coDriverHasPerson)
                {
                    var coDriverKey = (entry.CoDriverPersonRowKey, rallyRowKey);
                    isFirstCoDriverInRally = !coDriverRallySeen.Contains(coDriverKey);
                    if (isFirstCoDriverInRally) coDriverRallySeen.Add(coDriverKey);
                }

                if (carHasVrm)
                {
                    var carKey = (entry.VRM, rallyRowKey);
                    isFirstCarInRally = !carRallySeen.Contains(carKey);
                    if (isFirstCarInRally) carRallySeen.Add(carKey);
                }

                // Driver stats - only aggregate if we have a valid PersonRowKey
                if (driverHasPerson)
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

                // Co-Driver stats - only aggregate if we have a valid PersonRowKey
                if (coDriverHasPerson)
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

                // Car stats (by VRM) - deduplicate by VRM per rally
                if (carHasVrm)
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
                    if (string.IsNullOrEmpty(agg.CarRowKey) && !string.IsNullOrEmpty(entry.CarRowKey))
                    {
                        agg.CarRowKey = entry.CarRowKey;
                    }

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

        // Helper classes for aggregation
        public class PersonAggregator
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
        }

        public class CarAggregator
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

        // Response DTOs (public for API use)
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
