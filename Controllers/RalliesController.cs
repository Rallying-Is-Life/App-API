using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;

namespace App_API.Controllers
{
    public class RalliesController : ControllerBase
    {
        private readonly TableClient _rallyClient;

        public RalliesController(TableClientFactory tableFactory)
        {
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
        }

        [HttpGet("/rallies")]
        [AllowAnonymous]
        public async Task<ActionResult<List<RallyTableEntity>>> Get(int page = 1, int size = 20)
        {
            var list = new List<RallyTableEntity>();
            await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 100)) { list.Add(r); }
            return list.OrderByDescending(r => r.EventDate)
                       .Skip((page - 1) * size).Take(size).ToList();
        }
    }
}
