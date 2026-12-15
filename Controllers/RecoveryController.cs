using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class RecoveryController : CachedControllerBase
    {
        private readonly TableClient _recoveryClient;

        public RecoveryController(TableClientFactory tableFactory)
        {
            _recoveryClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
        }

        [HttpGet("/recovery")]
        [AllowAnonymous]
        public async Task<IActionResult> Get(
            int page = 1,
            int pageSize = 20,
            string? q = null,
            bool countOnly = false)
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

            var list = new List<TableEntity>();
            await foreach (TableEntity r in _recoveryClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'recoveryUnit'")) { list.Add(r); }

            // Apply search filter on Name (RowKey) and any other fields
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                list = list.Where(r =>
                    (r.RowKey ?? "").ToLower().Contains(qq) ||
                    (r["Name"]?.ToString() ?? "").ToLower().Contains(qq)
                ).ToList();
            }

            list = list.OrderBy(x => x.RowKey ?? x.PartitionKey).ToList();
            var totalCount = list.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            var pagedItems = list
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            var response = new { count = totalCount, items = pagedItems };

            // Recovery units are reference data
            return CachedResult(response, list, isLiveData: false);
        }
    }
}
