using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;
using App_API.Utilities;

namespace App_API.Controllers
{
    public class RecoveryProfilesController : ControllerBase
    {
        private readonly TableClient _unitClient;
        private readonly TableClient _stageClient;
        private readonly TableClient _stageIndexClient;
        private readonly TableClient _rallyClient;
        private readonly TableStorageBatchService _batchService;

        public RecoveryProfilesController(TableClientFactory tableFactory, TableStorageBatchService batchService)
        {
            _unitClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
            _stageClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _stageIndexClient = tableFactory.GetClient("tblStageRescueRecoveryIndex");
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _batchService = batchService;
        }

        [HttpGet("profiles/recovery")]
        [AllowAnonymous]
        public async Task<ActionResult<RescueRecoveryProfile>> GetRecoveryProfile([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id)) return BadRequest("id required");
            var profile = new RescueRecoveryProfile { Name = id, Events = new List<StagePointLink>() };

            // Point query for unit (single entity)
            var unitResp = await _unitClient.GetEntityIfExistsAsync<RescueUnitEntity>("recoveryUnit", id);
            if (unitResp.HasValue)
            {
                profile.Name = unitResp.Value.Name ?? id;
                profile.Website = unitResp.Value.Website;
            }

            // Get all stage index entries for this unit
            var stageIndexEntries = new List<TableEntity>();
            await foreach (var entity in _stageIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id)))
            {
                stageIndexEntries.Add(entity);
            }

            // Collect all stage RowKeys and rallyIds for batch fetch
            var stageRowKeys = new List<string>();
            var rallyIds = new HashSet<string>();

            foreach (var entity in stageIndexEntries)
            {
                var stageRowKey = entity.RowKey ?? string.Empty;
                if (!string.IsNullOrEmpty(stageRowKey))
                    stageRowKeys.Add(stageRowKey);

                // Parse rallyId from stageRowKey (format: {rallyId}-{stageNum})
                var parts = stageRowKey.Split('-');
                if (parts.Length > 1)
                {
                    var rallyId = string.Join("-", parts.Take(parts.Length - 1));
                    rallyIds.Add(rallyId);
                }
                else
                {
                    rallyIds.Add(stageRowKey);
                }
            }

            // Batch fetch stages (cross-partition: each stage has its own PartitionKey = rallyId)
            var stageKeys = stageRowKeys.Select(rk =>
            {
                var parts = rk.Split('-');
                var pk = parts.Length > 1 ? string.Join("-", parts.Take(parts.Length - 1)) : rk;
                return (PartitionKey: pk, RowKey: rk);
            }).ToList();
            var stageEntities = await _batchService.BatchFetchByCompositeKeysAsync<TableEntity>(
                TableNames.tblRallyStages, stageKeys);

            // Fetch rally details using point queries (like RescueProfilesController does)
            var rallyEntities = new Dictionary<string, RallyTableEntity>();
            foreach (var rallyId in rallyIds)
            {
                var rallyResp = await _rallyClient.GetEntityIfExistsAsync<RallyTableEntity>(rallyId, rallyId);
                if (rallyResp.HasValue)
                {
                    rallyEntities[rallyId] = rallyResp.Value;
                }
            }

            // Build events using batched data
            foreach (var entity in stageIndexEntries)
            {
                var stageRowKey = entity.RowKey ?? string.Empty;
                string stageName = stageRowKey;

                var stageCompositeKey = stageRowKey; // Will be resolved below
                var parts = stageRowKey.Split('-');
                string rallyId = parts.Length > 1 ? string.Join("-", parts.Take(parts.Length - 1)) : stageRowKey;
                int stageNum = parts.Length > 1 ? int.TryParse(parts.Last(), out var n) ? n : 0 : 0;

                // Get stage name from batched stage entities
                var stageCompositeKeyFull = $"{rallyId}_{stageRowKey}";
                if (stageEntities.TryGetValue(stageCompositeKeyFull, out var stageEntity))
                {
                    stageName = stageEntity.GetString("StageName") ?? stageEntity.RowKey ?? stageName;
                }

                // Get rally details from batched rally entities
                string eventName = rallyId;
                int year = 0;
                if (rallyEntities.TryGetValue(rallyId, out var rallyEntity))
                {
                    eventName = rallyEntity.EventName ?? rallyId;
                    year = rallyEntity.Year;
                }

                profile.Events.Add(new StagePointLink
                {
                    PointType = entity.GetString("PointType") ?? "",
                    StageName = stageName,
                    StageNumber = stageNum,
                    Year = year,
                    EventName = eventName
                });
            }

            profile.Events = profile.Events.OrderByDescending(e => e.Year).ToList();
            return Ok(profile);
        }
    }
}
