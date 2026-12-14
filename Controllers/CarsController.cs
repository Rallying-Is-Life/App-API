using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class CarsController : ControllerBase
    {
        private readonly TableClient _carClient;

        public CarsController(TableClientFactory tableFactory)
        {
            _carClient = tableFactory.GetClient(TableNames.tblCars);
        }

        [HttpGet("/cars")]
        [AllowAnonymous]
        public async Task<ActionResult> Get(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? q = null,
            [FromQuery] bool countOnly = false,
            [FromQuery] string? continuationToken = null)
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

            // Use partition-aware query with continuation tokens for server-side paging
            // Cars are stored with PartitionKey = "car"
            var query = _carClient.QueryAsync<CarTableEntity>(filter: "PartitionKey eq 'car'", maxPerPage: pageSize);

            string? nextContinuationToken = null;
            var items = new List<CarTableEntity>();

            // If continuationToken provided, resume from that page; otherwise start from beginning
            // Note: For page > 1 without continuationToken, we fall back to page-based skip (less efficient)
            // but this maintains backward compatibility for first page
            await foreach (var pageResult in query.AsPages(continuationToken, pageSize))
            {
                items.AddRange(pageResult.Values);
                nextContinuationToken = pageResult.ContinuationToken;

                // For search, we need all items to filter in-memory (Table Storage doesn't support full-text search)
                // But we can stop early if we have enough for the requested page without search
                if (string.IsNullOrWhiteSpace(q) && items.Count >= pageSize)
                {
                    // We have enough items for the first page
                    if (string.IsNullOrEmpty(continuationToken) && page == 1)
                        break;
                }

                // If no continuation token, we've got all items
                if (string.IsNullOrEmpty(nextContinuationToken))
                    break;
            }

            // Apply search filter in-memory (Table Storage OData doesn't support contains)
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                items = items.Where(c => (c.Make ?? "").ToLower().Contains(qq)
                                    || (c.Model ?? "").ToLower().Contains(qq)
                                    || (c.VRM ?? "").ToLower().Contains(qq)).ToList();
            }

            items = items.OrderBy(c => c.Make + " " + c.Model + " " + c.VRM).ToList();
            var totalCount = items.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            // Apply paging for in-memory filtered results
            var pagedItems = items
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            // Build response with optional continuation token
            object response;
            if (!string.IsNullOrEmpty(nextContinuationToken))
            {
                response = new { count = totalCount, items = pagedItems, continuationToken = nextContinuationToken };
            }
            else
            {
                response = new { count = totalCount, items = pagedItems };
            }

            return Ok(response);
        }
    }
}
