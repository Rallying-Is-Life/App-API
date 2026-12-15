using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;
using App_API.Utilities;

namespace App_API.Controllers
{
    [AllowAnonymous]
    public class ClubProfilesController : ControllerBase
    {
        private readonly TableClient _clubClient;
        private readonly TableClient _clubIndexClient;
        private readonly TableClient _rallyClient;
        private readonly TableStorageBatchService _batchService;

        public ClubProfilesController(TableClientFactory tableFactory, TableStorageBatchService batchService)
        {
            _clubClient = tableFactory.GetClient(TableNames.tblClubDetails);
            _clubIndexClient = tableFactory.GetClient(TableNames.tblClubRallyIndex);
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _batchService = batchService;
        }

        [HttpGet("profiles/club")]
        [AllowAnonymous]
        public async Task<ActionResult<ClubProfile>> GetClubProfile([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id)) return BadRequest("id required");

            // Point query for club (single entity)
            var clubResp = await _clubClient.GetEntityIfExistsAsync<ClubTableEntity>("clubOverview", id);
            if (!clubResp.HasValue) return NotFound();
            var club = clubResp.Value;

            // Get all rally RowKeys from club index
            var rallyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var entry in _clubIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id)))
            {
                if (!string.IsNullOrEmpty(entry.RowKey))
                    rallyIds.Add(entry.RowKey);
            }

            // Fetch all rallies once and build lookup by RowKey (like RecoveryProfilesController does)
            var rallyEntities = new Dictionary<string, RallyTableEntity>(StringComparer.OrdinalIgnoreCase);
            await foreach (var rally in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 500))
            {
                if (!string.IsNullOrEmpty(rally.RowKey) && rallyIds.Contains(rally.RowKey))
                {
                    rallyEntities[rally.RowKey] = rally;
                }
            }

            var rallies = new List<RallyLink>();
            foreach (var rallyRowKey in rallyIds)
            {
                var rallyName = rallyRowKey;
                int rallyYear = 0;
                DateTimeOffset eventDate = DateTime.Now;

                if (rallyEntities.TryGetValue(rallyRowKey, out var rallyEntity))
                {
                    rallyName = rallyEntity.EventName ?? rallyRowKey;
                    rallyYear = rallyEntity.Year;
                    eventDate = rallyEntity.EventDate;
                }

                rallies.Add(new RallyLink
                {
                    RallyRowKey = rallyRowKey,
                    RallyName = rallyName,
                    EventDate = eventDate,
                    Year = rallyYear
                });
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
