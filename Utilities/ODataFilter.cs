namespace App_API.Utilities;

/// <summary>
/// Safe OData filter construction for Azure Table Storage queries.
/// Prevents OData filter injection by escaping literal values.
/// Per OData spec: single quotes in string literals are escaped by doubling ('').
/// </summary>
public static class ODataFilter
{
    /// <summary>Escape a value for safe use in an OData string literal (doubles single quotes).</summary>
    public static string Escape(string? value) => value?.Replace("'", "''") ?? string.Empty;

    /// <summary>Equality filter: <c>Property eq 'value'</c></summary>
    public static string Eq(string property, string? value) => $"{property} eq '{Escape(value)}'";

    /// <summary>Inequality filter: <c>Property ne 'value'</c></summary>
    public static string Ne(string property, string? value) => $"{property} ne '{Escape(value)}'";

    /// <summary>Greater-than-or-equal filter: <c>Property ge 'value'</c></summary>
    public static string Ge(string property, string? value) => $"{property} ge '{Escape(value)}'";

    /// <summary>Less-than-or-equal filter: <c>Property le 'value'</c></summary>
    public static string Le(string property, string? value) => $"{property} le '{Escape(value)}'";

    /// <summary>Greater-than filter: <c>Property gt 'value'</c></summary>
    public static string Gt(string property, string? value) => $"{property} gt '{Escape(value)}'";

    /// <summary>Less-than filter: <c>Property lt 'value'</c></summary>
    public static string Lt(string property, string? value) => $"{property} lt '{Escape(value)}'";

    /// <summary>Combine clauses with <c>and</c> (skips empty/null clauses).</summary>
    public static string And(params string?[] clauses) => string.Join(" and ", clauses.Where(c => !string.IsNullOrEmpty(c)));

    /// <summary>Combine clauses with <c>or</c> (skips empty/null clauses).</summary>
    public static string Or(params string?[] clauses) => string.Join(" or ", clauses.Where(c => !string.IsNullOrEmpty(c)));

    /// <summary><c>PartitionKey eq 'value'</c></summary>
    public static string PartitionKeyEq(string? value) => Eq("PartitionKey", value);

    /// <summary><c>RowKey eq 'value'</c></summary>
    public static string RowKeyEq(string? value) => Eq("RowKey", value);

    /// <summary><c>PartitionKey eq 'pk' and RowKey eq 'rk'</c></summary>
    public static string PartitionKeyAndRowKey(string? partitionKey, string? rowKey) => And(PartitionKeyEq(partitionKey), RowKeyEq(rowKey));

    /// <summary><c>PartitionKey eq 'pk' and RowKey ge 'rk'</c></summary>
    public static string PartitionKeyAndRowKeyGe(string? partitionKey, string? rowKey) => And(PartitionKeyEq(partitionKey), Ge("RowKey", rowKey));

    /// <summary><c>PartitionKey eq 'pk' and RowKey lt 'rk'</c></summary>
    public static string PartitionKeyAndRowKeyLt(string? partitionKey, string? rowKey) => And(PartitionKeyEq(partitionKey), Lt("RowKey", rowKey));

    /// <summary>Range filter: <c>PartitionKey eq 'pk' and RowKey ge 'start' and RowKey lt 'end'</c></summary>
    public static string PartitionKeyAndRowKeyRange(string? partitionKey, string? rowKeyStart, string? rowKeyEnd) =>
        And(PartitionKeyEq(partitionKey), Ge("RowKey", rowKeyStart), Lt("RowKey", rowKeyEnd));
}
