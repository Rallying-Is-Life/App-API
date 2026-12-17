using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Azure.Data.Tables;
using System.Text.Json;
using System.Xml;
using App_API.Utilities;

namespace App_API.Controllers
{
    [Route("leaderboard")]
    [AllowAnonymous]
    public class LeaderboardController : CachedControllerBase
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly TableClient _leaderboardClient;
        private readonly TableClient _stageResultsClient;
        private readonly TableClient _entriesClient;
        private readonly TableClient _peopleClient;
        private readonly TableClient _rallyStagesClient;
        private readonly TableStorageBatchService _batchService;
        private readonly ILogger<LeaderboardController> _logger;

        public LeaderboardController(TableClientFactory tableFactory, TableStorageBatchService batchService, ILogger<LeaderboardController> logger)
        {
            _leaderboardClient = tableFactory.GetClient(TableNames.tblRallyLeaderboard);
            _stageResultsClient = tableFactory.GetClient(TableNames.tblStageResults);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
            _rallyStagesClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _batchService = batchService;
            _logger = logger;
        }

        private async Task<(string Country, string Region)> GetPersonNationality(string personRowKey)
        {
            if (string.IsNullOrEmpty(personRowKey))
                return (string.Empty, string.Empty);

            try
            {
                var resp = await _peopleClient.GetEntityIfExistsAsync<TableEntity>("tblPeople", personRowKey);
                if (resp.HasValue)
                {
                    var country = resp.Value.GetString("Country") ?? string.Empty;
                    var region = resp.Value.GetString("Region") ?? string.Empty;
                    return (country, region);
                }
            }
            catch { }
            return (string.Empty, string.Empty);
        }

        private async Task<(string Country, string Region)> GetPersonNationalityByName(string firstName, string surname)
        {
            if (string.IsNullOrEmpty(firstName) || string.IsNullOrEmpty(surname))
                return (string.Empty, string.Empty);

            try
            {
                FilterInputValidator.ValidateName("firstName", firstName);
                FilterInputValidator.ValidateName("surname", surname);
                var filter = ODataFilter.And(
                    ODataFilter.Eq("FirstName", firstName),
                    ODataFilter.Eq("Surname", surname)
                );
                await foreach (var entity in _peopleClient.QueryAsync<TableEntity>(filter: filter, maxPerPage: 5))
                {
                    var country = entity.GetString("Country") ?? string.Empty;
                    var region = entity.GetString("Region") ?? string.Empty;
                    if (!string.IsNullOrEmpty(country))
                        return (country, region);
                }
            }
            catch { }
            return (string.Empty, string.Empty);
        }

        private string ParseFlagCode(string country, string region)
        {
            if (string.IsNullOrEmpty(country))
                return string.Empty;
            if (country.Equals("GB", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(region))
                    return "gb";
                switch (region.ToLower())
                {
                    case "wales": return "gb-wls";
                    case "scotland": return "gb-sct";
                    case "england": return "gb-eng";
                    case "northern ireland": case "ni": return "gb-nir";
                    default: return "gb";
                }
            }
            return country.ToLower();
        }

        // GET /leaderboard?id=<rallyRowKey>[&classId=<classId>]
        [HttpGet]
        public async Task<IActionResult> GetLeaderboard([FromQuery] string id, [FromQuery] string? classId)
        {
            FilterInputValidator.ValidateGuid("id", id);
            FilterInputValidator.ValidateClassId("classId", classId);

            var filter = ODataFilter.PartitionKeyEq(id);
            if (!string.IsNullOrEmpty(classId))
                filter = ODataFilter.And(filter, ODataFilter.Eq("ClassId", classId));

            var leaderboard = new List<RallyLeaderboardEntity>();
            await foreach (var entity in _leaderboardClient.QueryAsync<RallyLeaderboardEntity>(filter: filter, maxPerPage: 200))
            {
                leaderboard.Add(entity);
            }

            if (leaderboard.Count == 0)
                return Ok(new { rallyRowKey = id, count = 0, items = Array.Empty<object>() });

            var entrantIds = leaderboard.Select(l => l.RowKey).Distinct().ToList();

            // Batch fetch all entries for this rally in one query (or few batched queries)
            var entries = await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                TableNames.tblEventEntries, id, entrantIds);

