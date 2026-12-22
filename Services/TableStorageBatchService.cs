using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using App_API.Models;
using App_API.Utilities;
using System.Diagnostics;

namespace App_API.Services
{
    /// <summary>
    /// Shared service for batched Table Storage queries using chunked OR filters.
    /// Eliminates duplicated batch-fetch logic across controllers and provides consistent
    /// telemetry, error handling, and performance characteristics.
    /// </summary>
    public sealed class TableStorageBatchService
    {
        private readonly TableClientFactory _tableFactory;
        private readonly ILogger<TableStorageBatchService> _logger;
        private readonly int _batchSize;

        public TableStorageBatchService(
            TableClientFactory tableFactory,
            ILogger<TableStorageBatchService> logger,
            IOptions<TableStorageOptions> options)
        {
            _tableFactory = tableFactory;
            _logger = logger;
            _batchSize = options.Value.BatchFetchSize > 0 ? options.Value.BatchFetchSize : 50;
        }

        /// <summary>
        /// Batch fetches entities by RowKey within a single PartitionKey.
        /// Used for tables where all entities share the same PartitionKey (e.g., tblEventEntries per rally).
        /// </summary>
        /// <typeparam name="T">Entity type implementing ITableEntity.</typeparam>
        /// <param name="tableName">Table name from TableNames.</param>
        /// <param name="partitionKey">The PartitionKey to query within.</param>
        /// <param name="rowKeys">RowKeys to fetch.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by RowKey for O(1) lookup.</returns>
        public async Task<Dictionary<string, T>> BatchFetchByPartitionAndRowKeysAsync<T>(
            string tableName,
            string partitionKey,
            IEnumerable<string> rowKeys,
            CancellationToken ct = default) where T : class, ITableEntity, new()
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            var keys = rowKeys
                .Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (keys.Count == 0)
            {
                _logger.LogDebug("BatchFetchByPartitionAndRowKeysAsync: empty keys for table {TableName}, partition {PartitionKey}", tableName, partitionKey);
                return result;
            }

            var client = _tableFactory.GetClient(tableName);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                for (int i = 0; i < keys.Count; i += _batchSize)
                {
                    ct.ThrowIfCancellationRequested();

                    var batch = keys.Skip(i).Take(_batchSize).ToList();
                    var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                    var filter = ODataFilter.And(ODataFilter.PartitionKeyEq(partitionKey), ODataFilter.Or(rowKeyFilters.ToArray()));

                    await foreach (var entity in client.QueryAsync<T>(filter: filter, cancellationToken: ct))
                    {
                        result[entity.RowKey] = entity;
                        entityCount++;
                    }
                    queryCount++;
                }

                _logger.LogInformation(
                    "BatchFetchByPartitionAndRowKeysAsync: table={TableName} partition={PartitionKey} requested={Requested} returned={Returned} queries={Queries} ms={Ms}",
                    tableName, partitionKey, keys.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchFetchByPartitionAndRowKeysAsync failed: table={TableName} partition={PartitionKey} keys={KeyCount}", tableName, partitionKey, keys.Count);
                throw;
            }
        }

        /// <summary>
        /// Batch fetches entities by RowKey across all partitions (cross-partition query).
        /// Used for tables with a single partition or when PartitionKey varies (e.g., tblPeople, tblCars).
        /// </summary>
        /// <typeparam name="T">Entity type implementing ITableEntity.</typeparam>
        /// <param name="tableName">Table name from TableNames.</param>
        /// <param name="rowKeys">RowKeys to fetch.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by RowKey for O(1) lookup.</returns>
        public async Task<Dictionary<string, T>> BatchFetchByRowKeysAsync<T>(
            string tableName,
            IEnumerable<string> rowKeys,
            CancellationToken ct = default) where T : class, ITableEntity, new()
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            var keys = rowKeys
                .Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (keys.Count == 0)
            {
                _logger.LogDebug("BatchFetchByRowKeysAsync: empty keys for table {TableName}", tableName);
                return result;
            }

            var client = _tableFactory.GetClient(tableName);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                for (int i = 0; i < keys.Count; i += _batchSize)
                {
                    ct.ThrowIfCancellationRequested();

                    var batch = keys.Skip(i).Take(_batchSize).ToList();
                    var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                    var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                    await foreach (var entity in client.QueryAsync<T>(filter: filter, cancellationToken: ct))
                    {
                        result[entity.RowKey] = entity;
                        entityCount++;
                    }
                    queryCount++;
                }

