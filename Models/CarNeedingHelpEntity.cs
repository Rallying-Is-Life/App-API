using Azure.Data.Tables;
namespace App_API.Models
{
    public class CarNeedingHelpEntity : TableEntityBase
    {
        public string RallyRowKey { get; set; } = string.Empty;
        public int Year { get; set; }
        public string EventName { get; set; } = string.Empty;
        public string RaceNumber { get; set; } = string.Empty;
        public string CarMake { get; set; } = string.Empty;
        public string CarModel { get; set; } = string.Empty;
        public string Driver { get; set; } = string.Empty;
        public string CoDriver { get; set; } = string.Empty;
    }
}
