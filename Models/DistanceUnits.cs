namespace App_API.Models
{
    /// <summary>
    /// Length unit helpers. Canonical storage unit is kilometres; other units are derived for display.
    /// </summary>
    public static class DistanceUnits
    {
        public const string Kilometres = "km";
        public const string Miles = "mi";

        public const double KmToMiles = 0.621371192;

        public static bool IsMiles(string unit) =>
            !string.IsNullOrWhiteSpace(unit) && unit.Trim().Equals(Miles, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>Convert a length expressed in <paramref name="unit"/> to canonical kilometres.</summary>
        public static double ToKilometres(double value, string unit) =>
            IsMiles(unit) ? value / KmToMiles : value;

        /// <summary>Convert canonical kilometres to <paramref name="displayUnit"/>.</summary>
        public static double FromKilometres(double kilometres, string displayUnit) =>
            IsMiles(displayUnit) ? kilometres * KmToMiles : kilometres;

        /// <summary>Format a canonical kilometre value for display in the requested unit, 1 decimal place.</summary>
        public static string Format(double kilometres, string displayUnit)
        {
            var unit = IsMiles(displayUnit) ? Miles : Kilometres;
            return Math.Round(FromKilometres(kilometres, unit), 1).ToString("0.0") + " " + unit;
        }
    }
}
