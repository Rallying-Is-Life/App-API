using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;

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
        public async Task<ActionResult<List<ClubTableEntity>>> Get([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        {
            var list = new List<ClubTableEntity>();
            await foreach (ClubTableEntity c in _clubClient.QueryAsync<ClubTableEntity>()) { list.Add(c); }
            list = list.OrderBy(c => c.ClubName).ToList();
            return list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        }
    }
}