                _logger.LogInformation(
                    "BatchFetchByRowKeysAsync: table={TableName} requested={Requested} returned={Returned} queries={Queries} ms={Ms}",
                    tableName, keys.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchFetchByRowKeysAsync failed: table={TableName} keys={KeyCount}", tableName, keys.Count);
                throw;
            }
        }

        /// <summary>
        /// Batch fetches entities by composite key (PartitionKey + RowKey).
        /// Used for tables where both keys are required (e.g., tblRallyLeaderboard with PK=rallyRowKey, RK=entrantId).
        /// </summary>
        /// <typeparam name="T">Entity type implementing ITableEntity.</typeparam>
        /// <param name="tableName">Table name from TableNames.</param>
        /// <param name="keys">Collection of (PartitionKey, RowKey) tuples to fetch.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by "{PartitionKey}_{RowKey}" for O(1) lookup.</returns>
        public async Task<Dictionary<string, T>> BatchFetchByCompositeKeysAsync<T>(
            string tableName,
            IEnumerable<(string PartitionKey, string RowKey)> keys,
            CancellationToken ct = default) where T : class, ITableEntity, new()
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            var validKeys = keys
                .Where(k => !string.IsNullOrEmpty(k.PartitionKey) && !string.IsNullOrEmpty(k.RowKey))
                .Distinct()
                .ToList();

            if (validKeys.Count == 0)
            {
                _logger.LogDebug("BatchFetchByCompositeKeysAsync: empty keys for table {TableName}", tableName);
                return result;
            }

            var client = _tableFactory.GetClient(tableName);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                // Group by PartitionKey to batch per partition
                var grouped = validKeys.GroupBy(k => k.PartitionKey, StringComparer.OrdinalIgnoreCase);

                foreach (var partitionGroup in grouped)
                {
                    var partitionKey = partitionGroup.Key;
                    var rowKeys = partitionGroup.Select(k => k.RowKey).ToList();

                    for (int i = 0; i < rowKeys.Count; i += _batchSize)
                    {
                        ct.ThrowIfCancellationRequested();

                        var batch = rowKeys.Skip(i).Take(_batchSize).ToList();
                        var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                        var filter = ODataFilter.And(ODataFilter.PartitionKeyEq(partitionKey), ODataFilter.Or(rowKeyFilters.ToArray()));

                        await foreach (var entity in client.QueryAsync<T>(filter: filter, cancellationToken: ct))
                        {
                            var compositeKey = $"{entity.PartitionKey}_{entity.RowKey}";
                            result[compositeKey] = entity;
                            entityCount++;
                        }
                        queryCount++;
                    }
                }

                _logger.LogInformation(
                    "BatchFetchByCompositeKeysAsync: table={TableName} requested={Requested} returned={Returned} queries={Queries} ms={Ms}",
                    tableName, validKeys.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchFetchByCompositeKeysAsync failed: table={TableName} keys={KeyCount}", tableName, validKeys.Count);
                throw;
            }
        }

        /// <summary>
        /// Batch fetches person details (FirstName, Surname, Country, Region, FlagCode) by RowKey.
        /// Common projection used by leaderboards, profiles, and statistics.
        /// </summary>
        /// <param name="personRowKeys">Person RowKeys to fetch.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by personRowKey with (FirstName, Surname, Country, Region, FlagCode).</returns>
        public async Task<Dictionary<string, (string FirstName, string Surname, string Country, string Region, string FlagCode)>>
            BatchFetchPeopleDetailsAsync(IEnumerable<string> personRowKeys, CancellationToken ct = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, (string FirstName, string Surname, string Country, string Region, string FlagCode)>(StringComparer.OrdinalIgnoreCase);
            var keys = personRowKeys
                .Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (keys.Count == 0)
            {
                _logger.LogDebug("BatchFetchPeopleDetailsAsync: empty keys");
                return result;
            }

            var client = _tableFactory.GetClient(TableNames.tblPeople);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                for (int i = 0; i < keys.Count; i += _batchSize)
                {
                    ct.ThrowIfCancellationRequested();

                    var batch = keys.Skip(i).Take(_batchSize).ToList();
                    var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                    var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                    await foreach (var entity in client.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
                    {
                        var firstName = entity.GetString("FirstName") ?? string.Empty;
                        var surname = entity.GetString("Surname") ?? string.Empty;
                        var country = entity.GetString("Country") ?? string.Empty;
                        var region = entity.GetString("Region") ?? string.Empty;
                        var flagCode = FlagHelper.ParseFlagCode(country, region);

                        result[entity.RowKey] = (firstName, surname, country, region, flagCode);
                        entityCount++;
                    }
                    queryCount++;
                }

                _logger.LogInformation(
                    "BatchFetchPeopleDetailsAsync: requested={Requested} returned={Returned} queries={Queries} ms={Ms}",
                    keys.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchFetchPeopleDetailsAsync failed: keys={KeyCount}", keys.Count);
                throw;
            }
        }

        /// <summary>
        /// Batch counts events per person across the given partition keys in tblPersonEventIndex.
        /// Groups entities by PartitionKey and increments count per group.
        /// Used to replace N+1 sequential partition queries with a small number of batched queries.
        /// </summary>
        /// <param name="tableName">Table name from TableNames.</param>
        /// <param name="personRowKeys">Person RowKeys/PartitionKeys to count events for.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by PartitionKey with total event count per person.</returns>
        public async Task<Dictionary<string, int>> BatchCountEventsByPartitionKeyAsync(
            string tableName,
            IEnumerable<string> personRowKeys,
            CancellationToken ct = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var keys = personRowKeys
                .Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (keys.Count == 0)
            {
                _logger.LogDebug("BatchCountEventsByPartitionKeyAsync: empty keys for table {TableName}", tableName);
                return result;
            }

            var client = _tableFactory.GetClient(tableName);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                for (int i = 0; i < keys.Count; i += _batchSize)
                {
                    ct.ThrowIfCancellationRequested();

                    var batch = keys.Skip(i).Take(_batchSize).ToList();
                    var orClauses = batch.Select(k => ODataFilter.PartitionKeyEq(k)).ToArray();
                    var filter = ODataFilter.Or(orClauses);

                    await foreach (var entity in client.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
                    {
                        var pk = entity.PartitionKey;
                        if (!string.IsNullOrEmpty(pk))
                        {
                            if (result.ContainsKey(pk))
                                result[pk]++;
                            else
                                result[pk] = 1;
                        }
                        entityCount++;
                    }
                    queryCount++;
                }

                _logger.LogInformation(
                    "BatchCountEventsByPartitionKeyAsync: table={TableName} requested={Requested} partitions={PartitionCount} entities={Entities} queries={Queries} ms={Ms}",
                    tableName, keys.Count, result.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchCountEventsByPartitionKeyAsync failed: table={TableName} keys={KeyCount}", tableName, keys.Count);
                throw;
            }
        }

        /// <summary>
        /// Batch fetches car VRM by RowKey.
        /// Used by PersonProfileController for entries without VRM.
        /// </summary>
        /// <param name="carRowKeys">Car RowKeys to fetch.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>Dictionary keyed by carRowKey with VRM.</returns>
        public async Task<Dictionary<string, string>> BatchFetchCarVrmsAsync(IEnumerable<string> carRowKeys, CancellationToken ct = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keys = carRowKeys
                .Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (keys.Count == 0)
            {
                _logger.LogDebug("BatchFetchCarVrmsAsync: empty keys");
                return result;
            }

            var client = _tableFactory.GetClient(TableNames.tblCars);
            int queryCount = 0;
            int entityCount = 0;

            try
            {
                for (int i = 0; i < keys.Count; i += _batchSize)
                {
                    ct.ThrowIfCancellationRequested();

                    var batch = keys.Skip(i).Take(_batchSize).ToList();
                    var rowKeyFilters = batch.Select(k => ODataFilter.RowKeyEq(k));
                    var filter = ODataFilter.Or(rowKeyFilters.ToArray());

                    await foreach (var entity in client.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct))
                    {
                        var vrm = entity.GetString("VRM") ?? string.Empty;
                        result[entity.RowKey] = vrm;
                        entityCount++;
                    }
                    queryCount++;
                }

                _logger.LogInformation(
                    "BatchFetchCarVrmsAsync: requested={Requested} returned={Returned} queries={Queries} ms={Ms}",
                    keys.Count, entityCount, queryCount, stopwatch.ElapsedMilliseconds);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BatchFetchCarVrmsAsync failed: keys={KeyCount}", keys.Count);
                throw;
            }
        }
    }
}
