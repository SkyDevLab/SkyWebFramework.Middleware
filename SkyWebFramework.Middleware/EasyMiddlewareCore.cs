using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using SkyWebFramework.Middleware.PreBuilt;

namespace SkyWebFramework.Middleware.Core
{
    // ========== CORE MIDDLEWARE CONTRACTS ==========

    public interface IEasyMiddleware
    {
        Task InvokeAsync(HttpContext context, RequestDelegate next);
    }

    public interface IEasyMiddlewareWithConfig<TConfig> : IEasyMiddleware
    {
        TConfig Config { get; set; }
    }

    // ========== MIDDLEWARE CONFIGURATIONS ==========

    public record EasyMiddlewareOptions
    {
        public bool Enabled { get; set; } = true;
        public string[]? ExcludePaths { get; set; }
        public string[]? IncludePaths { get; set; }
    }

    public record ErrorHandlingOptions : EasyMiddlewareOptions
    {
        public bool ShowExceptionDetails { get; set; } = false;
        public Dictionary<Type, int> ExceptionStatusCodes { get; set; } = new()
        {
            [typeof(ValidationException)] = 400,
            [typeof(UnauthorizedAccessException)] = 401,
            [typeof(ArgumentException)] = 400
        };
    }

    public record SecurityHeadersOptions : EasyMiddlewareOptions
    {
        public Dictionary<string, string> Headers { get; set; } = new()
        {
            ["X-Content-Type-Options"] = "nosniff",
            ["X-Frame-Options"] = "DENY",
            ["X-XSS-Protection"] = "1; mode=block"
        };
    }

    public record PerformanceOptions : EasyMiddlewareOptions
    {
        public long SlowRequestThresholdMs { get; set; } = 1000;
        public bool LogSlowRequests { get; set; } = true;
    }

    // ========== EXCEPTIONS ==========

    public class ValidationException : Exception
    {
        public ValidationException(string message) : base(message) { }
    }

    // ========== BASE MIDDLEWARE CLASSES ==========

    public abstract class EasyMiddleware<TConfig> : IEasyMiddlewareWithConfig<TConfig>
        where TConfig : EasyMiddlewareOptions
    {
        public TConfig Config { get; set; } = default!;

        protected virtual bool ShouldExecute(HttpContext context)
        {
            if (!Config.Enabled) return false;

            var path = context.Request.Path.Value ?? "";

            if (Config.ExcludePaths?.Any(p => path.StartsWith(p)) == true)
                return false;

            if (Config.IncludePaths?.Any() == true &&
                !Config.IncludePaths.Any(p => path.StartsWith(p)))
                return false;

            return true;
        }

        public abstract Task InvokeAsync(HttpContext context, RequestDelegate next);
    }

    // ========== CONCRETE MIDDLEWARE IMPLEMENTATIONS ==========

