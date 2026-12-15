using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using App_API.Utilities;

namespace App_API.Controllers
{
    public class PersonProfileController : ControllerBase
    {
        private readonly TableClient _peopleClient;
        private readonly TableClient _personIndexClient;
        private readonly TableClient _entriesClient;
        private readonly TableClient _carsClient;
        private readonly TableClient _leaderboardClient;

        public PersonProfileController(TableClientFactory tableFactory)
        {
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
            _personIndexClient = tableFactory.GetClient(TableNames.tblPersonEventIndex);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _carsClient = tableFactory.GetClient(TableNames.tblCars);
            _leaderboardClient = tableFactory.GetClient(TableNames.tblRallyLeaderboard);
        }

        [HttpGet("/profiles/person")]
        [AllowAnonymous]
        public async Task<ActionResult> Get([FromQuery] string id)
        {
            FilterInputValidator.ValidateGuid("id", id);

            // Get person details
            string firstName = "", surname = "", country = "", region = "";
            TableEntity personEntity = null;
            await foreach (var p in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(id), maxPerPage: 1))
            {
                personEntity = p;
                break;
            }
            if (personEntity == null)
                return NotFound();

            firstName = personEntity.GetString("FirstName") ?? "";
            surname = personEntity.GetString("Surname") ?? "";
            country = personEntity.GetString("Country") ?? "";
            region = personEntity.GetString("Region") ?? "";

            var displayNat = !string.IsNullOrEmpty(region) ? region : country;
            var flagCode = FlagHelper.ParseFlagCode(country, region);

