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
        private readonly TableStorageBatchService _batchService;

        public CarProfileController(TableClientFactory tableFactory, TableStorageBatchService batchService)
        {
            _carClient = tableFactory.GetClient(TableNames.tblCars);
            _carIndexClient = tableFactory.GetClient(TableNames.tblCarEventIndex);
            _entriesClient = tableFactory.GetClient(TableNames.tblEventEntries);
            _batchService = batchService;
        }

        [HttpGet("/profiles/car")]
        [AllowAnonymous]
        public async Task<ActionResult> Get(string id)
        {
            var car = await _carClient.GetEntityAsync<CarTableEntity>("car", id);
            if (car.Value == null) return NotFound();

            var idxList = new List<CarEventIndex>();
            await foreach (var idx in _carIndexClient.QueryAsync<CarEventIndex>(filter: $"PartitionKey eq '{id}'")) { idxList.Add(idx); }

            // Collect all EventRowKeys for batch fetch
            var eventRowKeys = idxList.Select(e => e.EventRowKey).Where(rk => !string.IsNullOrEmpty(rk)).Distinct().ToList();

            // Batch fetch all entries (cross-partition query since each rally is different PartitionKey)
            var entries = await _batchService.BatchFetchByRowKeysAsync<TableEntity>(TableNames.tblEventEntries, eventRowKeys);

            var rallies = new List<object>();
            foreach (var e in idxList.OrderBy(x => x.EventDate))
            {
                string rallyRowKey = e.RowKey; // default fallback
                string entrantId = e.EventRowKey; // tblEventEntries.RowKey == leaderboard entrantId

                if (!string.IsNullOrEmpty(e.EventRowKey) && entries.TryGetValue(e.EventRowKey, out var entry))
                {
                    rallyRowKey = entry.PartitionKey ?? e.RowKey;
                }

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
