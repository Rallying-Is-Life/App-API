using Azure.Data.Tables;
namespace App_API.Models
{
    public class CarTableEntity : TableEntityBase
    {
        public string Make { get; set; } = "";
        public string Model { get; set; } = "";
        public string VRM { get; set; } = "";
        public string VIN { get; set; } = "";
        public string MakeLower { get; set; } = string.Empty;
        public string ModelLower { get; set; } = string.Empty;
        public string VRMLower { get; set; } = string.Empty;
    }
}
