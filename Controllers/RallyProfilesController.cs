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

        public RallyProfilesController(TableClientFactory tableFactory)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _stageClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _rescueRecoveryClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
            _stageIndexClient = tableFactory.GetClient("tblStageRescueRecoveryIndex");
            _stageResultsClient = tableFactory.GetClient(TableNames.tblStageResults);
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
            await foreach (var entity in _stageIndexClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{stageRowKey}'"))
            {
                var pointType = entity.GetString("PointType") ?? "";
                var unitId = entity.GetString("UnitId") ?? "";
                var unitType = entity.GetString("UnitType") ?? ""; // "rescue" or "recovery"

                // Get unit details from tblRescueRecoveryUnits
                var partitionKey = unitType == "recovery" ? "recoveryUnit" : "rescueUnit";
                await foreach (var u in _rescueRecoveryClient.QueryAsync<TableEntity>(filter: $"PartitionKey eq '{partitionKey}' and RowKey eq '{unitId}'", maxPerPage: 1))
                {
                    var link = new StageUnitLink
                    {
                        UnitId = unitId,
                        Name = u.GetString("Name") ?? unitId,
                        Website = u.GetString("Website") ?? "",
                        PointType = pointType,
                        UnitType = unitType
                    };

                    if (unitType == "recovery")
                        recoveryUnits.Add(link);
                    else
                        rescueUnits.Add(link);

                    break;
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

            // Sort by TimeSeconds asc (null last)
            var sorted = stageResults
                .Where(s => entries.ContainsKey(s.RowKey.Split('_')[0]))
                .OrderBy(s => s.TimeSeconds ?? int.MaxValue)
                .ToList();

            // Compute class positions within each class (dense ranking)
            var classPositions = new Dictionary<string, int>();
            foreach (var sr in sorted)
            {
                var eid = sr.RowKey.Split('_')[0];
                if (!entries.TryGetValue(eid, out var entry) || string.IsNullOrEmpty(entry.RaceClass))
                    continue;

                var classKey = $"{entry.RaceClass}|{sr.RowKey}";
                if (!classPositions.ContainsKey(classKey))
                {
                    int classPos = 1;
                    foreach (var other in sorted)
                    {
                        var otherEid = other.RowKey.Split('_')[0];
                        if (!entries.TryGetValue(otherEid, out var otherEntry) || otherEntry.RaceClass != entry.RaceClass)
                            continue;
                        if (other.TimeSeconds.HasValue && sr.TimeSeconds.HasValue && other.TimeSeconds.Value < sr.TimeSeconds.Value)
                            classPos++;
                        else if (other.TimeSeconds.HasValue && sr.TimeSeconds.HasValue && other.TimeSeconds.Value == sr.TimeSeconds.Value && other.RowKey.CompareTo(sr.RowKey) < 0)
                            classPos++;
                    }
                    classPositions[classKey] = classPos;
                }
            }

            // Compute overall positions (dense ranking)
            var items = new List<StageLeaderboardItem>();
            int position = 0;
            double? previousTime = null;

            foreach (var sr in sorted)
            {
                var eid = sr.RowKey.Split('_')[0];
                entries.TryGetValue(eid, out var entry);
                if (entry == null) continue;

                // Overall position
                if (sr.TimeSeconds.HasValue)
                {
                    if (previousTime.HasValue && sr.TimeSeconds.Value == previousTime.Value)
                    {
                        // Tied - same position as previous
                    }
                    else
                    {
                        position = items.Count + 1;
                    }
                }
                else
                {
                    // No time (DNS/DNF) - position after all timed entries
                    position = items.Count + 1;
                }
                previousTime = sr.TimeSeconds;

                var classKey = entry.RaceClass != null ? $"{entry.RaceClass}|{sr.RowKey}" : "";
                classPositions.TryGetValue(classKey, out var classPosition);

                items.Add(new StageLeaderboardItem
                {
                    OverallPosition = position,
                    ClassPosition = classPosition > 0 ? classPosition : 0,
                    EntrantId = eid,
                    DriverName = entry.DriverName,
                    CoDriverName = entry.CoDriverName,
                    RaceNumber = entry.RaceNumber,
                    RaceClass = entry.RaceClass,
                    TimeSeconds = sr.TimeSeconds,
                    Status = sr.Status
                });
            }

            return items;
        }

        /// <summary>
        /// Batch fetches event entries for the given entrantIds in a single PartitionKey with chunked OR filters on RowKey.
        /// Returns a dictionary keyed by entrantId (RowKey) for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, EventEntryTableEntity>> FetchEntriesBatch(string partitionKey, IEnumerable<string> entrantIds)
        {
            var result = new Dictionary<string, EventEntryTableEntity>(StringComparer.OrdinalIgnoreCase);
            var keys = entrantIds.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (keys.Count == 0)
                return result;

            // Azure Table Storage filter length limit ~2KB. RowKey values are GUIDs (~36 chars).
            // Each "RowKey eq 'guid'" is ~44 chars. With " or " separators (~4 chars),
            // we can fit roughly 50 keys per filter safely.
            const int batchSize = 50;

            for (int i = 0; i < keys.Count; i += batchSize)
            {
                var batch = keys.Skip(i).Take(batchSize).ToList();
                var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                var filter = ODataFilter.And(ODataFilter.PartitionKeyEq(partitionKey), ODataFilter.Or(rowKeyFilters.ToArray()));

                await foreach (var entity in _entriesClient.QueryAsync<EventEntryTableEntity>(filter: filter))
                {
                    result[entity.RowKey] = entity;
                }
            }

            return result;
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