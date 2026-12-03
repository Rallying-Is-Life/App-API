using Microsoft.Extensions.Configuration;

namespace App_API.Models
{
    /// <summary>
    /// Helper for generating flag image URLs from the configured CDN base URL.
    /// Uses AzureStoragePublicBaseUrl (e.g., https://media.loverallying.uk) with /flags/4x3/{code}.svg path.
    /// </summary>
    public static class FlagHelper
    {
        private static string? _baseUrl;

        /// <summary>
        /// Initializes the helper with the configuration. Call once at startup.
        /// </summary>
        public static void Initialize(IConfiguration configuration)
        {
            var publicBaseUrl = configuration["AzureStoragePublicBaseUrl"]
                                ?? Environment.GetEnvironmentVariable("AzureStoragePublicBaseUrl");
            if (!string.IsNullOrEmpty(publicBaseUrl))
            {
                _baseUrl = publicBaseUrl.TrimEnd('/') + "/flags/4x3";
            }
        }

        /// <summary>
        /// Gets the full CDN URL for a flag code (e.g., "gb", "gb-wls", "fr").
        /// Returns empty string if flagCode is null/empty or helper not initialized.
        /// </summary>
        public static string GetFlagUrl(string? flagCode)
        {
            if (string.IsNullOrEmpty(flagCode) || string.IsNullOrEmpty(_baseUrl))
                return string.Empty;

            return $"{_baseUrl}/{flagCode.ToLowerInvariant()}.svg";
        }

        /// <summary>
        /// Gets the full CDN URL for a country/region combination.
        /// Handles GB region codes (gb-wls, gb-sct, gb-eng, gb-nir) and falls back to country code.
        /// </summary>
        public static string GetFlagUrl(string? country, string? region)
        {
            var flagCode = ParseFlagCode(country, region);
            return GetFlagUrl(flagCode);
        }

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