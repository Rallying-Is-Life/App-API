using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;
using App_API.Utilities;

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

            // Build OData filter using the new searchable columns
            var filterClauses = new List<string> { "PartitionKey eq 'car'" };

            // Text search on MakeLower, ModelLower, VRMLower (prefix match)
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qLower = q.ToLower();
                var nextChar = GetNextChar(qLower);
                var makeFilter = $"MakeLower ge '{ODataFilter.Escape(qLower)}' and MakeLower lt '{ODataFilter.Escape(nextChar)}'";
                var modelFilter = $"ModelLower ge '{ODataFilter.Escape(qLower)}' and ModelLower lt '{ODataFilter.Escape(nextChar)}'";
                var vrmFilter = $"VRMLower ge '{ODataFilter.Escape(qLower)}' and VRMLower lt '{ODataFilter.Escape(nextChar)}'";
                filterClauses.Add($"({makeFilter} or {modelFilter} or {vrmFilter})");
            }

            var filter = string.Join(" and ", filterClauses);

            var query = _carClient.QueryAsync<CarTableEntity>(
                filter: filter,
                maxPerPage: pageSize);

            var items = new List<CarTableEntity>();
            int count = 0;

            if (countOnly)
            {
                await foreach (var _ in _carClient.QueryAsync<CarTableEntity>(filter: filter))
                {
                    count++;
                }
                return Ok(new { count });
            }

            await foreach (var c in query)
            {
                items.Add(c);
                count++;
                if (count >= pageSize) break;
            }

            // Also get total count for pagination info
            var totalCount = 0;
            await foreach (var _ in _carClient.QueryAsync<CarTableEntity>(filter: filter))
            {
                totalCount++;
            }

            var pagedItems = items
                .OrderBy(c => c.Make + " " + c.Model + " " + c.VRM)
                .ToList();

            var response = new { count = totalCount, items = pagedItems };

            // Cars list is reference data (rarely changes)
            return CachedResult(response, items, isLiveData: false);
        }

        private static string GetNextChar(string s)
        {
            var chars = s.ToCharArray();
            for (int i = chars.Length - 1; i >= 0; i--)
            {
                if (chars[i] != char.MaxValue)
                {
                    chars[i] = (char)(chars[i] + 1);
                    return new string(chars, 0, i + 1);
                }
            }
            return s + " ";
        }
    }
}
