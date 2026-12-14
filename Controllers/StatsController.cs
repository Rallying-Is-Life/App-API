using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Collections.Generic;

namespace App_API.Controllers
{
    public class StatsController : ControllerBase
    {
        private readonly TableClient _clubClient;
        private readonly TableClient _rallyClient;
        private readonly TableClient _stageClient;
        private readonly TableClient _carClient;
        private readonly TableClient _rescueRecoveryClient;
        private readonly TableClient _personIndexClient;

        public StatsController(TableClientFactory tableFactory)
        {
            _clubClient = tableFactory.GetClient(TableNames.tblClubDetails);
            _rallyClient = tableFactory.GetClient(TableNames.tblRallyDetails);
            _stageClient = tableFactory.GetClient(TableNames.tblRallyStages);
            _carClient = tableFactory.GetClient(TableNames.tblCars);
            _rescueRecoveryClient = tableFactory.GetClient(TableNames.tblRescueRecoveryUnits);
            _personIndexClient = tableFactory.GetClient(TableNames.tblPersonEventIndex);
        }

        [HttpGet("/stats")]
        [AllowAnonymous]
        public async Task<IActionResult> Get()
        {
            // Partition-aware counts where possible
            // Clubs: PartitionKey = "clubOverview"
            int C = 0;
            await foreach (var _ in _clubClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'clubOverview'")) C++;

            // Rallies: each rally is its own partition - no partition filter possible
            int R = 0;
            await foreach (var _ in _rallyClient.QueryAsync<TableEntity>()) R++;

            // Stages: PartitionKey = rally RowKey - no partition filter for all stages
            int S = 0;
            await foreach (var _ in _stageClient.QueryAsync<TableEntity>()) S++;

            // Cars: PartitionKey = "car"
            int cars = 0;
            await foreach (var _ in _carClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'car'")) cars++;

            // Rescue/Recovery: PartitionKey = "rescueUnit" / "recoveryUnit" (already partitioned)
            int rescue = 0, recovery = 0;
            await foreach (var _ in _rescueRecoveryClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'rescueUnit'")) rescue++;
            await foreach (var _ in _rescueRecoveryClient.QueryAsync<TableEntity>(filter: "PartitionKey eq 'recoveryUnit'")) recovery++;

            // People: use existing Role filter (already efficient)
            var driverPersonKeys = new HashSet<string>();
            var coDriverPersonKeys = new HashSet<string>();

            await foreach (var e in _personIndexClient.QueryAsync<TableEntity>(filter: "Role eq 'Driver'"))
            {
                driverPersonKeys.Add(e.PartitionKey);
            }
            await foreach (var e in _personIndexClient.QueryAsync<TableEntity>(filter: "Role eq 'CoDriver'"))
            {
                coDriverPersonKeys.Add(e.PartitionKey);
            }

            return Ok(new
            {
                clubs = C,
                rallies = R,
                stages = S,
                cars = cars,
                rescueUnits = rescue,
                recoveryUnits = recovery,
                drivers = driverPersonKeys.Count,
                coDrivers = coDriverPersonKeys.Count
            });
        }
    }
}
