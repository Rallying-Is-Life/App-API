namespace App_API.Services
{
    /// <summary>
    /// Configuration options for Azure Table Storage connectivity.
    /// Bound from configuration section "TableStorage".
    /// </summary>
    public class TableStorageOptions
    {
        /// <summary>
        /// The Azure Table Storage service endpoint URI (e.g., https://&lt;account&gt;.table.core.windows.net).
        /// Required. No default.
        /// </summary>
        public string StorageUri { get; set; } = string.Empty;

        /// <summary>
        /// Maximum number of retry attempts for transient failures. Default: 3.
        /// </summary>
        public int MaxRetries { get; set; } = 3;

        /// <summary>
        /// Base delay for exponential backoff retry policy (milliseconds). Default: 800.
        /// </summary>
        public int RetryBaseDelayMs { get; set; } = 800;

        /// <summary>
        /// Maximum delay for retry policy (milliseconds). Default: 30000.
        /// </summary>
        public int RetryMaxDelayMs { get; set; } = 30000;

        /// <summary>
        /// Connect timeout for Table Service client (seconds). Default: 10.
        /// </summary>
        public int ConnectTimeoutSeconds { get; set; } = 10;

        /// <summary>
        /// Request timeout for Table operations (seconds). Default: 30.
        /// </summary>
        public int RequestTimeoutSeconds { get; set; } = 30;

        /// <summary>
        /// Batch size for chunked OR-filter queries in TableStorageBatchService. Default: 50.
        /// Azure Table Storage filter length limit is ~2KB; 50 GUID RowKeys fits safely.
        /// </summary>
        public int BatchFetchSize { get; set; } = 50;
    }
}
