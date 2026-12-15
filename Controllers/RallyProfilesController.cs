using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;
using System.Xml;
using App_API.Utilities;

namespace App_API.Controllers
{
    public class RallyProfilesController : ControllerBase
    {
        private readonly TableClient _rallyClient;
        private readonly TableClient _stageClient;
        private readonly TableClient _entriesClient;
        private readonly TableClient _rescueRecoveryClient;
        private readonly TableClient _stageIndexClient;
        private readonly TableClient _stageResultsClient;
        private readonly TableStorageBatchService _batchService;

        public RallyProfilesController(TableClientFactory tableFactory, TableStorageBatchService batchService)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _stageClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _rescueRecoveryClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
            _stageIndexClient = tableFactory.GetClient("tblStageRescueRecoveryIndex");
            _stageResultsClient = tableFactory.GetClient(TableNames.tblStageResults);
            _batchService = batchService;
        }

        // Single rally profile based on rowkey (?id=) — returns one rally only
        [HttpGet("profiles/rally")]
        [AllowAnonymous]
        public async Task<ActionResult<RallyProfileSummary>> GetRallyProfile([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id))
                return BadRequest("id parameter is required");

            await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 100))
            {
                if (r.RowKey == id)
                {
                    var entryCount = await GetEntryCount(id);
                    var stageCount = await GetStageCount(id);
                    return Ok(new RallyProfileSummary
                    {
                        RallyName = r.EventName,
                        EventDate = r.EventDate,
                        EndDate = r.EndDate,
                        LengthKm = r.CompetitiveDistanceKm,
                        StageCount = stageCount,
                        EntryCount = entryCount,
                        RallyRowKey = r.RowKey,
                        Website = r.Website ?? string.Empty,
                        Country = r.Country,
                        Region = r.Region,
                        FlagCode = FlagHelper.ParseFlagCode(r.Country, r.Region),
                        LogoUrl = r.LogoUrl
                    });
                }
            }

            return NotFound();
        }

        // Stages for a specific rally (?id=) — returns stages table
        [HttpGet("profiles/rally/stages")]
        [AllowAnonymous]
        public async Task<ActionResult<List<StageInfo>>> GetStagesForRally([FromQuery] string id)
        {
            if (string.IsNullOrEmpty(id))
                return BadRequest("id parameter is required");

            var stages = new List<StageInfo>();
            await foreach (var entity in _stageClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{id}'", maxPerPage: 100))
            {
                var parts = (entity.RowKey ?? "").Split('-');
                var stageNum = int.TryParse(parts.Length > 1 ? parts.Last() : parts.FirstOrDefault(), out var n) ? n : 0;
                var country = entity.GetString("Country") ?? "";
                var region = entity.GetString("Region") ?? "";
                var flagCode = FlagHelper.ParseFlagCode(country, region);
                var stageLengthKm = entity.GetDouble("StageLength") ?? 0;
                var lengthUnit = entity.GetString("LengthUnit") ?? "km";
                var stageLengthDisplay = $"{stageLengthKm} {lengthUnit}";
                // StageDate may be stored as DateTimeOffset (when set) or string (empty string when not set in Admin)
                DateTimeOffset? stageDate = null;
                if (entity.TryGetValue("StageDate", out var stageDateObj))
                {
                    if (stageDateObj is DateTimeOffset dto)
                        stageDate = dto;
                    else if (stageDateObj is DateTime dt)
                        stageDate = new DateTimeOffset(dt, TimeSpan.Zero);
                    else if (stageDateObj is string s && DateTimeOffset.TryParse(s, out var parsed))
                        stageDate = parsed;
                }
                var leg = entity.GetString("Leg") ?? string.Empty;
                var surface = entity.GetString("Surface") ?? string.Empty;
                // App-Admin stores BogeyTime/MaxTime as TimeSpan (stored as ISO 8601 duration string in Table Storage)
                TimeSpan? bogeyTime = null;
                TimeSpan? maxTime = null;
                if (entity.TryGetValue("BogeyTime", out var bogeyObj))
                {
                    if (bogeyObj is TimeSpan ts) bogeyTime = ts;
                    else if (bogeyObj is string s)
                    {
                        try { bogeyTime = XmlConvert.ToTimeSpan(s); } catch { }
                    }
                }
                if (entity.TryGetValue("MaxTime", out var maxObj))
                {
                    if (maxObj is TimeSpan ts) maxTime = ts;
                    else if (maxObj is string s)
                    {
                        try { maxTime = XmlConvert.ToTimeSpan(s); } catch { }
                    }
                }
                stages.Add(new StageInfo
                {
                    StageNumber = stageNum,
                    StageName = entity.GetString("StageName") ?? entity.RowKey ?? "",
                    StageLength = stageLengthDisplay,
                    StageType = surface,
                    FlagCode = flagCode,
                    StageDate = stageDate,
                    Leg = leg,
                    BogeyTimeSeconds = bogeyTime.HasValue ? bogeyTime.Value.TotalSeconds : null,
                    MaxTimeSeconds = maxTime.HasValue ? maxTime.Value.TotalSeconds : null
                });
            }

            return Ok(stages.OrderBy(s => s.StageNumber).ToList());
        }

        // Single stage profile (?id=<rallyRowKey>&stageSeq=<n>) — returns stage details + rescue/recovery units + stage leaderboard
        [HttpGet("profiles/stage")]
        [AllowAnonymous]
        public async Task<ActionResult<StageProfileResponse>> GetStageProfile([FromQuery] string id, [FromQuery] int stageSeq)
        {
            if (string.IsNullOrEmpty(id))
                return BadRequest("id parameter is required");
            if (stageSeq <= 0)
                return BadRequest("stageSeq parameter is required");

            // Get stage details from tblRallyStages
            StageInfo? stageInfo = null;
            await foreach (var entity in _stageClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{id}' and StageNumber eq {stageSeq}", maxPerPage: 1))
            {
                var parts = (entity.RowKey ?? "").Split('-');
                var stageNum = int.TryParse(parts.Length > 1 ? parts.Last() : parts.FirstOrDefault(), out var n) ? n : 0;
                var country = entity.GetString("Country") ?? "";
                var region = entity.GetString("Region") ?? "";
                var flagCode = FlagHelper.ParseFlagCode(country, region);
                var stageLengthKm = entity.GetDouble("StageLength") ?? 0;
                var lengthUnit = entity.GetString("LengthUnit") ?? "km";
                DateTimeOffset? stageDate = null;
                if (entity.TryGetValue("StageDate", out var stageDateObj))
                {
                    if (stageDateObj is DateTimeOffset dto)
                        stageDate = dto;
                    else if (stageDateObj is DateTime dt)
                        stageDate = new DateTimeOffset(dt, TimeSpan.Zero);
                    else if (stageDateObj is string s && DateTimeOffset.TryParse(s, out var parsed))
                        stageDate = parsed;
                }
                var leg = entity.GetString("Leg") ?? "";
                var surface = entity.GetString("Surface") ?? "";
                TimeSpan? bogeyTime = null;
                TimeSpan? maxTime = null;
                if (entity.TryGetValue("BogeyTime", out var bogeyObj))
                {
                    if (bogeyObj is TimeSpan ts) bogeyTime = ts;
                    else if (bogeyObj is string s)
                    {
                        try { bogeyTime = XmlConvert.ToTimeSpan(s); } catch { }
                    }
                }
                if (entity.TryGetValue("MaxTime", out var maxObj))
                {
                    if (maxObj is TimeSpan ts) maxTime = ts;
                    else if (maxObj is string s)
                    {
                        try { maxTime = XmlConvert.ToTimeSpan(s); } catch { }
                    }
                }

                stageInfo = new StageInfo
                {
                    StageNumber = stageNum,
                    StageName = entity.GetString("StageName") ?? entity.RowKey ?? "",
                    StageLength = $"{stageLengthKm} {lengthUnit}",
                    StageType = surface,
                    FlagCode = flagCode,
                    StageDate = stageDate,
                    Leg = leg,
                    BogeyTimeSeconds = bogeyTime.HasValue ? bogeyTime.Value.TotalSeconds : null,
                    MaxTimeSeconds = maxTime.HasValue ? maxTime.Value.TotalSeconds : null
                };
                break;
            }

            if (stageInfo == null)
                return NotFound();

            // Get rescue/recovery units for this stage from tblStageRescueRecoveryIndex
            var rescueUnits = new List<StageUnitLink>();
            var recoveryUnits = new List<StageUnitLink>();

            // Stage RowKey format in index is typically {rallyId}-{stageNumber}
            var stageRowKey = $"{id}-{stageSeq}";
            var indexEntries = new List<TableEntity>();
            await foreach (var entity in _stageIndexClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{stageRowKey}'"))
            {
                indexEntries.Add(entity);
            }

            if (indexEntries.Count > 0)
            {
                // Collect unitIds by type for batch fetch
                var rescueUnitIds = new List<string>();
                var recoveryUnitIds = new List<string>();

                foreach (var entity in indexEntries)
                {
                    var unitId = entity.GetString("UnitId") ?? string.Empty;
                    var unitType = entity.GetString("UnitType") ?? string.Empty;

                    if (unitType == "recovery")
                        rescueUnitIds.Add(unitId);
                    else
                        recoveryUnitIds.Add(unitId);
                }

                // Batch fetch rescue units (PartitionKey = "rescueUnit")
                var rescueEntities = await _batchService.BatchFetchByPartitionAndRowKeysAsync<TableEntity>(
                    TableNames.tblRescueRecoveryUnits, "rescueUnit", rescueUnitIds);

                // Batch fetch recovery units (PartitionKey = "recoveryUnit")
                var recoveryEntities = await _batchService.BatchFetchByPartitionAndRowKeysAsync<TableEntity>(
                    TableNames.tblRescueRecoveryUnits, "recoveryUnit", recoveryUnitIds);

                // Build unit links from batched data
                foreach (var entity in indexEntries)
                {
                    var pointType = entity.GetString("PointType") ?? string.Empty;
                    var unitId = entity.GetString("UnitId") ?? string.Empty;
                    var unitType = entity.GetString("UnitType") ?? string.Empty;

                    TableEntity? unitEntity = null;
                    if (unitType == "recovery")
                        recoveryEntities.TryGetValue(unitId, out unitEntity);
                    else
                        rescueEntities.TryGetValue(unitId, out unitEntity);

                    var link = new StageUnitLink
                    {
                        UnitId = unitId,
                        Name = unitEntity?.GetString("Name") ?? unitId,
                        Website = unitEntity?.GetString("Website") ?? string.Empty,
                        PointType = pointType,
                        UnitType = unitType
                    };

                    if (unitType == "recovery")
                        recoveryUnits.Add(link);
                    else
                        rescueUnits.Add(link);
                }
            }

            // Get stage leaderboard (overall + class positions) - reuse logic from LeaderboardController
            var leaderboard = await GetStageLeaderboardAsync(id, stageSeq);

            return Ok(new StageProfileResponse
            {
                Stage = stageInfo,
                RescueUnits = rescueUnits,
                RecoveryUnits = recoveryUnits,
                Leaderboard = leaderboard
            });
        }

        private async Task<List<StageLeaderboardItem>> GetStageLeaderboardAsync(string rallyId, int stageSeq)
        {
            // Get stage results for competitive stages - query all and filter by StageSequenceInt in memory
            // (StageSequence in table may not be zero-padded, so D3 format may not match)
            var filter = $"PartitionKey eq '{rallyId}'";
            var stageResults = new List<StageResultEntity>();
            await foreach (var entity in _stageResultsClient.QueryAsync<StageResultEntity>(filter: filter, maxPerPage: 200))
            {
                if (entity.StageSequenceInt == stageSeq)
                    stageResults.Add(entity);
            }

            if (stageResults.Count == 0)
                return new List<StageLeaderboardItem>();

            // Get entries for driver/co-driver/car info - BATCH FETCH
            var entrantIds = stageResults.Select(s => s.RowKey.Split('_')[0]).Distinct().ToList();
            var entries = await FetchEntriesBatch(rallyId, entrantIds);

            // Use shared StagePositionCalculator for consistent ranking (dense ranking, ties by RowKey)
            var ranked = StagePositionCalculator.Rank(stageResults, entries);

            var items = new List<StageLeaderboardItem>();
            foreach (var r in ranked)
            {
                entries.TryGetValue(r.EntrantId, out var entry);
                if (entry == null) continue;

                items.Add(new StageLeaderboardItem
                {
                    OverallPosition = r.OverallPosition,
                    ClassPosition = r.ClassPosition ?? 0,
                    EntrantId = r.EntrantId,
                    DriverName = entry.DriverName,
                    CoDriverName = entry.CoDriverName,
                    RaceNumber = entry.RaceNumber,
                    RaceClass = entry.RaceClass,
                    TimeSeconds = r.Result.TimeSeconds,
                    Status = r.Result.Status
                });
            }

            return items;
        }

        // Batch fetches event entries for the given entrantIds in a single PartitionKey with chunked OR filters on RowKey.
        // Returns a dictionary keyed by entrantId (RowKey) for O(1) lookup.
        private async Task<Dictionary<string, EventEntryTableEntity>> FetchEntriesBatch(string partitionKey, IEnumerable<string> entrantIds)
        {
            return await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                TableNames.tblEventEntries, partitionKey, entrantIds);
        }

        private async Task<int> GetEntryCount(string rallyRowKey)
        {
            var count = 0;
            await foreach (var entity in _entriesClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{rallyRowKey}'", maxPerPage: 100))
            {
                count++;
            }
            return count;
        }

        private async Task<int> GetStageCount(string rallyRowKey)
        {
            var count = 0;
            await foreach (var entity in _stageClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{rallyRowKey}'", maxPerPage: 100))
            {
                count++;
            }
            return count;
        }
    }
}

// Response models for Stage Profile endpoint
public class StageProfileResponse
{
    public StageInfo Stage { get; set; } = new();
    public List<StageUnitLink> RescueUnits { get; set; } = new();
    public List<StageUnitLink> RecoveryUnits { get; set; } = new();
    public List<StageLeaderboardItem> Leaderboard { get; set; } = new();
}

public class StageUnitLink
{
    public string UnitId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;
    public string PointType { get; set; } = string.Empty;
    public string UnitType { get; set; } = string.Empty; // "rescue" or "recovery"
}

public class StageLeaderboardItem
{
    public int OverallPosition { get; set; }
    public int ClassPosition { get; set; }
    public string EntrantId { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string CoDriverName { get; set; } = string.Empty;
    public string RaceNumber { get; set; } = string.Empty;
    public string RaceClass { get; set; } = string.Empty;
    public double? TimeSeconds { get; set; }
    public string Status { get; set; } = string.Empty;
}