    public class ErrorHandlingMiddleware : EasyMiddleware<ErrorHandlingOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            try
            {
                await next(context);
            }
            catch (Exception ex)
            {
                await HandleExceptionAsync(context, ex);
            }
        }

        private async Task HandleExceptionAsync(HttpContext context, Exception exception)
        {
            var statusCode = GetStatusCode(exception);
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json";

            var errorResponse = new
            {
                error = exception.Message,
                type = exception.GetType().Name,
                details = Config.ShowExceptionDetails ? exception.StackTrace : null
            };

            await context.Response.WriteAsJsonAsync(errorResponse);
        }

        private int GetStatusCode(Exception exception)
        {
            var exceptionType = exception.GetType();
            return Config.ExceptionStatusCodes.GetValueOrDefault(exceptionType, 500);
        }
    }

    public class SecurityHeadersMiddleware : EasyMiddleware<SecurityHeadersOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            foreach (var header in Config.Headers)
            {
                context.Response.Headers[header.Key] = header.Value;
            }

            await next(context);
        }
    }

    public class PerformanceMiddleware : EasyMiddleware<PerformanceOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            var stopwatch = Stopwatch.StartNew();

            try
            {
                await next(context);
            }
            finally
            {
                stopwatch.Stop();

                if (Config.LogSlowRequests && stopwatch.ElapsedMilliseconds > Config.SlowRequestThresholdMs)
                {
                    var logger = context.RequestServices.GetService<ILogger<PerformanceMiddleware>>();
                    logger?.LogWarning(
                        "Slow request: {Method} {Path} took {ElapsedMs}ms",
                        context.Request.Method, context.Request.Path, stopwatch.ElapsedMilliseconds);
                }
            }
        }
    }

    public class CorrelationIdMiddleware : EasyMiddleware<EasyMiddlewareOptions>
    {
        public override async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (!ShouldExecute(context))
            {
                await next(context);
                return;
            }

            const string headerName = "X-Correlation-ID";

            // Get or create correlation ID
            if (!context.Request.Headers.TryGetValue(headerName, out var correlationId))
            {
                correlationId = Guid.NewGuid().ToString();
            }

            context.Response.Headers[headerName] = correlationId;
            context.Items["CorrelationId"] = correlationId;

            await next(context);
        }
    }

    // ========== SIMPLIFIED EXTENSIONS ==========

    public static class EasyMiddlewareExtensions
    {
        // ========== REGISTRATION METHODS ==========

        public static IApplicationBuilder UseEasyMiddleware<TMiddleware, TConfig>(
            this IApplicationBuilder app,
            Action<TConfig>? configure = null)
            where TMiddleware : EasyMiddleware<TConfig>, new()
            where TConfig : EasyMiddlewareOptions, new()
        {
            var config = new TConfig();
            configure?.Invoke(config);

            var middleware = new TMiddleware { Config = config };

            return app.Use(next =>
            {
                return context => middleware.InvokeAsync(context, next);
            });
        }

        // ========== SPECIFIC MIDDLEWARE SHORTCUTS ==========

        public static IApplicationBuilder UseEasyErrorHandling(
            this IApplicationBuilder app,
            Action<ErrorHandlingOptions>? configure = null)
        {
            return app.UseEasyMiddleware<ErrorHandlingMiddleware, ErrorHandlingOptions>(configure);
        }

        public static IApplicationBuilder UseEasySecurityHeaders(
            this IApplicationBuilder app,
            Action<SecurityHeadersOptions>? configure = null)
        {
            return app.UseEasyMiddleware<SecurityHeadersMiddleware, SecurityHeadersOptions>(configure);
        }

        public static IApplicationBuilder UseEasyPerformance(
            this IApplicationBuilder app,
            Action<PerformanceOptions>? configure = null)
        {
            return app.UseEasyMiddleware<PerformanceMiddleware, PerformanceOptions>(configure);
        }

        public static IApplicationBuilder UseEasyCorrelationId(
            this IApplicationBuilder app,
            Action<EasyMiddlewareOptions>? configure = null)
        {
            return app.UseEasyMiddleware<CorrelationIdMiddleware, EasyMiddlewareOptions>(configure);
        }

        public static IApplicationBuilder UseEasyRequestDeduplication(
            this IApplicationBuilder app,
            Action<RequestDeduplicationOptions>? configure = null)
        {
            return app.UseEasyMiddleware<RequestDeduplicationMiddleware, RequestDeduplicationOptions>(configure);
        }

        // ========== CONDITIONAL MIDDLEWARE ==========

        public static IApplicationBuilder UseWhen(
            this IApplicationBuilder app,
            Func<HttpContext, bool> predicate,
            Action<IApplicationBuilder> configuration)
        {
            return app.UseWhen(predicate, configuration);
        }

        public static IApplicationBuilder MapWhen(
            this IApplicationBuilder app,
            Func<HttpContext, bool> predicate,
            Action<IApplicationBuilder> configuration)
        {
            return app.MapWhen(predicate, configuration);
        }
    }

    // ========== MIDDLEWARE PIPELINE BUILDER ==========

    public class EasyMiddlewarePipeline
    {
        private readonly IApplicationBuilder _app;
        private readonly List<Action<IApplicationBuilder>> _middlewares = new();

        public EasyMiddlewarePipeline(IApplicationBuilder app)
        {
            _app = app;
        }

        public EasyMiddlewarePipeline AddErrorHandling(Action<ErrorHandlingOptions>? configure = null)
        {
            _middlewares.Add(app => app.UseEasyErrorHandling(configure));
            return this;
        }

        public EasyMiddlewarePipeline AddSecurityHeaders(Action<SecurityHeadersOptions>? configure = null)
        {
            _middlewares.Add(app => app.UseEasySecurityHeaders(configure));
            return this;
        }

        public EasyMiddlewarePipeline AddPerformance(Action<PerformanceOptions>? configure = null)
        {
            _middlewares.Add(app => app.UseEasyPerformance(configure));
            return this;
        }

        public EasyMiddlewarePipeline AddCorrelationId(Action<EasyMiddlewareOptions>? configure = null)
        {
            _middlewares.Add(app => app.UseEasyCorrelationId(configure));
            return this;
        }

        public EasyMiddlewarePipeline AddRequestDeduplication(Action<RequestDeduplicationOptions>? configure = null)
        {
            _middlewares.Add(app => app.UseEasyRequestDeduplication(configure));
            return this;
        }

        public void Build()
        {
            foreach (var middleware in _middlewares)
            {
                middleware(_app);
            }
        }
    }

    public static class PipelineBuilderExtensions
    {
        public static EasyMiddlewarePipeline CreateEasyPipeline(this IApplicationBuilder app)
        {
            return new EasyMiddlewarePipeline(app);
        }
    }
}
