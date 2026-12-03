using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace App_API.Services
{
    /// <summary>
    /// Factory for creating TableClient instances with shared configuration, managed identity authentication,
    /// centralized retry policy, timeouts, and structured logging.
    /// Registered as a singleton in DI. All table clients share the same TableServiceClient and credential.
    /// </summary>
    public sealed class TableClientFactory
    {
        private readonly TableServiceClient _serviceClient;
        private readonly ILogger<TableClientFactory> _logger;

        public TableClientFactory(IOptions<TableStorageOptions> options, ILogger<TableClientFactory> logger)
        {
            _logger = logger;

            var opts = options.Value;
            if (string.IsNullOrWhiteSpace(opts.StorageUri))
            {
                throw new InvalidOperationException("TableStorage:StorageUri is not configured. Set the 'TableStorage__StorageUri' app setting or environment variable.");
            }

            var uri = new Uri(opts.StorageUri);

            var tableClientOptions = new TableClientOptions
            {
                Retry =
                {
                    MaxRetries = opts.MaxRetries,
                    Delay = TimeSpan.FromMilliseconds(opts.RetryBaseDelayMs),
                    MaxDelay = TimeSpan.FromMilliseconds(opts.RetryMaxDelayMs),
                    Mode = RetryMode.Exponential,
                    NetworkTimeout = TimeSpan.FromSeconds(opts.RequestTimeoutSeconds)
                },
                // Default connection timeout is handled by the underlying HTTP pipeline
            };

            _serviceClient = new TableServiceClient(uri, new DefaultAzureCredential(), tableClientOptions);

            _logger.LogInformation("TableClientFactory initialized for {StorageUri} with MaxRetries={MaxRetries}, RetryBaseDelayMs={RetryBaseDelayMs}, RequestTimeoutSeconds={RequestTimeoutSeconds}",
                opts.StorageUri, opts.MaxRetries, opts.RetryBaseDelayMs, opts.RequestTimeoutSeconds);
        }

        /// <summary>
        /// Gets a TableClient for the specified table name. Creates the table if it doesn't exist.
        /// </summary>
        /// <param name="tableName">Table name from <see cref="Models.TableNames"/>.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Configured TableClient ready to use.</returns>
        public async Task<TableClient> GetClientAsync(string tableName, CancellationToken cancellationToken = default)
        {
            var client = _serviceClient.GetTableClient(tableName);
            await client.CreateIfNotExistsAsync(cancellationToken);
            _logger.LogDebug("TableClient created/verified for table {TableName}", tableName);
            return client;
        }

        /// <summary>
        /// Gets a TableClient for the specified table name without ensuring the table exists.
        /// Use when the table is guaranteed to exist (e.g., after startup initialization).
        /// </summary>
        /// <param name="tableName">Table name from <see cref="Models.TableNames"/>.</param>
        /// <returns>Configured TableClient ready to use.</returns>
        public TableClient GetClient(string tableName)
        {
            var client = _serviceClient.GetTableClient(tableName);
            _logger.LogDebug("TableClient retrieved for existing table {TableName}", tableName);
            return client;
        }
    }
}
