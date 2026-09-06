using SkyWebFramework.Middleware.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System;
using System.Text.Json;
using System.Threading.Tasks;

namespace SkyWebFramework.Middleware.PreBuilt
{
    // ========== READY-TO-USE MIDDLEWARES ==========

    // 1. API KEY AUTHENTICATION MIDDLEWARE
    public record ApiKeyAuthOptions : EasyMiddlewareOptions
    {
        public string HeaderName { get; set; } = "X-API-Key";
        public string[] ValidApiKeys { get; set; } = Array.Empty<string>();
        public bool AllowQueryString { get; set; } = false;
        public string QueryStringName { get; set; } = "api_key";
    }

    public class ApiKeyAuthMiddleware : EasyMiddleware<ApiKeyAuthOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            string? apiKey = null;

            // Check header
            if (context.Request.Headers.TryGetValue(Config.HeaderName, out var headerValues))
            {
                apiKey = headerValues.FirstOrDefault();
            }

            // Check query string
            if (string.IsNullOrEmpty(apiKey) && Config.AllowQueryString)
            {
                apiKey = context.Request.Query[Config.QueryStringName].FirstOrDefault();
            }

            if (string.IsNullOrEmpty(apiKey) || !Config.ValidApiKeys.Contains(apiKey))
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "Invalid API Key" });
                return;
            }

            // Add user identity for downstream use
            context.Items["ApiKey"] = apiKey;
            await next(context);
        }
    }

    // 2. RATE LIMITING MIDDLEWARE
    public record RateLimitingOptions : EasyMiddlewareOptions
    {
        public int RequestsPerMinute { get; set; } = 100;
        public string ClientIdentifierHeader { get; set; } = "X-Client-ID";
        public Dictionary<string, int> CustomLimits { get; set; } = new();
    }

    public class RateLimitingMiddleware : EasyMiddleware<RateLimitingOptions>
    {
        private readonly Dictionary<string, Queue<DateTime>> _requestLogs = new();
        private readonly object _lock = new();

        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var clientId = GetClientIdentifier(context);
            var limit = GetRateLimit(clientId);

            if (!IsAllowed(clientId, limit))
            {
                context.Response.StatusCode = 429;
                context.Response.Headers["Retry-After"] = "60";
                await context.Response.WriteAsJsonAsync(new { error = "Rate limit exceeded" });
                return;
            }

            await next(context);
        }

        private string GetClientIdentifier(HttpContext context)
        {
            if (context.Request.Headers.TryGetValue(Config.ClientIdentifierHeader, out var clientId))
            {
                return clientId!;
            }
            return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        }

        private int GetRateLimit(string clientId)
        {
            return Config.CustomLimits.GetValueOrDefault(clientId, Config.RequestsPerMinute);
        }

        private bool IsAllowed(string clientId, int limit)
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                var windowStart = now.AddMinutes(-1);

                if (!_requestLogs.ContainsKey(clientId))
                {
                    _requestLogs[clientId] = new Queue<DateTime>();
                }

                var requests = _requestLogs[clientId];

                // Remove old requests outside the window
                while (requests.Count > 0 && requests.Peek() < windowStart)
                {
                    requests.Dequeue();
                }

                // Check if under limit
                if (requests.Count >= limit)
                {
                    return false;
                }

                requests.Enqueue(now);
                return true;
            }
        }
    }

    // 3. REQUEST LOGGING MIDDLEWARE
    public record RequestLoggingOptions : EasyMiddlewareOptions
    {
        public bool LogHeaders { get; set; } = false;
        public bool LogRequestBody { get; set; } = false;
        public bool LogResponseBody { get; set; } = false;
        public string[] SensitiveHeaders { get; set; } = new[] { "authorization", "cookie" };
        public int MaxBodyLogLength { get; set; } = 1000;
    }

    public class RequestLoggingMiddleware : EasyMiddleware<RequestLoggingOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var logger = context.RequestServices.GetService<ILogger<RequestLoggingMiddleware>>();

            // Log request
            LogRequest(context, logger);

            // Capture response
            var originalBodyStream = context.Response.Body;
            using var responseBody = new MemoryStream();
            context.Response.Body = responseBody;

            await next(context);

            // Log response
            await LogResponse(context, responseBody, originalBodyStream, logger);
        }

        private void LogRequest(HttpContext context, ILogger? logger)
        {
            var logData = new
            {
                Method = context.Request.Method,
                Path = context.Request.Path,
                QueryString = context.Request.QueryString.Value,
                Headers = Config.LogHeaders ? GetSafeHeaders(context.Request.Headers) : null,
                Body = Config.LogRequestBody ? GetRequestBody(context) : null
            };

            logger?.LogInformation("Request: {RequestData}", logData);
        }

        private async Task LogResponse(HttpContext context, MemoryStream responseBody, Stream originalBody, ILogger? logger)
        {
            responseBody.Seek(0, SeekOrigin.Begin);
            var responseText = await new StreamReader(responseBody).ReadToEndAsync();
            responseBody.Seek(0, SeekOrigin.Begin);

            var logData = new
            {
                StatusCode = context.Response.StatusCode,
                Headers = Config.LogHeaders ? GetSafeHeaders(context.Response.Headers) : null,
                Body = Config.LogResponseBody ? Truncate(responseText, Config.MaxBodyLogLength) : null
            };

            logger?.LogInformation("Response: {ResponseData}", logData);

            await responseBody.CopyToAsync(originalBody);
            context.Response.Body = originalBody;
        }

        private Dictionary<string, string> GetSafeHeaders(IHeaderDictionary headers)
        {
            return headers.ToDictionary(
                h => h.Key,
                h => Config.SensitiveHeaders.Contains(h.Key.ToLower()) ? "***" : h.Value.ToString()
            );
        }

        private string? GetRequestBody(HttpContext context)
        {
            if (!context.Request.Body.CanSeek) return null;

            context.Request.Body.Seek(0, SeekOrigin.Begin);
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            var body = reader.ReadToEndAsync().GetAwaiter().GetResult();
            context.Request.Body.Seek(0, SeekOrigin.Begin);

            return Truncate(body, Config.MaxBodyLogLength);
        }

        private string? Truncate(string? text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length <= maxLength ? text : text.Substring(0, maxLength) + "...";
        }
    }

    // 4. CORS MIDDLEWARE (Simplified)
    public record CorsOptions : EasyMiddlewareOptions
    {
        public string[] AllowedOrigins { get; set; } = new[] { "*" };
        public string[] AllowedMethods { get; set; } = new[] { "GET", "POST", "PUT", "DELETE" };
        public string[] AllowedHeaders { get; set; } = new[] { "Content-Type", "Authorization" };
        public bool AllowCredentials { get; set; } = false;
    }

    public class CorsMiddleware : EasyMiddleware<CorsOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var origin = context.Request.Headers["Origin"].ToString();

            if (IsOriginAllowed(origin))
            {
                context.Response.Headers["Access-Control-Allow-Origin"] = origin;
                context.Response.Headers["Access-Control-Allow-Methods"] = string.Join(", ", Config.AllowedMethods);
                context.Response.Headers["Access-Control-Allow-Headers"] = string.Join(", ", Config.AllowedHeaders);

                if (Config.AllowCredentials)
                {
                    context.Response.Headers["Access-Control-Allow-Credentials"] = "true";
                }
            }

            if (context.Request.Method == "OPTIONS")
            {
                context.Response.StatusCode = 200;
                return;
            }

            await next(context);
        }

        private bool IsOriginAllowed(string origin)
        {
            return Config.AllowedOrigins.Contains("*") ||
                   Config.AllowedOrigins.Contains(origin);
        }
    }

    // 5. REQUEST TIMING MIDDLEWARE
    public record RequestTimingOptions : EasyMiddlewareOptions
    {
        public bool AddServerTimingHeader { get; set; } = true;
        public long SlowRequestThresholdMs { get; set; } = 500;
    }

    public class RequestTimingMiddleware : EasyMiddleware<RequestTimingOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                await next(context);
            }
            finally
            {
                stopwatch.Stop();
                var elapsedMs = stopwatch.ElapsedMilliseconds;

                // Add Server-Timing header
                if (Config.AddServerTimingHeader)
                {
                    context.Response.Headers["Server-Timing"] = $"total;dur={elapsedMs}";
                }

                // Log slow requests
                if (elapsedMs > Config.SlowRequestThresholdMs)
                {
                    var logger = context.RequestServices.GetService<ILogger<RequestTimingMiddleware>>();
                    logger?.LogWarning("Slow request: {Method} {Path} took {ElapsedMs}ms",
                        context.Request.Method, context.Request.Path, elapsedMs);
                }
            }
        }
    }

    // 6. COMPRESSION MIDDLEWARE
    public record CompressionOptions : EasyMiddlewareOptions
    {
        public long MinimumSize { get; set; } = 1024; // 1KB
        public string[] CompressibleContentTypes { get; set; } = new[]
        {
            "text/plain", "text/html", "text/css", "application/javascript",
            "application/json", "application/xml"
        };
    }

    public class CompressionMiddleware : EasyMiddleware<CompressionOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var originalBody = context.Response.Body;
            using var compressedStream = new System.IO.MemoryStream();

            context.Response.Body = compressedStream;

            await next(context);

            // Check if we should compress
            if (ShouldCompressResponse(context))
            {
                compressedStream.Seek(0, SeekOrigin.Begin);
                var compressedData = CompressData(await ReadStream(compressedStream));

                context.Response.Headers["Content-Encoding"] = "gzip";
                context.Response.Body = originalBody;
                await context.Response.Body.WriteAsync(compressedData);
            }
            else
            {
                compressedStream.Seek(0, SeekOrigin.Begin);
                context.Response.Body = originalBody;
                await compressedStream.CopyToAsync(context.Response.Body);
            }
        }

        private bool ShouldCompressResponse(HttpContext context)
        {
            var contentType = context.Response.ContentType ?? "";
            var contentLength = context.Response.ContentLength ?? 0;

            return contentLength >= Config.MinimumSize &&
                   Config.CompressibleContentTypes.Any(ct => contentType.StartsWith(ct)) &&
                   !context.Response.Headers.ContainsKey("Content-Encoding");
        }

        private async Task<byte[]> ReadStream(Stream stream)
        {
            using var memoryStream = new System.IO.MemoryStream();
            await stream.CopyToAsync(memoryStream);
            return memoryStream.ToArray();
        }

        private byte[] CompressData(byte[] data)
        {
            using var output = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }
    }

    // 7. REQUEST VALIDATION MIDDLEWARE
    public record RequestValidationOptions : EasyMiddlewareOptions
    {
        public long MaxBodySize { get; set; } = 10 * 1024 * 1024; // 10MB
        public string[] BlockedFileExtensions { get; set; } = new[] { ".exe", ".bat", ".cmd" };
        public bool ValidateContentType { get; set; } = true;
        public string[] AllowedContentTypes { get; set; } = new[]
        {
            "application/json", "application/xml", "text/plain",
            "multipart/form-data", "application/x-www-form-urlencoded"
        };
    }

    public class RequestValidationMiddleware : EasyMiddleware<RequestValidationOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            // Validate content length
            if (context.Request.ContentLength > Config.MaxBodySize)
            {
                context.Response.StatusCode = 413;
                await context.Response.WriteAsJsonAsync(new { error = "Request too large" });
                return;
            }

            // Validate content type
            if (Config.ValidateContentType && !IsContentTypeAllowed(context))
            {
                context.Response.StatusCode = 415;
                await context.Response.WriteAsJsonAsync(new { error = "Unsupported media type" });
                return;
            }

            // Validate file uploads
            if (context.Request.HasFormContentType && !AreFilesAllowed(context))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = "File type not allowed" });
                return;
            }

            await next(context);
        }

        private bool IsContentTypeAllowed(HttpContext context)
        {
            var contentType = context.Request.ContentType ?? "";
            return Config.AllowedContentTypes.Any(allowed => contentType.StartsWith(allowed));
        }

        private bool AreFilesAllowed(HttpContext context)
        {
            if (!context.Request.HasFormContentType) return true;

            var form = context.Request.Form;
            foreach (var file in form.Files)
            {
                var extension = System.IO.Path.GetExtension(file.FileName).ToLower();
                if (Config.BlockedFileExtensions.Contains(extension))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
