using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;

namespace App_API.Controllers
{
    public class CarProfileController : ControllerBase
    {
        private readonly TableClient _carClient;
        private readonly TableClient _carIndexClient;
        private readonly TableClient _entriesClient;

        public CarProfileController(TableClientFactory tableFactory)
        {
            _carClient = tableFactory.GetClient(TableNames.tblCars);
            _carIndexClient = tableFactory.GetClient(TableNames.tblCarEventIndex);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
        }

        [HttpGet("/profiles/car")]
        [AllowAnonymous]
        public async Task<ActionResult> Get(string id)
        {
            var car = await _carClient.GetEntityAsync<CarTableEntity>("car", id);
            if (car.Value == null) return NotFound();

            var idxList = new List<CarEventIndex>();
            await foreach (var idx in _carIndexClient.QueryAsync<CarEventIndex>(filter: $"PartitionKey eq '{id}'")) { idxList.Add(idx); }

            var rallies = new List<object>();
            foreach (var e in idxList.OrderBy(x => x.EventDate))
            {
                string rallyRowKey = e.RowKey; // default fallback
                string entrantId = e.EventRowKey; // tblEventEntries.RowKey == leaderboard entrantId
                try
                {
                    await foreach (var ent in _entriesClient.QueryAsync<TableEntity>(filter: $"RowKey eq '{e.EventRowKey}'"))
                    {
                        rallyRowKey = ent.PartitionKey ?? e.RowKey;
                        break;
                    }
                }
                catch { }
                rallies.Add(new
                {
                    year = e.EventYear > 0 ? e.EventYear : (e.EventDate?.Year ?? 0),
                    rallyName = (!string.IsNullOrEmpty(e.EventName) ? e.EventName : (e.RowKey ?? "—")),
                    rallyRowKey = rallyRowKey,
                    entrantId = entrantId
                });
            }
            return Ok(new
            {
                make = car.Value.Make,
                model = car.Value.Model,
                vrm = car.Value.VRM,
                rowKey = car.Value.RowKey,
                rallies = rallies
            });
        }
    }
}
