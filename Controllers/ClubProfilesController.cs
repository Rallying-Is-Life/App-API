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
            var rallyRowKeys = new List<string>();
            await foreach (var entry in _clubIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id)))
            {
                if (!string.IsNullOrEmpty(entry.RowKey))
                    rallyRowKeys.Add(entry.RowKey);
            }

            // Batch fetch all rallies in one query per partition (each rally is its own partition)
            // Use composite key batch fetch since each rally has different PartitionKey
            var rallyKeys = rallyRowKeys.Select(rk => (PartitionKey: rk, RowKey: rk)).ToList();
            var rallyEntities = await _batchService.BatchFetchByCompositeKeysAsync<RallyTableEntity>(
                TableNames.tblRallyDetails, rallyKeys);

            var rallies = new List<RallyLink>();
            foreach (var rallyRowKey in rallyRowKeys)
            {
                var rallyName = rallyRowKey;
                int rallyYear = 0;

                var compositeKey = $"{rallyRowKey}_{rallyRowKey}";
                if (rallyEntities.TryGetValue(compositeKey, out var rallyEntity))
                {
                    rallyName = rallyEntity.EventName ?? rallyRowKey;
                    rallyYear = rallyEntity.Year;
                }

                rallies.Add(new RallyLink
                {
                    RallyRowKey = rallyRowKey,
                    RallyName = rallyName,
                    EventDate = rallyEntity?.EventDate ?? DateTime.Now,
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
