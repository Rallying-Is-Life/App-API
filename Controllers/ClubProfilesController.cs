using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    [AllowAnonymous]
    public class ClubProfilesController : ControllerBase
    {
        private readonly TableClient _clubClient;
        private readonly TableClient _clubIndexClient;
        private readonly TableClient _rallyClient;

        public ClubProfilesController(TableClientFactory tableFactory)
        {
            _clubClient = tableFactory.GetClient(TableNames.tblClubDetails);
            _clubIndexClient = tableFactory.GetClient(TableNames.tblClubRallyIndex);
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
        }

        [HttpGet("profiles/club")]
        [AllowAnonymous]
        public async Task<ActionResult<ClubProfile>> GetClubProfile([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id)) return BadRequest("id required");
            ClubTableEntity? club = null;
            await foreach (var c in _clubClient.QueryAsync<ClubTableEntity>(maxPerPage: 100))
            {
                if (c.RowKey == id) { club = c; break; }
            }
            if (club == null) return NotFound();
            var rallies = new List<RallyLink>();
            await foreach (var entry in _clubIndexClient.QueryAsync<TableEntity>(maxPerPage: 100))
            {
                if (entry.PartitionKey == id)
                {
                    string rallyRowKey = entry.RowKey ?? id;
                    string rallyName = rallyRowKey;
                    int rallyYear = 0;
                    await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 100))
                    {
                        if (r.RowKey == rallyRowKey) { rallyName = r.EventName; rallyYear = r.Year; break; }
                    }
                    rallies.Add(new RallyLink
                    {
                        RallyRowKey = rallyRowKey,
                        RallyName = rallyName,
                        EventDate = DateTime.Now,
                        Year = rallyYear
                    });
                }
            }
            return Ok(new ClubProfile
            {
                ClubName = club.ClubName,
                Website = club.Website,
                LogoUrl = club.LogoUrl,
                Rallies = rallies.OrderByDescending(r => r.EventDate).ToList()
            });
        }
    }
}
