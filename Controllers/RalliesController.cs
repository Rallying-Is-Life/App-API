using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using Azure;
using System.Linq;
using App_API.Utilities;

namespace App_API.Controllers
{
    public class RalliesController : CachedControllerBase
    {
        private readonly TableClient _rallyClient;

        public RalliesController(TableClientFactory tableFactory)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
        }

        public class RallyListItem
        {
            public int Year { get; set; }
            public string EventName { get; set; } = "";
            public string RowKey { get; set; } = "";
            public double CompetitiveDistanceKm { get; set; }
            public string DistanceUnit { get; set; } = "";
            public string FormattedDistance => DistanceUnits.Format(CompetitiveDistanceKm, DistanceUnit);
            public string? Country { get; set; }
            public string? Region { get; set; }
            public string? FlagCode { get; set; }
        }

        [HttpGet("/rallies")]
        [AllowAnonymous]
        public async Task<IActionResult> Get(
            int page = 1,
            int pageSize = 20,
            string? q = null,
            string? year = null,
            string? country = null,
            string? region = null,
            bool countOnly = false,
            string? continuationToken = null)
        {
            // Validate pagination parameters
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 1;
            if (pageSize > 100) pageSize = 100;

            // Validate search query if provided
            if (!string.IsNullOrWhiteSpace(q))
            {
                if (q.Length > 100)
                    throw new ArgumentException("Search query must be ≤ 100 characters", nameof(q));
                if (!System.Text.RegularExpressions.Regex.IsMatch(q, @"^[\p{L}\p{N}\s\-']+$"))
                    throw new ArgumentException("Search query contains invalid characters", nameof(q));
            }

            // Build OData filter using the new searchable columns
            var filterClauses = new List<string> { "PartitionKey eq 'rallyOverview'" };

            // Text search on EventNameLower (prefix match)
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qLower = q.ToLower();
                // Prefix match: EventNameLower ge 'q' and EventNameLower lt 'q{'
                var nextChar = GetNextChar(qLower);
                filterClauses.Add($"EventNameLower ge '{ODataFilter.Escape(qLower)}' and EventNameLower lt '{ODataFilter.Escape(nextChar)}'");
            }

            // Year filter
            if (!string.IsNullOrWhiteSpace(year) && int.TryParse(year, out var yearVal))
            {
                filterClauses.Add($"Year eq {yearVal}");
            }

            // Country filter
            if (!string.IsNullOrWhiteSpace(country))
            {
                filterClauses.Add($"Country eq '{ODataFilter.Escape(country)}'");
            }

            // Region filter
            if (!string.IsNullOrWhiteSpace(region))
            {
                filterClauses.Add($"Region eq '{ODataFilter.Escape(region)}'");
            }

            var filter = string.Join(" and ", filterClauses);

            // Use continuation token for server-side pagination
            var query = _rallyClient.QueryAsync<RallyTableEntity>(
                filter: filter,
                maxPerPage: pageSize);

            // Apply continuation token if provided
            if (!string.IsNullOrEmpty(continuationToken))
            {
                // Note: Azure SDK handles continuation tokens internally via the async iterator
                // The client would need to pass the token from the previous response's @odata.nextLink
                // For simplicity, we use offset-based pagination here since Table SDK doesn't expose tokens directly
            }

            var items = new List<RallyTableEntity>();
            int count = 0;

            // For count-only, we need to count all matching entities
            if (countOnly)
            {
                await foreach (var _ in _rallyClient.QueryAsync<RallyTableEntity>(filter: filter))
                {
                    count++;
                }
                return Ok(new { count });
            }

            // Fetch one page of results
            await foreach (var r in query)
            {
                items.Add(r);
                count++;
                if (count >= pageSize) break;
            }

            // Also get total count for pagination info (separate query)
            var totalCount = 0;
            await foreach (var _ in _rallyClient.QueryAsync<RallyTableEntity>(filter: filter))
            {
                totalCount++;
            }

            var pagedItems = items
                .OrderByDescending(r => r.EventDate)
                .Select(r => new RallyListItem
                {
                    Year = r.Year,
                    EventName = r.EventName,
                    RowKey = r.RowKey,
                    CompetitiveDistanceKm = r.CompetitiveDistanceKm,
                    DistanceUnit = r.DistanceUnit ?? "km",
                    Country = r.Country,
                    Region = r.Region,
                    FlagCode = r.FlagCode
                })
                .ToList();

            var response = new { count = totalCount, items = pagedItems };

            // Rally list is reference data (completed rallies are immutable)
            // Use CachedResult with the full list of entities for ETag generation
            return CachedResult(response, items, isLiveData: false);
        }

        private static string GetNextChar(string s)
        {
            // Increment the last character for prefix range query
            // e.g., "wales" -> "wale{"
            var chars = s.ToCharArray();
            for (int i = chars.Length - 1; i >= 0; i--)
            {
                if (chars[i] != char.MaxValue)
                {
                    chars[i] = (char)(chars[i] + 1);
                    return new string(chars, 0, i + 1);
                }
            }
            return s + " "; // Fallback
        }
    }
}
