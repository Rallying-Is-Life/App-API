using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class RescueProfilesController : ControllerBase
    {
        private readonly TableClient _unitClient;
        private readonly TableClient _stageClient;
        private readonly TableClient _stageIndexClient;
        private readonly TableClient _rallyClient;

        public RescueProfilesController(TableClientFactory tableFactory)
        {
            _unitClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
            _stageClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _stageIndexClient = tableFactory.GetClient("tblStageRescueRecoveryIndex");
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
        }

        [HttpGet("profiles/rescue")]
        [AllowAnonymous]
        public async Task<ActionResult<RescueRecoveryProfile>> GetRescueProfile([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id)) return BadRequest("id required");
            var profile = new RescueRecoveryProfile { Name = id, Events = new List<StagePointLink>() };
            await foreach (var r in _unitClient.QueryAsync<RescueUnitEntity>(filter: $"PartitionKey eq 'rescueUnit'"))
            {
                if (r.RowKey == id) { profile.Name = r.Name ?? id; profile.Website = r.Website; break; }
            }
            await foreach (var entity in _stageIndexClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{id}'"))
            {
                string stageName = entity.RowKey ?? "";
                await foreach (var s in _stageClient.QueryAsync<TableEntity>(filter: $"RowKey eq '{entity.RowKey ?? id}'", maxPerPage: 10))
                {
                    stageName = s.GetString("StageName") ?? s.RowKey ?? stageName;
                }
                // Extract rally id from stage RowKey (format: rallyid-stagenumber) to look up EventName/Year
                string stageRowKey = entity.RowKey ?? id;
                string rallyId = stageRowKey;
                int stageNum = 0;
                var parts = (entity.RowKey ?? "").Split('-');
                if (parts.Length > 1) { rallyId = string.Join("-", parts.Take(parts.Length - 1)); int.TryParse(parts.Last(), out stageNum); }
                else { int.TryParse(entity.RowKey ?? "", out stageNum); rallyId = entity.RowKey ?? ""; }
                string eventName = "";
                int year = 0;
                await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 100))
                {
                    if (r.RowKey == rallyId) { eventName = r.EventName; year = r.Year; break; }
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
