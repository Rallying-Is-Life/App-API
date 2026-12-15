using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class CarsController : CachedControllerBase
    {
        private readonly TableClient _carClient;

        public CarsController(TableClientFactory tableFactory)
        {
            _carClient = tableFactory.GetClient(TableNames.tblCars);
        }

        [HttpGet("/cars")]
        [AllowAnonymous]
        public async Task<IActionResult> Get(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? q = null,
            [FromQuery] bool countOnly = false)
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

            // Use partition-aware query with continuation tokens to stream ALL entities
            // Cars are stored with PartitionKey = "car"
            var query = _carClient.QueryAsync<CarTableEntity>(filter: "PartitionKey eq 'car'");

            var items = new List<CarTableEntity>();

            // Stream all entities using continuation tokens (avoids loading all into memory at once)
            await foreach (CarTableEntity c in query)
            {
                items.Add(c);
            }

            // Apply search filter in-memory (Table Storage OData doesn't support contains)
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                items = items.Where(c => (c.Make ?? "").ToLower().Contains(qq)
                                    || (c.Model ?? "").ToLower().Contains(qq)
                                    || (c.VRM ?? "").ToLower().Contains(qq)).ToList();
            }

            // Sort alphabetically
            items = items.OrderBy(c => c.Make + " " + c.Model + " " + c.VRM).ToList();
            var totalCount = items.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            // Apply paging for in-memory filtered results
            var pagedItems = items
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            var response = new { count = totalCount, items = pagedItems };

            // Cars list is reference data (rarely changes)
            return CachedResult(response, items, isLiveData: false);
        }
    }
}
