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

            await foreach (var idx in _personIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id)))
            {
                var eventRowKey = idx.RowKey ?? "";
                var role = idx.GetString("Role") ?? "";
                var eventYear = idx.GetInt32("EventYear") ?? 0;
                var eventName = idx.GetString("EventName") ?? "";

                // Get entry details for car info and partner
                string carMake = "", carModel = "", carVrm = "", partnerName = "";
                string rallyRowKey = "";

                FilterInputValidator.ValidateGuid("eventRowKey", eventRowKey);
                await foreach (var entry in _entriesClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(eventRowKey)))
                {
                    rallyRowKey = entry.PartitionKey ?? "";
                    carMake = entry.GetString("CarMake") ?? "";
                    carModel = entry.GetString("CarModel") ?? "";
                    carVrm = entry.GetString("VRM") ?? "";

                    // Fallback: if entry VRM is empty, get from tblCars via CarRowKey
                    if (string.IsNullOrEmpty(carVrm))
                    {
                        var carRowKey = entry.GetString("CarRowKey") ?? "";
                        if (!string.IsNullOrEmpty(carRowKey))
                        {
                            FilterInputValidator.ValidateGuid("carRowKey", carRowKey);
                            await foreach (var car in _carsClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(carRowKey), maxPerPage: 1))
                            {
                                carVrm = car.GetString("VRM") ?? "";
                                break;
                            }
                        }
                    }

                    // Get leaderboard data for this entrant
                    string status = "";
                    int? overallPosition = null;
                    int? classPosition = null;

                    if (!string.IsNullOrEmpty(rallyRowKey))
                    {
                        FilterInputValidator.ValidateGuid("rallyRowKey", rallyRowKey);
                        FilterInputValidator.ValidateGuid("eventRowKey", eventRowKey);
                        await foreach (var lb in _leaderboardClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyAndRowKey(rallyRowKey, eventRowKey), maxPerPage: 1))
                        {
                            status = lb.GetString("Status") ?? "";
                            // Only return positions for finishers
                            if (string.Equals(status, "Finished", StringComparison.OrdinalIgnoreCase))
                            {
                                overallPosition = lb.GetInt32("OverallPosition");
                                classPosition = lb.GetInt32("ClassPosition");
                            }
                            break;
                        }
                    }

                    if (role.Equals("Driver", StringComparison.OrdinalIgnoreCase))
                    {
                        var coDriverRowKey = entry.GetString("CoDriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(coDriverRowKey))
                        {
                            FilterInputValidator.ValidateGuid("coDriverRowKey", coDriverRowKey);
                            TableEntity coDriverEntity = null;
                            await foreach (var p in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(coDriverRowKey), maxPerPage: 1))
                            {
                                coDriverEntity = p;
                                break;
                            }
                            if (coDriverEntity != null)
                            {
                                partnerName = $"{coDriverEntity.GetString("FirstName") ?? ""} {coDriverEntity.GetString("Surname") ?? ""}".Trim();
                            }
                        }
                    }
                    else if (role.Equals("CoDriver", StringComparison.OrdinalIgnoreCase))
                    {
                        var driverRowKey = entry.GetString("DriverPersonRowKey") ?? "";
                        if (!string.IsNullOrEmpty(driverRowKey))
                        {
                            FilterInputValidator.ValidateGuid("driverRowKey", driverRowKey);
                            TableEntity driverEntity = null;
                            await foreach (var p in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(driverRowKey), maxPerPage: 1))
                            {
                                driverEntity = p;
                                break;
                            }
                            if (driverEntity != null)
                            {
                                partnerName = $"{driverEntity.GetString("FirstName") ?? ""} {driverEntity.GetString("Surname") ?? ""}".Trim();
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

                    break; // Only one entry per eventRowKey
                }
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
    }
}
