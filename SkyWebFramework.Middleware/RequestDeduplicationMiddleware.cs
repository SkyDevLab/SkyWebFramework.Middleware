using SkyWebFramework.Middleware.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SkyWebFramework.Middleware.PreBuilt
{
    /// <summary>
    /// Configuration options for <see cref="RequestDeduplicationMiddleware"/>.
    /// </summary>
    public record RequestDeduplicationOptions : EasyMiddlewareOptions
    {
        /// <summary>
        /// Name of the HTTP request header used to uniquely identify requests. Default is "X-Request-ID".
        /// </summary>
        public string HeaderName { get; set; } = "X-Request-ID";

        /// <summary>
        /// Name of the HTTP response header added when a response is replayed. Default is "X-Request-Deduplicated".
        /// </summary>
        public string DeduplicatedHeaderName { get; set; } = "X-Request-Deduplicated";

        /// <summary>
        /// HTTP methods subject to request deduplication. Defaults to POST, PUT, PATCH.
        /// </summary>
        public HashSet<string> AllowedHttpMethods { get; set; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "POST", "PUT", "PATCH"
        };

        /// <summary>
        /// Time window during which duplicate requests with the same Request ID will be deduplicated. Default is 10 seconds.
        /// </summary>
        public TimeSpan DeduplicationWindow { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Maximum number of deduplication entries stored in memory to prevent unbounded memory growth. Default is 1000.
        /// </summary>
        public int MaxStoredEntries { get; set; } = 1000;

        /// <summary>
        /// Maximum response body size (in bytes) eligible for caching and replaying. Default is 1MB (1,048,576 bytes).
        /// Responses exceeding this threshold will complete normally without being cached or replayed.
        /// </summary>
        public long MaxResponseBodySizeBytes { get; set; } = 1024 * 1024; // 1 MB

        /// <summary>
        /// Controls whether failed responses (HTTP status codes >= 400) are cached and replayed for duplicate requests. Default is false.
        /// </summary>
        public bool CacheFailedResponses { get; set; } = false;
    }

    internal class CachedResponse
    {
        public int StatusCode { get; }
        public Dictionary<string, string[]> Headers { get; }
        public byte[] Body { get; }

        public CachedResponse(int statusCode, Dictionary<string, string[]> headers, byte[] body)
        {
            StatusCode = statusCode;
            Headers = headers;
            Body = body;
        }
    }

    internal class DeduplicationEntry
    {
        public string RequestId { get; }
        public DateTime CreatedAt { get; }
        public TaskCompletionSource<CachedResponse?> TaskCompletionSource { get; }

        public DeduplicationEntry(string requestId)
        {
            RequestId = requestId;
            CreatedAt = DateTime.UtcNow;
            TaskCompletionSource = new TaskCompletionSource<CachedResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Middleware that prevents duplicate execution of HTTP write requests with identical Request IDs within a configurable window.
    /// Uses lightweight in-memory async coordination for concurrent duplicate requests.
    /// </summary>
    public class RequestDeduplicationMiddleware : EasyMiddleware<RequestDeduplicationOptions>
    {
        private readonly ConcurrentDictionary<string, DeduplicationEntry> _cache = new();
        private readonly object _cleanupLock = new();

        private static readonly HashSet<string> UnsafeReplayHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Transfer-Encoding",
            "Connection",
            "Keep-Alive",
            "Set-Cookie",
            "Date",
            "Content-Length"
        };

        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            if (string.IsNullOrWhiteSpace(Config.HeaderName) ||
                Config.AllowedHttpMethods == null ||
                Config.DeduplicationWindow <= TimeSpan.Zero)
            {
                await next(context);
                return;
            }

            if (!Config.AllowedHttpMethods.Any(m => string.Equals(m, context.Request.Method, StringComparison.OrdinalIgnoreCase)))
            {
                await next(context);
                return;
            }

            if (!context.Request.Headers.TryGetValue(Config.HeaderName, out var headerValues))
            {
                await next(context);
                return;
            }

            string? requestId = headerValues.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 512)
            {
                await next(context);
                return;
            }

            DeduplicationEntry entry;
            bool isOwner;

            lock (_cleanupLock)
            {
                if (_cache.TryGetValue(requestId, out var existing))
                {
                    if (DateTime.UtcNow - existing.CreatedAt > Config.DeduplicationWindow)
                    {
                        _cache.TryRemove(requestId, out _);
                        entry = new DeduplicationEntry(requestId);
                        _cache[requestId] = entry;
                        isOwner = true;
                    }
                    else
                    {
                        entry = existing;
                        isOwner = false;
                    }
                }
                else
                {
                    EnsureCacheCapacity();
                    entry = new DeduplicationEntry(requestId);
                    _cache[requestId] = entry;
                    isOwner = true;
                }
            }

            if (isOwner)
            {
                await ExecuteAsOwnerAsync(context, next, requestId, entry);
            }
            else
            {
                await AwaitAndReplayAsync(context, next, entry);
            }
        }

        private async Task ExecuteAsOwnerAsync(HttpContext context, RequestDelegate next, string requestId, DeduplicationEntry entry)
        {
            var originalBody = context.Response.Body;
            using var capturedStream = new MemoryStream();
            context.Response.Body = capturedStream;

            try
            {
                await next(context);

                capturedStream.Seek(0, SeekOrigin.Begin);
                var bodyBytes = capturedStream.ToArray();
                var statusCode = context.Response.StatusCode;

                bool isSuccess = statusCode >= 200 && statusCode < 400;

                if (bodyBytes.Length <= Config.MaxResponseBodySizeBytes)
                {
                    var headers = CaptureSafeHeaders(context.Response.Headers);
                    var cachedResponse = new CachedResponse(statusCode, headers, bodyBytes);

                    entry.TaskCompletionSource.TrySetResult(cachedResponse);

                    if (!isSuccess && !Config.CacheFailedResponses)
                    {
                        // Failed response: completed for waiting concurrent requests,
                        // but removed from cache so future requests execute fresh.
                        _cache.TryRemove(requestId, out _);
                    }
                }
                else
                {
                    // Oversized response body: cannot cache in memory
                    entry.TaskCompletionSource.TrySetResult(null);
                    _cache.TryRemove(requestId, out _);
                }

                capturedStream.Seek(0, SeekOrigin.Begin);
                context.Response.Body = originalBody;
                await capturedStream.CopyToAsync(originalBody);
            }
            catch (Exception ex)
            {
                entry.TaskCompletionSource.TrySetException(ex);
                _cache.TryRemove(requestId, out _);
                context.Response.Body = originalBody;
                throw;
            }
        }

        private async Task AwaitAndReplayAsync(HttpContext context, RequestDelegate next, DeduplicationEntry entry)
        {
            CachedResponse? responseToReplay;

            try
            {
                responseToReplay = await entry.TaskCompletionSource.Task.WaitAsync(context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Waiting duplicate request canceled its own wait.
                throw;
            }

            if (responseToReplay == null)
            {
                // Original response was oversized and not cached.
                // Execute downstream fresh for this duplicate request.
                await next(context);
                return;
            }

            // Replay cached response
            context.Response.StatusCode = responseToReplay.StatusCode;
            context.Response.Headers[Config.DeduplicatedHeaderName] = "true";

            foreach (var kvp in responseToReplay.Headers)
            {
                context.Response.Headers[kvp.Key] = new StringValues(kvp.Value);
            }

            if (responseToReplay.StatusCode != StatusCodes.Status204NoContent &&
                responseToReplay.StatusCode != StatusCodes.Status304NotModified)
            {
                context.Response.ContentLength = responseToReplay.Body.Length;
            }

            await context.Response.Body.WriteAsync(responseToReplay.Body, 0, responseToReplay.Body.Length, context.RequestAborted);
        }

        private Dictionary<string, string[]> CaptureSafeHeaders(IHeaderDictionary headers)
        {
            var dictionary = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            foreach (var header in headers)
            {
                if (!UnsafeReplayHeaders.Contains(header.Key))
                {
                    dictionary[header.Key] = header.Value.ToArray()!;
                }
            }

            return dictionary;
        }

        private void PruneExpiredEntries()
        {
            var now = DateTime.UtcNow;
            foreach (var kvp in _cache)
            {
                if (now - kvp.Value.CreatedAt > Config.DeduplicationWindow)
                {
                    _cache.TryRemove(kvp.Key, out _);
                }
            }
        }

        private void EnsureCacheCapacity()
        {
            if (_cache.Count >= Config.MaxStoredEntries)
            {
                PruneExpiredEntries();

                if (_cache.Count >= Config.MaxStoredEntries)
                {
                    var oldestKeys = _cache.OrderBy(x => x.Value.CreatedAt)
                                           .Take(_cache.Count - Config.MaxStoredEntries + 1)
                                           .Select(x => x.Key)
                                           .ToList();

                    foreach (var key in oldestKeys)
                    {
                        _cache.TryRemove(key, out _);
                    }
                }
            }
        }
    }
}
