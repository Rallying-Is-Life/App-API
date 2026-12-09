namespace App_API.Models
{
    /// <summary>
    /// Helper for parsing flag codes from country/region.
    /// API returns flag codes (e.g., "gb", "gb-wls", "fr"); consumers build URLs.
    /// </summary>
    public static class FlagHelper
    {
        /// <summary>
        /// Parses a flag code from country and region.
        /// </summary>
        public static string ParseFlagCode(string? country, string? region)
        {
            if (string.IsNullOrEmpty(country))
                return string.Empty;

            if (country.Equals("GB", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(region))
                    return "gb";

                return region.ToLower() switch
                {
                    "wales" => "gb-wls",
                    "scotland" => "gb-sct",
                    "england" => "gb-eng",
                    "northern ireland" => "gb-nir",
                    "ni" => "gb-nir",
                    _ => "gb"
                };
            }

            return country.ToLower();
        }
    }
}
