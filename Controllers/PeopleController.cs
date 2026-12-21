using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Azure.Data.Tables;
using App_API.Utilities;

namespace App_API.Controllers
{
    [AllowAnonymous]
    [Route("people")]
    public class PeopleController : CachedControllerBase
    {
        private readonly TableClient _personIndexClient;
        private readonly TableClient _peopleClient;
        private readonly TableStorageBatchService _batchService;
        private readonly ILogger<PeopleController> _logger;

        public PeopleController(TableClientFactory tableFactory, TableStorageBatchService batchService, ILogger<PeopleController> logger)
        {
            _personIndexClient = tableFactory.GetClient(TableNames.tblPersonEventIndex);
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
            _batchService = batchService;
            _logger = logger;
        }

        [HttpGet]
        public async Task<IActionResult> Get(
            [FromQuery] string? type = null,
            [FromQuery] string? role = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? q = null,
            [FromQuery] bool countOnly = false)
        {
            // Validate pagination parameters
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 1;
            if (pageSize > 100) pageSize = 100;

            var typeOrRole = (type ?? role ?? "").ToLower(); // directory search enabled
            var filterRole = typeOrRole.Contains("co") || typeOrRole.Contains("codriver") ? "CoDriver" : "Driver";
            FilterInputValidator.ValidateRole("filterRole", filterRole);

            // Validate search query if provided
            if (!string.IsNullOrWhiteSpace(q))
            {
                if (q.Length > 100)
                    throw new ArgumentException("Search query must be ≤ 100 characters", nameof(q));
                // Allow letters, numbers, spaces, hyphens, apostrophes for name search
                if (!System.Text.RegularExpressions.Regex.IsMatch(q, @"^[\p{L}\p{N}\s\-']+$"))
                    throw new ArgumentException("Search query contains invalid characters", nameof(q));
            }

            // Step 1: Get all personRowKeys that have at least one event with the filterRole
            // Also collect the index entities themselves for ETag generation
            var personRowKeysWithRole = new HashSet<string>();
            var indexEntitiesWithRole = new List<TableEntity>();
            try
            {
                await foreach (var e in _personIndexClient.QueryAsync<TableEntity>(filter: ODataFilter.Eq("Role", filterRole)))
                {
                    personRowKeysWithRole.Add(e.PartitionKey);
                    indexEntitiesWithRole.Add(e);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to query tblPersonEventIndex for Role={FilterRole}", filterRole);
                return StatusCode(500, "Failed to load person directory data");
            }

            // Step 2: Count ALL events for each person using batched queries
            // Batch-fetch all entities for the personRowKeys, grouped by PartitionKey to count events per person
            var personEventCounts = await _batchService.BatchCountEventsByPartitionKeyAsync(
                TableNames.tblPersonEventIndex,
                personRowKeysWithRole,
                HttpContext.RequestAborted);

            // Batch fetch all person details in one or few queries
            var personDetails = new Dictionary<string, (string FirstName, string Surname, string Country, string Region, string? Nickname, NicknamePosition? NicknamePosition)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                personDetails = await FetchPersonDetailsBatch(personEventCounts.Keys);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to batch-fetch person details for keys {Keys}. Returning empty list.", string.Join(",", personEventCounts.Keys));
                personDetails = new Dictionary<string, (string FirstName, string Surname, string Country, string Region, string? Nickname, NicknamePosition? NicknamePosition)>(StringComparer.OrdinalIgnoreCase);
            }

            // Build list of people with details
            var people = new List<object>();
            foreach (var kvp in personEventCounts)
            {
                var personRowKey = kvp.Key;
                var eventCount = kvp.Value;

                string first = "", surname = "", country = "", region = "";
                string? nickname = null;
                NicknamePosition? nicknamePosition = null;
                if (personDetails.TryGetValue(personRowKey, out var details))
                {
                    first = details.FirstName;
                    surname = details.Surname;
                    country = details.Country;
                    region = details.Region;
                    nickname = details.Nickname;
                    nicknamePosition = details.NicknamePosition;
                }

                var displayName = NameFormatter.FormatDisplayName(first, surname, nickname, nicknamePosition);

                // Apply search filter if provided — match first name, surname,
                // nickname, display name, country and region so people are
                // discoverable regardless of nickname position.
                if (!string.IsNullOrWhiteSpace(q))
                {
                    var qq = q.ToLower();
                    var matches = (first ?? "").ToLower().Contains(qq)
                               || (surname ?? "").ToLower().Contains(qq)
                               || (nickname ?? "").ToLower().Contains(qq)
                               || displayName.ToLower().Contains(qq)
                               || (country ?? "").ToLower().Contains(qq)
                               || (region ?? "").ToLower().Contains(qq);
                    if (!matches) continue;
                }

                string flagCode = FlagHelper.ParseFlagCode(country, region);
                people.Add(new { personRowKey, firstName = first, surname, nickname, nicknamePosition = nicknamePosition?.ToString(), displayName, country = country, region = region, role = filterRole, eventCount = eventCount, flagCode = flagCode });
            }

            var totalCount = people.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            // Apply paging
            var pagedItems = people
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            var response = new { count = totalCount, items = pagedItems };

            // People directory is reference data
            // We need entities for ETag - reuse the index entities we collected in Step 1
            return CachedResult(response, indexEntitiesWithRole, isLiveData: false);
        }

        /// <summary>
        /// Batch fetches person details for the given RowKeys using chunked OR filters.
        /// Returns a dictionary keyed by personRowKey for O(1) lookup.
        /// </summary>
        private async Task<Dictionary<string, (string FirstName, string Surname, string Country, string Region, string? Nickname, NicknamePosition? NicknamePosition)>> FetchPersonDetailsBatch(IEnumerable<string> personRowKeys)
        {
            var result = new Dictionary<string, (string FirstName, string Surname, string Country, string Region, string? Nickname, NicknamePosition? NicknamePosition)>(StringComparer.OrdinalIgnoreCase);
            var keys = personRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
                var filter = ODataFilter.Or(rowKeyFilters.ToArray());
                await foreach (var entity in _peopleClient.QueryAsync<TableEntity>(filter: filter))
                {
                    var rowKey = entity.RowKey;
                    var firstName = entity.GetString("FirstName") ?? "";
                    var surname = entity.GetString("Surname") ?? "";
                    var country = entity.GetString("Country") ?? "";
                    var region = entity.GetString("Region") ?? "";
                    var nickname = entity.GetString("Nickname");
                    var nicknamePositionStr = entity.GetString("NicknamePosition");
                    NicknamePosition? nicknamePosition = null;
                    if (nicknamePositionStr != null && Enum.TryParse<NicknamePosition>(nicknamePositionStr, out var parsedPosition))
                        nicknamePosition = parsedPosition;
                    result[rowKey] = (firstName, surname, country, region, nickname, nicknamePosition);
                }
            }

            return result;
        }
    }
}
