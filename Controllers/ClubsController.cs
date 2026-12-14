using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class ClubsController : ControllerBase
    {
        private readonly TableClient _clubClient;

        public ClubsController(TableClientFactory tableFactory)
        {
            _clubClient = tableFactory.GetClient(TableNames.tblClubDetails);
        }

        [HttpGet("/clubs")]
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
            // Clubs are stored with PartitionKey = "club"
            var query = _clubClient.QueryAsync<ClubTableEntity>(filter: "PartitionKey eq 'club'", maxPerPage: pageSize);

            string? nextContinuationToken = null;
            var items = new List<ClubTableEntity>();

            await foreach (var pageResult in query.AsPages(continuationToken, pageSize))
            {
                items.AddRange(pageResult.Values);
                nextContinuationToken = pageResult.ContinuationToken;

                if (string.IsNullOrWhiteSpace(q) && items.Count >= pageSize)
                {
                    if (string.IsNullOrEmpty(continuationToken) && page == 1)
                        break;
                }

                if (string.IsNullOrEmpty(nextContinuationToken))
                    break;
            }

            // Apply search filter in-memory (Table Storage OData doesn't support contains)
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                items = items.Where(c => (c.ClubName ?? "").ToLower().Contains(qq)).ToList();
            }

            items = items.OrderBy(c => c.ClubName).ToList();
            var totalCount = items.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            var pagedItems = items
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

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
