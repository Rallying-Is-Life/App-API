using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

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

            // Rallies: each rally in its own partition - no partition filter possible
            // Stream all entities using continuation tokens
            var query = _rallyClient.QueryAsync<RallyTableEntity>();

            var items = new List<RallyTableEntity>();

            await foreach (var r in query)
            {
                items.Add(r);
            }

            // Apply search filter in-memory
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                items = items.Where(r =>
                    (r.EventName ?? "").ToLower().Contains(qq) ||
                    (r.Country ?? "").ToLower().Contains(qq) ||
                    (r.Region ?? "").ToLower().Contains(qq)
                ).ToList();
            }

            var orderedList = items.OrderByDescending(r => r.EventDate).ToList();
            var totalCount = orderedList.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            var pagedItems = orderedList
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
            return CachedResult(response, items, isLiveData: false);
        }
    }
}
