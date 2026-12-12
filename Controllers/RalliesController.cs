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

        public class RallyListItem
        {
            public int Year { get; set; }
            public string EventName { get; set; } = "";
            public string RowKey { get; set; } = "";
            public double CompetitiveDistanceKm { get; set; }
            public string DistanceUnit { get; set; } = "";
            public string FormattedDistance => DistanceUnits.Format(CompetitiveDistanceKm, DistanceUnit);
            public string? Country { get; set; }
            public string? Region { get; set; }
            public string? FlagCode { get; set; }
        }

        [HttpGet("/rallies")]
        [AllowAnonymous]
        public async Task<ActionResult<List<RallyListItem>>> Get(int page = 1, int size = 20)
        {
            var list = new List<RallyTableEntity>();
            await foreach (var r in _rallyClient.QueryAsync<RallyTableEntity>(maxPerPage: 100)) { list.Add(r); }
            return list.OrderByDescending(r => r.EventDate)
                       .Skip((page - 1) * size).Take(size)
                       .Select(r => new RallyListItem
                       {
                           Year = r.Year,
                           EventName = r.EventName,
                           RowKey = r.RowKey,
                           CompetitiveDistanceKm = r.CompetitiveDistanceKm,
                           DistanceUnit = r.DistanceUnit ?? "km",
                           Country = r.Country,
                           Region = r.Region,
                           FlagCode = r.FlagCode
                       })
                       .ToList();
        }
    }
}