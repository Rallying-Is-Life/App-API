using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;

namespace App_API.Controllers
{
    public class RecoveryController : ControllerBase
    {
        private readonly TableClient _recoveryClient;

        public RecoveryController(TableClientFactory tableFactory)
        {
            _recoveryClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
        }

        [HttpGet("/recovery")]
        [AllowAnonymous]
        public async Task<ActionResult<List<TableEntity>>> Get(int page = 1)
        {
            var list = new List<TableEntity>();
            await foreach (TableEntity r in _recoveryClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'recoveryUnit'")) { list.Add(r); }
            return list.OrderBy(x => x.RowKey ?? x.PartitionKey).Skip((page - 1) * 20).Take(20).ToList();
        }
    }
}
