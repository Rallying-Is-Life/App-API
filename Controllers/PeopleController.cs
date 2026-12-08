using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using RallyingIsLife.Common.Utilities;

namespace App_API.Controllers
{
    [AllowAnonymous]
    [Route("people")]
    public class PeopleController : ControllerBase
    {
        private readonly TableClient _personIndexClient;
        private readonly TableClient _peopleClient;

        public PeopleController(TableClientFactory tableFactory)
        {
            _personIndexClient = tableFactory.GetClient(TableNames.tblPersonEventIndex);
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
        }

        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] string type = null, [FromQuery] string role = null)
        {
            var q = (type ?? role ?? "").ToLower(); // directory search enabled
            var filterRole = q.Contains("co") || q.Contains("codriver") ? "CoDriver" : "Driver";
            FilterInputValidator.ValidateRole("filterRole", filterRole);

            // Group by personRowKey (PartitionKey) and count events
            var personEventCounts = new Dictionary<string, int>();
            await foreach (var e in _personIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.Eq("Role", filterRole)))
            {
                var personRowKey = e.PartitionKey;
                if (personEventCounts.ContainsKey(personRowKey))
                    personEventCounts[personRowKey]++;
                else
                    personEventCounts[personRowKey] = 1;
            }

            var people = new List<object>();
            foreach (var kvp in personEventCounts)
            {
                var personRowKey = kvp.Key;
                var eventCount = kvp.Value;
                string first = "", surname = "", country = "", region = "";
                FilterInputValidator.ValidateGuid("personRowKey", personRowKey);
                await foreach (var p in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(personRowKey)))
                {
                    first = p["FirstName"]?.ToString() ?? "";
                    surname = p["Surname"]?.ToString() ?? "";
                    country = p["Country"]?.ToString() ?? "";
                    region = p["Region"]?.ToString() ?? "";
                }
                string flagCode = FlagHelper.ParseFlagCode(country, region);
                people.Add(new { personRowKey, firstName = first, surname, country = country, region = region, role = filterRole, eventCount = eventCount, flagCode = flagCode });
            }

            return Ok(new { query = type ?? role, filterRole, count = people.Count, items = people });
        }
    }
}
