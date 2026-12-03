using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class RescueController : ControllerBase
    {
        private readonly TableClient _rescueClient;

        public RescueController(TableClientFactory tableFactory)
        {
            _rescueClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
        }

        [HttpGet("/rescue")]
        [AllowAnonymous]
        public async Task<ActionResult<List<TableEntity>>> Get(int page = 1)
        {
            var list = new List<TableEntity>();
            await foreach (TableEntity r in _rescueClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'rescueUnit'")) { list.Add(r); }
            return list.OrderBy(x => x.RowKey ?? x.PartitionKey).Skip((page - 1) * 20).Take(20).ToList();
        }
    }
}