            // Collect all unique person RowKeys from entries for batch nationality lookup
            var personRowKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries.Values)
            {
                if (!string.IsNullOrEmpty(entry.DriverPersonRowKey))
                    personRowKeys.Add(entry.DriverPersonRowKey);
                if (!string.IsNullOrEmpty(entry.CoDriverPersonRowKey))
                    personRowKeys.Add(entry.CoDriverPersonRowKey);
            }

            // Batch fetch all people for nationality lookup
            var peopleByRowKey = await _batchService.BatchFetchPeopleDetailsAsync(personRowKeys);

            // Sort: finishers first (StagesCompleted == TotalStages) by OverallPosition asc,
            // then retirees by StagesCompleted desc, TotalTimeSeconds asc
            var sorted = leaderboard
                .OrderBy(l => l.StagesCompleted == l.TotalStages ? 0 : 1)
                .ThenBy(l => l.OverallPosition ?? int.MaxValue)
                .ThenByDescending(l => l.StagesCompleted)
                .ThenBy(l => l.TotalTimeSeconds ?? int.MaxValue)
                .ToList();

            var items = new List<object>();
            foreach (var l in sorted)
            {
                entries.TryGetValue(l.RowKey, out var entry);

                // Get driver nationality from batched people lookup, with fallbacks
                var driverCountry = string.Empty;
                var driverRegion = string.Empty;
                if (!string.IsNullOrEmpty(entry?.DriverPersonRowKey) &&
                    peopleByRowKey.TryGetValue(entry.DriverPersonRowKey, out var driverDetails))
                {
                    driverCountry = driverDetails.Country;
                    driverRegion = driverDetails.Region;
                }
                else if (!string.IsNullOrEmpty(entry?.DriverName))
                {
                    var parts = entry.DriverName.Split(' ', 2);
                    var first = parts.Length > 0 ? parts[0] : string.Empty;
                    var last = parts.Length > 1 ? parts[1] : string.Empty;
                    (driverCountry, driverRegion) = await GetPersonNationalityByName(first, last);
                }
                else if (!string.IsNullOrEmpty(entry?.DriverNat))
                {
                    driverCountry = entry.DriverNat;
                }

                // Get co-driver nationality from batched people lookup, with fallbacks
                var coDriverCountry = string.Empty;
                var coDriverRegion = string.Empty;
                if (!string.IsNullOrEmpty(entry?.CoDriverPersonRowKey) &&
                    peopleByRowKey.TryGetValue(entry.CoDriverPersonRowKey, out var coDriverDetails))
                {
                    coDriverCountry = coDriverDetails.Country;
                    coDriverRegion = coDriverDetails.Region;
                }
                else if (!string.IsNullOrEmpty(entry?.CoDriverName))
                {
                    var parts = entry.CoDriverName.Split(' ', 2);
                    var first = parts.Length > 0 ? parts[0] : string.Empty;
                    var last = parts.Length > 1 ? parts[1] : string.Empty;
                    (coDriverCountry, coDriverRegion) = await GetPersonNationalityByName(first, last);
                }
                else if (!string.IsNullOrEmpty(entry?.CoDriverNat))
                {
                    coDriverCountry = entry.CoDriverNat;
                }

                // Only assign positions to finishers (Status == "Finished")
                var isFinisher = string.Equals(l.Status, "Finished", StringComparison.OrdinalIgnoreCase);

                items.Add(new
                {
                    overallPosition = isFinisher ? l.OverallPosition : (int?)null,
                    classPosition = isFinisher ? l.ClassPosition : (int?)null,
                    entrantId = l.RowKey,
                    driverName = entry?.DriverName ?? string.Empty,
                    coDriverName = entry?.CoDriverName ?? string.Empty,
                    driverNat = driverCountry,
                    coDriverNat = coDriverCountry,
                    raceNumber = entry?.RaceNumber ?? string.Empty,
                    raceClass = entry?.RaceClass ?? string.Empty,
                    carMake = entry?.CarMake ?? string.Empty,
                    carModel = entry?.CarModel ?? string.Empty,
                    totalTimeSeconds = l.TotalTimeSeconds,
                    stagesCompleted = l.StagesCompleted,
                    totalStages = l.TotalStages,
                    status = l.Status,
                    gapToOverallLeaderSeconds = l.GapToOverallLeaderSeconds,
                    gapToCarInFrontSeconds = l.GapToCarInFrontSeconds,
                    gapToClassLeaderSeconds = l.GapToClassLeaderSeconds,
                    gapToNextInClassSeconds = l.GapToNextInClassSeconds
                });
            }

            var response = new { rallyRowKey = id, count = items.Count, items };

            // Determine if this is live data (rally not completed)
            var isLive = leaderboard.Any(l => l.Status != "Finished");

            // Use cached result with ETag from leaderboard entities
            return CachedResult(response, leaderboard, isLiveData: isLive);
        }

        // GET /leaderboard/entrant?id=<rallyRowKey>&entrantId=<e>
        [HttpGet("entrant")]
        public async Task<IActionResult> GetEntrantDetail([FromQuery] string id, [FromQuery] string entrantId)
        {
            FilterInputValidator.ValidateGuid("id", id);
            FilterInputValidator.ValidateGuid("entrantId", entrantId);

            // Get stage results for this entrant (RowKey = {entrantId}_{stageSequence:D3}_{type})
            var filter = ODataFilter.And(
                ODataFilter.PartitionKeyEq(id),
                ODataFilter.Ge("RowKey", entrantId + "_"),
                ODataFilter.Lt("RowKey", entrantId + "~")
            );
            var stageResults = new List<StageResultEntity>();
            await foreach (var entity in _stageResultsClient.QueryAsync<StageResultEntity>(filter: filter, maxPerPage: 200))
            {
                stageResults.Add(entity);
            }

            _logger.LogInformation("GetEntrantDetail: rally={RallyRowKey} entrant={EntrantId} stageResults queried={Count}", id, entrantId, stageResults.Count);

            // Sort by StageSequence (numeric)
            stageResults = stageResults.OrderBy(s => s.StageSequenceInt).ToList();

            // Get rally stages for stage names
            var stagesDict = new Dictionary<int, (string StageName, string StageType, double? BogeyTimeSeconds, double? MaxTimeSeconds)>();
            await foreach (var entity in _rallyStagesClient.QueryAsync<TableEntity>(filter: ODataFilter.PartitionKeyEq(id), maxPerPage: 200))
            {
                var seq = entity.GetInt32("StageNumber") ?? 0;
                var name = entity.GetString("StageName") ?? string.Empty;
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
                var bogey = bogeyTime.HasValue ? bogeyTime.Value.TotalSeconds : (double?)null;
                var max = maxTime.HasValue ? maxTime.Value.TotalSeconds : (double?)null;
                stagesDict[seq] = (name, surface, bogey, max);
            }

            _logger.LogInformation("GetEntrantDetail: rally={RallyRowKey} entrant={EntrantId} stageResults={Count} stagesDict={DictCount}", id, entrantId, stageResults.Count, stagesDict.Count);

            // Get leaderboard summary for this entrant
            var lbResp = await _leaderboardClient.GetEntityIfExistsAsync<RallyLeaderboardEntity>(id, entrantId);
            var leaderboard = lbResp.HasValue ? lbResp.Value : null;

            // Performance: fetch the rally's FULL stage-results partition ONCE (instead of once
            // per stage this entrant participated in), then group in memory by StageSequenceInt.
            // A per-stage table query is not possible without a schema change because RowKey
            // is {entrantId}_{stageSeq}_{type}, so the stage sequence is a suffix, not a prefix.
            var positionStopwatch = System.Diagnostics.Stopwatch.StartNew();
            var allStageResults = new List<StageResultEntity>();
            await foreach (var entity in _stageResultsClient.QueryAsync<StageResultEntity>(filter: ODataFilter.PartitionKeyEq(id), maxPerPage: 200))
            {
                allStageResults.Add(entity);
            }

            // One batch fetch of entries for every entrant appearing in the results (reused across all stages)
            var allEntrantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sr in allStageResults)
            {
                allEntrantIds.Add(sr.RowKey.Split('_')[0]);
            }
            var entries = await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                TableNames.tblEventEntries, id, allEntrantIds);

            // Rank each stage once using the shared calculator (same dense-ranking semantics
            // as /leaderboard/stage), and pick out this entrant's positions per stage.
            var stagePositions = new Dictionary<int, (int OverallPosition, int ClassPosition)>();
            foreach (var stageGroup in allStageResults.GroupBy(s => s.StageSequenceInt))
            {
                var ranked = StagePositionCalculator.Rank(stageGroup, entries);
                var entrantRow = ranked.FirstOrDefault(r => string.Equals(r.EntrantId, entrantId, StringComparison.OrdinalIgnoreCase));
                if (entrantRow != null)
                    stagePositions[stageGroup.Key] = (entrantRow.OverallPosition, entrantRow.ClassPosition ?? 0);
            }
            positionStopwatch.Stop();
            _logger.LogInformation("GetEntrantDetail: rally={RallyRowKey} entrant={EntrantId} partitionRows={Rows} entryQueries={EntryQueries} rankedStages={Stages} rankMs={Ms}",
                id, entrantId, allStageResults.Count, (int)Math.Ceiling(allEntrantIds.Count / 50.0), stagePositions.Count, positionStopwatch.ElapsedMilliseconds);

            var stages = new List<object>();
            foreach (var sr in stageResults)
            {
                bool hasStageInfo = stagesDict.TryGetValue(sr.StageSequenceInt, out var stageInfo);
                var isPenaltyOnly = sr.StageSequenceInt == 0 && 
                                   (string.Equals(sr.StageType, "RoadSection", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(sr.StageType, "Service", StringComparison.OrdinalIgnoreCase));
                if (!hasStageInfo)
                {
                    _logger.LogWarning("GetEntrantDetail: rally={RallyRowKey} entrant={EntrantId} stageSeq={StageSeq} not found in stagesDict", id, entrantId, sr.StageSequenceInt);
                    stageInfo = (string.Empty, string.Empty, null, null);
                }
                stagePositions.TryGetValue(sr.StageSequenceInt, out var pos);
                
                // For penalty-only entries (RoadSection/Service with stageSequence 000), use "Penalty" as stage name
                var displayStageName = isPenaltyOnly ? "Penalty" : stageInfo.StageName;
                
                stages.Add(new
                {
                    stageSequence = sr.StageSequenceInt,
                    stageName = displayStageName,
                    stageType = sr.StageType,
                    timeSeconds = sr.TimeSeconds,
                    status = sr.Status,
                    retirementReason = sr.RetirementReason,
                    bogeyTimeHit = sr.BogeyTimeHit,
                    maxTimeHit = sr.MaxTimeHit,
                    bogeyTimeSeconds = stageInfo.BogeyTimeSeconds,
                    maxTimeSeconds = stageInfo.MaxTimeSeconds,
                    overallPosition = pos.OverallPosition > 0 ? pos.OverallPosition : (int?)null,
                    classPosition = pos.ClassPosition > 0 ? pos.ClassPosition : (int?)null,
                    stagePenaltySeconds = sr.StagePenaltySeconds,
                    roadPenaltySeconds = sr.RoadPenaltySeconds,
                    servicePenaltySeconds = sr.ServicePenaltySeconds,
                    totalPenaltySeconds = sr.TotalPenaltySeconds
                });
            }

            // Get event entry for this entrant to resolve nationality
            var entryResp = await _entriesClient.GetEntityIfExistsAsync<EventEntryTableEntity>(id, entrantId);
            var entry = entryResp.HasValue ? entryResp.Value : null;

            // Resolve driver/co-driver nationality from event entry or people table
            string driverNat = string.Empty;
            string coDriverNat = string.Empty;
            if (entry != null)
            {
                if (!string.IsNullOrEmpty(entry.DriverNat))
                    driverNat = entry.DriverNat;
                else if (!string.IsNullOrEmpty(entry.DriverPersonRowKey))
                {
                    // Try batch fetch first (single person), fall back to query
                    var personDetails = await _batchService.BatchFetchPeopleDetailsAsync(new[] { entry.DriverPersonRowKey });
                    if (personDetails.TryGetValue(entry.DriverPersonRowKey, out var details))
                        driverNat = details.Country;
                    else
                    {
                        FilterInputValidator.ValidateGuid("DriverPersonRowKey", entry.DriverPersonRowKey);
                        await foreach (var person in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(entry.DriverPersonRowKey)))
                        {
                            driverNat = person.GetString("Country") ?? string.Empty;
                            break;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(entry.CoDriverNat))
                    coDriverNat = entry.CoDriverNat;
                else if (!string.IsNullOrEmpty(entry.CoDriverPersonRowKey))
                {
                    var personDetails = await _batchService.BatchFetchPeopleDetailsAsync(new[] { entry.CoDriverPersonRowKey });
                    if (personDetails.TryGetValue(entry.CoDriverPersonRowKey, out var details))
                        coDriverNat = details.Country;
                    else
                    {
                        FilterInputValidator.ValidateGuid("CoDriverPersonRowKey", entry.CoDriverPersonRowKey);
                        await foreach (var person in _peopleClient.QueryAsync<TableEntity>(filter: ODataFilter.RowKeyEq(entry.CoDriverPersonRowKey)))
                        {
                            coDriverNat = person.GetString("Country") ?? string.Empty;
                            break;
                        }
                    }
                }
            }

            return CachedResult(new
            {
                rallyRowKey = id,
                entrantId,
                totalTimeSeconds = leaderboard?.TotalTimeSeconds,
                stagesCompleted = leaderboard?.StagesCompleted ?? 0,
                totalStages = leaderboard?.TotalStages ?? 0,
                status = leaderboard?.Status ?? string.Empty,
                driverNat = driverNat,
                coDriverNat = coDriverNat,
                stages
            }, isLiveData: true);
        }

        // GET /leaderboard/stage?id=<rallyRowKey>&stageSeq=<n>[&classId=<classId>]
        [HttpGet("stage")]
        public async Task<IActionResult> GetStageResults([FromQuery] string id, [FromQuery] int stageSeq, [FromQuery] string? classId)
        {
            FilterInputValidator.ValidateGuid("id", id);
            FilterInputValidator.ValidateNonNegativeInt("stageSeq", stageSeq.ToString());
            FilterInputValidator.ValidateClassId("classId", classId);

            // Get stage name/type from tblRallyStages
            string stageName = string.Empty;
            string stageType = string.Empty;
            await foreach (var entity in _rallyStagesClient.QueryAsync<TableEntity>(filter: ODataFilter.And(ODataFilter.PartitionKeyEq(id), ODataFilter.Eq("StageNumber", stageSeq.ToString())), maxPerPage: 1))
            {
                stageName = entity.GetString("StageName") ?? string.Empty;
                stageType = entity.GetString("StageType") ?? string.Empty;
                break;
            }

            // Get stage results for competitive stages - query all and filter by StageSequenceInt in memory
            // (StageSequence in table may not be zero-padded, so D3 format may not match)
            var filter = ODataFilter.PartitionKeyEq(id);
            var stageResults = new List<StageResultEntity>();
            await foreach (var entity in _stageResultsClient.QueryAsync<StageResultEntity>(filter: filter, maxPerPage: 200))
            {
                if (entity.StageSequenceInt == stageSeq)
                    stageResults.Add(entity);
            }

            if (stageResults.Count == 0)
                return Ok(new { stageSequence = stageSeq, stageName, items = Array.Empty<object>() });

            // Get entries for driver/co-driver/car info - BATCH FETCH
            var entrantIds = stageResults.Select(s => s.RowKey.Split('_')[0]).Distinct().ToList();
            var entries = await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                TableNames.tblEventEntries, id, entrantIds);

            // Filter by class if provided
            if (!string.IsNullOrEmpty(classId))
            {
                var filteredEntries = new Dictionary<string, EventEntryTableEntity>(StringComparer.OrdinalIgnoreCase);
                var filterClass = classId.Trim();
                foreach (var kvp in entries)
                {
                    var entryClass = (kvp.Value.Class ?? kvp.Value.RaceClass)?.Trim() ?? "";
                    if (string.Equals(entryClass, filterClass, StringComparison.OrdinalIgnoreCase))
                        filteredEntries[kvp.Key] = kvp.Value;
                }
                entries = filteredEntries;
            }

            // Rank once with the shared calculator (dense ranking, ties by RowKey order)
            var ranked = StagePositionCalculator.Rank(stageResults, entries);
            var items = new List<object>();
            foreach (var r in ranked)
            {
                entries.TryGetValue(r.EntrantId, out var entry);

                items.Add(new
                {
                    overallPosition = r.OverallPosition,
                    classPosition = r.ClassPosition > 0 ? r.ClassPosition : (int?)null,
                    entrantId = r.EntrantId,
                    driverName = entry?.DriverName,
                    coDriverName = entry?.CoDriverName,
                    raceNumber = entry?.RaceNumber,
                    raceClass = entry?.Class ?? entry?.RaceClass,
                    timeSeconds = r.Result.TimeSeconds,
                    status = r.Result.Status
                });
            }

            var response = new { stageSequence = stageSeq, stageName, items };

            // Stage results are live if any entrant hasn't finished
            var isLive = ranked.Any(r => r.Result.Status != "Finished");

            return CachedResult(response, stageResults, isLiveData: isLive);
        }

        // GET /leaderboard/retirements?id=<rallyRowKey>[&classId=<classId>]
        [HttpGet("retirements")]
        public async Task<IActionResult> GetRetirements([FromQuery] string id, [FromQuery] string? classId)
        {
            FilterInputValidator.ValidateGuid("id", id);
            FilterInputValidator.ValidateClassId("classId", classId);

            var filter = ODataFilter.And(
                ODataFilter.PartitionKeyEq(id),
                ODataFilter.Ne("Status", "Finished")
            );
            var leaderboard = new List<RallyLeaderboardEntity>();
            await foreach (var entity in _leaderboardClient.QueryAsync<RallyLeaderboardEntity>(filter: filter, maxPerPage: 200))
            {
                leaderboard.Add(entity);
            }

            if (leaderboard.Count == 0)
                return Ok(new { rallyRowKey = id, count = 0, items = Array.Empty<object>() });

            var entrantIds = leaderboard.Select(l => l.RowKey).Distinct().ToList();

            // Batch fetch entries
            var entries = await _batchService.BatchFetchByPartitionAndRowKeysAsync<EventEntryTableEntity>(
                TableNames.tblEventEntries, id, entrantIds);

            // Filter by class if provided
            if (!string.IsNullOrEmpty(classId))
            {
                var filteredEntries = new Dictionary<string, EventEntryTableEntity>(StringComparer.OrdinalIgnoreCase);
                var filterClass = classId.Trim();
                foreach (var kvp in entries)
                {
                    var entryClass = (kvp.Value.Class ?? kvp.Value.RaceClass)?.Trim() ?? "";
                    if (string.Equals(entryClass, filterClass, StringComparison.OrdinalIgnoreCase))
                        filteredEntries[kvp.Key] = kvp.Value;
                }
                entries = filteredEntries;
            }

            // Sort: StagesCompleted desc, then TotalTimeSeconds asc
            var sorted = leaderboard
                .Where(l => entries.ContainsKey(l.RowKey))
                .OrderByDescending(l => l.StagesCompleted)
                .ThenBy(l => l.TotalTimeSeconds ?? int.MaxValue)
                .ToList();

            var items = new List<object>();
            foreach (var l in sorted)
            {
                entries.TryGetValue(l.RowKey, out var entry);
                if (entry == null) continue;

                items.Add(new
                {
                    entrantId = l.RowKey,
                    driverName = entry?.DriverName ?? string.Empty,
                    coDriverName = entry?.CoDriverName ?? string.Empty,
                    raceNumber = entry?.RaceNumber ?? string.Empty,
                    raceClass = entry?.RaceClass ?? string.Empty,
                    status = l.Status,
                    retirementReason = l.Status,
                    stagesCompleted = l.StagesCompleted
                });
            }

            var response = new { rallyRowKey = id, count = items.Count, items };

            // Retirements are live data (rally in progress)
            return CachedResult(response, leaderboard, isLiveData: true);
        }
    }
}
