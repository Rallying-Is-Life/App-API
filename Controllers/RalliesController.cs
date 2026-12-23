using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using Azure;
using System.Linq;
using System;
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
            string? sort = null)
        {
            // Validate pagination parameters
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 1;
            if (pageSize > 100) pageSize = 100;

            // Validate sort parameter
            var sortOrder = sort?.ToLowerInvariant() switch
            {
                "timestamp" => "timestamp",
                "eventdate" => "eventDate",
                _ => "eventDate" // default
            };

            // Validate search query if provided
            if (!string.IsNullOrWhiteSpace(q))
            {
                if (q.Length > 100)
                    throw new ArgumentException("Search query must be ≤ 100 characters", nameof(q));
                if (!System.Text.RegularExpressions.Regex.IsMatch(q, @"^[\p{L}\p{N}\s\-']+$"))
                    throw new ArgumentException("Search query contains invalid characters", nameof(q));
            }

            // Build OData filter using the searchable columns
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

            var allMatching = new List<RallyTableEntity>();
            await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(filter: filter))
            {
                allMatching.Add(r);
            }

            var totalCount = allMatching.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            // Apply sorting
            var orderedMatching = ApplyOrdering(allMatching, sortOrder);

            var pagedItems = orderedMatching
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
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
            return CachedResult(response, orderedMatching, isLiveData: false);
        }

        // Applies deterministic ordering to the rally collection.
        // "timestamp" orders by the Azure Table Storage Timestamp (the authoritative
        // server-side record creation/last-write time), descending.
        // Anything else orders by EventDate descending (the pre-existing default).
        internal static List<RallyTableEntity> ApplyOrdering(IEnumerable<RallyTableEntity> source, string sortOrder)
        {
            return sortOrder == "timestamp"
                ? source.OrderByDescending(r => r.Timestamp).ToList()
                : source.OrderByDescending(r => r.EventDate).ToList();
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