            // Get person's events from index
            var events = new List<object>();
            var personIndexEntries = new List<TableEntity>();
            await foreach (var idx in _personIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id)))
            {
                personIndexEntries.Add(idx);
            }

            if (personIndexEntries.Count == 0)
            {
                return Ok(new
                {
                    personRowKey = id,
                    firstName = firstName,
                    surname = surname,
                    nationality = displayNat,
                    flagCode = flagCode,
                    events = events
                });
            }

            // Collect all eventRowKeys for batched entry fetch
            var eventRowKeys = personIndexEntries.Select(idx => idx.RowKey ?? "").Where(rk => !string.IsNullOrEmpty(rk)).Distinct().ToList();

            // Batch fetch entries
            var entries = await FetchEntriesBatch(eventRowKeys);

            // Collect rallyRowKeys for batched leaderboard fetch
            var rallyRowKeys = new HashSet<string>();
            foreach (var entry in entries.Values)
            {
                if (!string.IsNullOrEmpty(entry.PartitionKey))
                    rallyRowKeys.Add(entry.PartitionKey);
            }

            // Batch fetch leaderboard entries
            var leaderboardEntries = await FetchLeaderboardBatch(rallyRowKeys, eventRowKeys);

            // Collect carRowKeys for batched car fetch (only for entries with empty VRM)
            var carRowKeys = new HashSet<string>();
            foreach (var entry in entries.Values)
            {
                var carVrm = entry.GetString("VRM") ?? "";
                if (string.IsNullOrEmpty(carVrm))
                {
                    var carRowKey = entry.GetString("CarRowKey") ?? "";
                    if (!string.IsNullOrEmpty(carRowKey))
                        carRowKeys.Add(carRowKey);
                }
            }

            // Batch fetch cars
            var cars = await FetchCarsBatch(carRowKeys);

            // Collect partner person RowKeys for batched people fetch
            var partnerRowKeys = new HashSet<string>();
            foreach (var idx in personIndexEntries)
            {
                var role = idx.GetString("Role") ?? "";
                var eventRowKey = idx.RowKey ?? "";
                if (entries.TryGetValue(eventRowKey, out var entry))
                {
                    if (role.Equals("Driver", StringComparison.OrdinalIgnoreCase))
                    {
                        var coDriverRowKey = entry.GetString("CoDriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(coDriverRowKey))
                            partnerRowKeys.Add(coDriverRowKey);
                    }
                    else if (role.Equals("CoDriver", StringComparison.OrdinalIgnoreCase))
                    {
                        var driverRowKey = entry.GetString("DriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(driverRowKey))
                            partnerRowKeys.Add(driverRowKey);
                    }
                }
            }

            // Batch fetch partner people
            var partnerPeople = await FetchPeopleByRowKeysBatch(partnerRowKeys);

            // Build events list using batched data
            foreach (var idx in personIndexEntries)
            {
                var eventRowKey = idx.RowKey ?? "";
                var role = idx.GetString("Role") ?? "";
                var eventYear = idx.GetInt32("EventYear") ?? 0;
                var eventName = idx.GetString("EventName") ?? "";

                // Get entry details from batched data
                string carMake = "", carModel = "", carVrm = "", partnerName = "";
                string rallyRowKey = "";
                string status = "";
                int? overallPosition = null;
                int? classPosition = null;

                if (entries.TryGetValue(eventRowKey, out var entry))
                {
                    rallyRowKey = entry.PartitionKey ?? "";
                    carMake = entry.GetString("CarMake") ?? "";
                    carModel = entry.GetString("CarModel") ?? "";
                    carVrm = entry.GetString("VRM") ?? "";

                    // Fallback: if entry VRM is empty, get from batched cars
                    if (string.IsNullOrEmpty(carVrm))
                    {
                        var carRowKey = entry.GetString("CarRowKey") ?? "";
                        if (!string.IsNullOrEmpty(carRowKey) && cars.TryGetValue(carRowKey, out var carVrmFromBatch))
                        {
                            carVrm = carVrmFromBatch;
                        }
                    }

                    // Get leaderboard data from batched data

                    if (!string.IsNullOrEmpty(rallyRowKey) &&
                        leaderboardEntries.TryGetValue($"{rallyRowKey}_{eventRowKey}", out var lb))
                    {
                        status = lb.GetString("Status") ?? "";
                        if (string.Equals(status, "Finished", StringComparison.OrdinalIgnoreCase))
                        {
                            overallPosition = lb.GetInt32("OverallPosition");
                            classPosition = lb.GetInt32("ClassPosition");
                        }
                    }

                    // Get partner name from batched people
                    if (role.Equals("Driver", StringComparison.OrdinalIgnoreCase))
                    {
                        var coDriverRowKey = entry.GetString("CoDriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(coDriverRowKey) &&
                            partnerPeople.TryGetValue(coDriverRowKey, out var coDriver))
                        {
                            partnerName = $"{coDriver.FirstName} {coDriver.Surname}".Trim();
                        }
                    }
                    else if (role.Equals("CoDriver", StringComparison.OrdinalIgnoreCase))
                    {
                        var driverRowKey = entry.GetString("DriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(driverRowKey) &&
                            partnerPeople.TryGetValue(driverRowKey, out var driver))
                        {
                            partnerName = $"{driver.FirstName} {driver.Surname}".Trim();
                        }
                    }
                }

                events.Add(new
                {
                    year = eventYear,
                    rallyName = eventName,
                    rallyRowKey = rallyRowKey,
                    role = role,
                    partnerName = partnerName,
                    carMake = carMake,
                    carModel = carModel,
                    carVrm = carVrm,
                    status = status,
                    overallPosition = overallPosition,
                    classPosition = classPosition
                });
            }

            // Sort events by year descending, then rally name
            events = events.OrderByDescending(e => ((dynamic)e).year).ThenBy(e => ((dynamic)e).rallyName).ToList();

            return Ok(new
            {
                personRowKey = id,
                firstName = firstName,
                surname = surname,
                nationality = displayNat,
                flagCode = flagCode,
                events = events
            });
        }

        /// <summary>
        /// Batch fetches event entries by RowKey (eventRowKey) using chunked OR filters.
        /// Returns a dictionary keyed by eventRowKey for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, TableEntity>> FetchEntriesBatch(IEnumerable<string> eventRowKeys)
        {
            var result = new Dictionary<string, TableEntity>(StringComparer.OrdinalIgnoreCase);
            var keys = eventRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (keys.Count == 0)
                return result;

            const int batchSize = 50;

            for (int i = 0; i < keys.Count; i += batchSize)
            {
                var batch = keys.Skip(i).Take(batchSize).ToList();
                var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                await foreach (var entity in _entriesClient.QueryAsync<TableEntity>(filter: filter))
                {
                    result[entity.RowKey] = entity;
                }
            }

            return result;
        }

        /// <summary>
        /// Batch fetches leaderboard entities by composite key (rallyRowKey + eventRowKey).
        /// Returns a dictionary keyed by "{rallyRowKey}_{eventRowKey}".
        /// </summary>
        private async Task<Dictionary<string, TableEntity>> FetchLeaderboardBatch(IEnumerable<string> rallyRowKeys, IEnumerable<string> eventRowKeys)
        {
            var result = new Dictionary<string, TableEntity>(StringComparer.OrdinalIgnoreCase);
            var rallyKeys = rallyRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            var eventKeys = eventRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();

            if (rallyKeys.Count == 0 || eventKeys.Count == 0)
                return result;

            // For each rally, batch fetch its entrant leaderboard entries
            foreach (var rallyKey in rallyKeys)
            {
                const int batchSize = 50;

                for (int i = 0; i < eventKeys.Count; i += batchSize)
                {
                    var batch = eventKeys.Skip(i).Take(batchSize).ToList();
                    var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                    var filter = ODataFilter.And(ODataFilter.PartitionKeyEq(rallyKey), ODataFilter.Or(rowKeyFilters.ToArray()));

                    await foreach (var entity in _leaderboardClient.QueryAsync<TableEntity>(filter: filter))
                    {
                        result[$"{entity.PartitionKey}_{entity.RowKey}"] = entity;
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Batch fetches cars by RowKey using chunked OR filters.
        /// Returns a dictionary keyed by carRowKey.
        /// </summary>
        private async Task<Dictionary<string, string>> FetchCarsBatch(IEnumerable<string> carRowKeys)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keys = carRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (keys.Count == 0)
                return result;

            const int batchSize = 50;

            for (int i = 0; i < keys.Count; i += batchSize)
            {
                var batch = keys.Skip(i).Take(batchSize).ToList();
                var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                await foreach (var entity in _carsClient.QueryAsync<TableEntity>(filter: filter))
                {
                    var vrm = entity.GetString("VRM") ?? "";
                    result[entity.RowKey] = vrm;
                }
            }

            return result;
        }

        /// <summary>
        /// Batch fetches person details (FirstName, Surname) by RowKey using chunked OR filters.
        /// Returns a dictionary keyed by personRowKey for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, (string FirstName, string Surname)>> FetchPeopleByRowKeysBatch(IEnumerable<string> personRowKeys)
        {
            var result = new Dictionary<string, (string FirstName, string Surname)>(StringComparer.OrdinalIgnoreCase);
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
                    result[entity.RowKey] = (firstName, surname);
                }
            }

            return result;
        }
    }
}