using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;

namespace App_API.Controllers
{
    /// <summary>
    /// Base controller with HTTP caching support (ETag, If-None-Match, Cache-Control).
    /// Provides standardized caching behavior for public GET endpoints.
    /// </summary>
    public abstract class CachedControllerBase : ControllerBase
    {
        /// <summary>
        /// Generates a strong ETag from a single Table Storage entity.
        /// </summary>
        protected static string GenerateEntityTag(ITableEntity entity)
        {
            // Table Storage ETags are already in the format "W/"datetime'...'""
            // We use them as-is for strong ETags (remove the W/ prefix for strong)
            var etag = entity.ETag.ToString();
            if (etag.StartsWith("W/", StringComparison.Ordinal))
            {
                etag = etag.Substring(2); // Remove weak prefix for strong ETag
            }
            return $"\"{etag}\"";
        }

        /// <summary>
        /// Generates a strong ETag from a collection of entities.
        /// Combines individual ETags into a deterministic hash.
        /// </summary>
        protected static string GenerateCollectionTag(IEnumerable<ITableEntity> entities)
        {
            var etags = entities
                .Where(e => e.ETag != null)
                .Select(e => e.ETag.ToString())
                .OrderBy(e => e)
                .ToArray();

            if (etags.Length == 0)
                return $"\"{Guid.NewGuid():N}\"";

            // Create deterministic hash of all ETags
            var combined = string.Join("|", etags);
            using var sha256 = SHA256.Create();
            var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(combined));
            var hashString = Convert.ToHexString(hash)[..16]; // 16 chars = 64 bits
            return $"\"{hashString}\"";
        }

        /// <summary>
        /// Generates a weak ETag from a last-modified timestamp.
        /// </summary>
        protected static string GenerateWeakTag(DateTimeOffset lastModified)
        {
            var timestamp = lastModified.ToUnixTimeSeconds();
            return $"W/\"{timestamp}\"";
        }

        /// <summary>
        /// Gets the most recent timestamp from a collection of entities.
        /// </summary>
        protected static DateTimeOffset? GetLatestTimestamp(IEnumerable<ITableEntity> entities)
        {
            var timestamps = entities
                .Where(e => e.Timestamp.HasValue)
                .Select(e => e.Timestamp!.Value)
                .ToArray();

            return timestamps.Length > 0 ? timestamps.Max() : null;
        }

        /// <summary>
        /// Determines if the data is "live" (currently being updated) vs "completed" (immutable).
        /// Override in derived controllers for rally-specific logic.
        /// </summary>
        protected virtual bool IsLiveData(object responseData)
        {
            return true; // Default: treat as live data
        }

        /// <summary>
        /// Applies cache headers and handles conditional requests.
        /// Returns true if the request was satisfied (304 Not Modified), false if the response should be sent.
        /// </summary>
        /// <param name="entityTag">Strong ETag for the response</param>
        /// <param name="lastModified">Optional last-modified timestamp</param>
        /// <param name="isLiveData">Whether this is live data (short cache) vs completed (long cache)</param>
        /// <returns>True if 304 was sent, false if caller should return the response</returns>
        protected bool TryHandleConditionalRequest(string entityTag, DateTimeOffset? lastModified = null, bool isLiveData = true)
        {
            // Check If-None-Match (ETag)
            if (Request.Headers.IfNoneMatch.Count > 0)
            {
                var clientETag = Request.Headers.IfNoneMatch.ToString();
                if (string.Equals(clientETag, entityTag, StringComparison.OrdinalIgnoreCase))
                {
                    // ETag matches - return 304
                    Response.StatusCode = 304;
                    SetCacheHeaders(entityTag, lastModified, isLiveData);
                    return true;
                }
            }

            // Check If-Modified-Since
            if (lastModified.HasValue && Request.Headers.IfModifiedSince.Count > 0)
            {
                if (DateTimeOffset.TryParse(Request.Headers.IfModifiedSince, out var clientDate))
                {
                    if (clientDate >= lastModified.Value)
                    {
                        Response.StatusCode = 304;
                        SetCacheHeaders(entityTag, lastModified, isLiveData);
                        return true;
                    }
                }
            }

            // Not a conditional match - caller should send the response
            SetCacheHeaders(entityTag, lastModified, isLiveData);
            return false;
        }

        /// <summary>
        /// Sets standard cache headers on the response.
        /// </summary>
        protected void SetCacheHeaders(string entityTag, DateTimeOffset? lastModified, bool isLiveData)
        {
            Response.Headers.ETag = entityTag;

            if (lastModified.HasValue)
            {
                Response.Headers.LastModified = lastModified.Value.ToString("R");
            }

            if (isLiveData)
            {
                // Live data: must revalidate every request, but can use ETag for 304
                Response.Headers.CacheControl = "public, max-age=0, must-revalidate";
            }
            else
            {
                // Completed/immutable data: long cache with stale-while-revalidate
                Response.Headers.CacheControl = "public, max-age=3600, stale-while-revalidate=86400";
            }
        }

        /// <summary>
        /// Convenience method for single-entity responses.
        /// </summary>
        protected IActionResult CachedResult<T>(T data, ITableEntity entity, bool isLiveData = true)
        {
            var entityTag = GenerateEntityTag(entity);
            var lastModified = entity.Timestamp;

            if (TryHandleConditionalRequest(entityTag, lastModified, isLiveData))
                return StatusCode(304);

            return Ok(data);
        }

        /// <summary>
        /// Convenience method for collection responses using entities for ETag generation.
        /// </summary>
        protected IActionResult CachedResult<T>(T data, IEnumerable<ITableEntity> entities, bool isLiveData = true)
        {
            var entityTag = GenerateCollectionTag(entities);
            var lastModified = GetLatestTimestamp(entities);

            if (TryHandleConditionalRequest(entityTag, lastModified, isLiveData))
                return StatusCode(304);

            return Ok(data);
        }

        /// <summary>
        /// Convenience method for collection responses using a custom ETag string.
        /// </summary>
        protected IActionResult CachedResult<T>(T data, string entityTag, DateTimeOffset? lastModified, bool isLiveData = true)
        {
            if (TryHandleConditionalRequest(entityTag, lastModified, isLiveData))
                return StatusCode(304);

            return Ok(data);
        }

        /// <summary>
        /// Convenience method for collection responses where entities are not available.
        /// Generates ETag from the data itself.
        /// </summary>
        protected IActionResult CachedResult<T>(T data, bool isLiveData = true)
        {
            // Generate ETag from serialized data
            var json = System.Text.Json.JsonSerializer.Serialize(data);
            using var sha256 = SHA256.Create();
            var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(json));
            var hashString = Convert.ToHexString(hash)[..16];
            var entityTag = $"\"{hashString}\"";

            if (TryHandleConditionalRequest(entityTag, null, isLiveData))
                return StatusCode(304);

            return Ok(data);
        }
    }
}
