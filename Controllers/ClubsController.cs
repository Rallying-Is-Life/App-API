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

            var list = new List<ClubTableEntity>();
            await foreach (ClubTableEntity c in _clubClient.QueryAsync<ClubTableEntity>()) { list.Add(c); }

            // Apply search filter
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                list = list.Where(c => (c.ClubName ?? "").ToLower().Contains(qq)).ToList();
            }

            list = list.OrderBy(c => c.ClubName).ToList();
            var totalCount = list.Count;

            if (countOnly)
                return Ok(new { count = totalCount });

            var pagedItems = list
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return Ok(new { count = totalCount, items = pagedItems });
        }
    }
}
