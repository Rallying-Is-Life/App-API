namespace App_API.Utilities;

using System.Text.RegularExpressions;

/// <summary>
/// Input validation for user-controlled values used in OData filters and queries.
/// All validation methods throw <see cref="ArgumentException"/> on failure.
/// </summary>
public static class FilterInputValidator
{
    private static readonly Regex NameChars = new(@"^[\p{L}\p{N}\s\-']+$", RegexOptions.Compiled);
    private static readonly Regex SafeToken = new(@"^[\p{L}\p{N}\-]+$", RegexOptions.Compiled);

    /// <summary>Validates that <paramref name="value"/> is a valid GUID.</summary>
    public static void ValidateGuid(string paramName, string? value)
    {
        if (!Guid.TryParse(value, out _))
            throw new ArgumentException($"{paramName} must be a valid GUID", paramName);
    }

    /// <summary>Validates that <paramref name="value"/> is a non-empty string within length bounds.</summary>
    public static void ValidateRequiredString(string paramName, string? value, int maxLength = 256)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{paramName} is required", paramName);
        if (value.Length > maxLength)
            throw new ArgumentException($"{paramName} must be ≤ {maxLength} characters", paramName);
    }

    /// <summary>Validates a person name (first/last): letters, numbers, spaces, hyphens, apostrophes.</summary>
    public static void ValidateName(string paramName, string? value, int maxLength = 100)
    {
        ValidateRequiredString(paramName, value, maxLength);
        if (!NameChars.IsMatch(value!))
            throw new ArgumentException($"{paramName} contains invalid characters", paramName);
    }

    /// <summary>Validates a non-negative integer (e.g., stage sequence).</summary>
    public static void ValidateNonNegativeInt(string paramName, string? value)
    {
        if (!int.TryParse(value, out var n) || n < 0)
            throw new ArgumentException($"{paramName} must be a non-negative integer", paramName);
    }

    /// <summary>Validates a positive integer.</summary>
    public static void ValidatePositiveInt(string paramName, string? value)
    {
        if (!int.TryParse(value, out var n) || n <= 0)
            throw new ArgumentException($"{paramName} must be a positive integer", paramName);
    }

    /// <summary>Validates against a known allowlist (case-insensitive).</summary>
    public static void ValidateAllowlist(string paramName, string? value, params string[] allowed)
    {
        ValidateRequiredString(paramName, value);
        if (!allowed.Any(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"{paramName} must be one of: {string.Join(", ", allowed)}", paramName);
    }

    /// <summary>Validates a stage type.</summary>
    public static void ValidateStageType(string paramName, string? value)
        => ValidateAllowlist(paramName, value, "SpecialStage", "RoadSection", "Service");

    /// <summary>Validates a role type (Driver, CoDriver, Marshall, Rescue, Recovery, Admin).</summary>
    public static void ValidateRole(string paramName, string? value)
        => ValidateAllowlist(paramName, value, "Driver", "CoDriver", "Marshall", "Rescue", "Recovery", "Admin");

    /// <summary>Validates a class ID: alphanumeric + hyphen only.</summary>
    public static void ValidateClassId(string paramName, string? value, int maxLength = 50)
    {
        if (string.IsNullOrWhiteSpace(value))
            return; // optional
        if (value.Length > maxLength)
            throw new ArgumentException($"{paramName} must be ≤ {maxLength} characters", paramName);
        if (!SafeToken.IsMatch(value))
            throw new ArgumentException($"{paramName} contains invalid characters", paramName);
    }

    /// <summary>Validates an Entra object ID (GUID).</summary>
    public static void ValidateEntraObjectId(string paramName, string? value) => ValidateGuid(paramName, value);
}
