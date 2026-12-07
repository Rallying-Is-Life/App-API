using App_API.Models;
using App_API.Services;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;
using System.Linq;
using Microsoft.AspNetCore.Authorization;

namespace App_API.Controllers
{
    public class CarsController : ControllerBase
    {
        private readonly TableClient _carClient;

        public CarsController(TableClientFactory tableFactory)
        {
            _carClient = tableFactory.GetClient(TableNames.tblCars);
        }

        [HttpGet("/cars")]
        [AllowAnonymous]
        public async Task<ActionResult<List<CarTableEntity>>> Get([FromQuery] int page = 1, [FromQuery] int size = 20, [FromQuery] string? q = null, [FromQuery] bool countOnly = false)
        {
            var list = new List<CarTableEntity>();
            await foreach (CarTableEntity c in _carClient.QueryAsync<CarTableEntity>()) { list.Add(c); }
            if (!string.IsNullOrWhiteSpace(q))
            {
                var qq = q.ToLower();
                list = list.Where(c => (c.Make ?? "").ToLower().Contains(qq) || (c.Model ?? "").ToLower().Contains(qq) || (c.VRM ?? "").ToLower().Contains(qq)).ToList();
            }
            list = list.OrderBy(c => c.Make + " " + c.Model + " " + c.VRM).ToList();
            if (countOnly) return Ok(new { count = list.Count });
            return list.Skip((page - 1) * size).Take(size).ToList();
        }
    }
}
