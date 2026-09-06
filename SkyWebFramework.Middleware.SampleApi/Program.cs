using SkyWebFramework.Middleware.Core;
using SkyWebFramework.Middleware.PreBuilt;

var builder = WebApplication.CreateBuilder(args);

// Add API Explorer and Swagger Generator services
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "SkyWebFramework Middleware Test API",
        Version = "v1",
        Description = "Interactive Swagger UI for testing SkyWebFramework ASP.NET Core Middlewares"
    });
});

var app = builder.Build();

// ============================================================================
// Swagger UI Middleware (Configured at root URL: http://localhost:5000/)
// ============================================================================
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "SkyWebFramework API v1");
    c.RoutePrefix = string.Empty; // Serves Swagger UI directly at root (http://localhost:5000/)
});

// ============================================================================
// SkyWebFramework Middleware Pipeline Setup
// ============================================================================

// 1. Global Exception Handling (Maps exceptions to JSON error responses)
app.UseEasyErrorHandling(options =>
{
    options.ShowExceptionDetails = app.Environment.IsDevelopment();
    options.ExcludePaths = new[] { "/swagger" };
});

// 2. Security Headers (Injects X-Content-Type-Options, X-Frame-Options, X-XSS-Protection)
app.UseEasySecurityHeaders(options =>
{
    options.ExcludePaths = new[] { "/swagger" };
});

// 3. Correlation ID Tracking (Adds X-Correlation-ID header to every response)
app.UseEasyCorrelationId();

// 4. Request Timing (Adds Server-Timing header & tracks slow requests > 500ms)
app.UseEasyPerformance(options =>
{
    options.SlowRequestThresholdMs = 500;
    options.ExcludePaths = new[] { "/swagger" };
});

// 5. Request Deduplication (Deduplicates write requests using X-Request-ID header)
app.UseEasyRequestDeduplication(options =>
{
    options.HeaderName = "X-Request-ID";
    options.DeduplicationWindow = TimeSpan.FromSeconds(15);
    options.MaxStoredEntries = 1000;
    options.MaxResponseBodySizeBytes = 1024 * 1024; // 1 MB
    options.CacheFailedResponses = false;
    options.ExcludePaths = new[] { "/swagger" };
});

// 6. Rate Limiting (Applied to /api/ratelimit path, 5 requests per minute limit)
app.UseEasyMiddleware<RateLimitingMiddleware, RateLimitingOptions>(options =>
{
    options.RequestsPerMinute = 5;
    options.IncludePaths = new[] { "/api/ratelimit" };
});

// 7. API Key Authentication (Applied to /api/protected path)
app.UseEasyMiddleware<ApiKeyAuthMiddleware, ApiKeyAuthOptions>(options =>
{
    options.ValidApiKeys = new[] { "secret-api-key-123" };
    options.IncludePaths = new[] { "/api/protected" };
});

// ============================================================================
// Web API Endpoints for Live Interactive Testing in Swagger
// ============================================================================

// POST Endpoint: Request Deduplication
// Send multiple POST requests with identical "X-Request-ID: order-101" header within 15 seconds.
// Only 1 request will execute downstream; duplicate requests receive replayed response with "X-Request-Deduplicated: true".
int orderCounter = 0;
app.MapPost("/api/orders", (CreateOrderRequest request, HttpContext context) =>
{
    int currentExecution = Interlocked.Increment(ref orderCounter);
    var requestId = context.Request.Headers["X-Request-ID"].ToString();
    var orderId = Guid.NewGuid().ToString("N");

    return Results.Created($"/api/orders/{orderId}", new
    {
        OrderId = orderId,
        ItemName = request.ItemName,
        Quantity = request.Quantity,
        RequestId = requestId,
        ExecutionCount = currentExecution,
        ProcessedAt = DateTime.UtcNow
    });
})
.WithName("CreateOrder")
.WithSummary("Test RequestDeduplication Middleware (pass X-Request-ID header)");

// GET Endpoint: API Key Authentication
// Access with header "X-API-Key: secret-api-key-123" -> returns 200 OK.
// Access without header or invalid key -> returns 401 Unauthorized.
app.MapGet("/api/protected", (HttpContext context) =>
{
    var apiKey = context.Items["ApiKey"]?.ToString();
    return Results.Ok(new
    {
        Message = "Access Granted to Protected Endpoint!",
        AuthenticatedWithKey = apiKey
    });
})
.WithName("ProtectedEndpoint")
.WithSummary("Test ApiKeyAuth Middleware (pass X-API-Key: secret-api-key-123 header)");

// GET Endpoint: Rate Limiting
// Call this endpoint more than 5 times in 1 minute to receive HTTP 429 Too Many Requests.
int rateLimitCounter = 0;
app.MapGet("/api/ratelimit", () =>
{
    int count = Interlocked.Increment(ref rateLimitCounter);
    return Results.Ok(new
    {
        Message = "Request allowed within rate limit",
        CallCount = count
    });
})
.WithName("RateLimitEndpoint")
.WithSummary("Test RateLimiting Middleware (5 req/min limit)");

// GET Endpoint: Request Timing & Slow Request Tracking
// Delays for 600ms to trigger slow request logging (>500ms) and Server-Timing header.
app.MapGet("/api/slow", async () =>
{
    await Task.Delay(600);
    return Results.Ok(new
    {
        Message = "Completed slow operation",
        DurationMs = 600
    });
})
.WithName("SlowEndpoint")
.WithSummary("Test RequestTiming Middleware (>500ms warning)");

// GET Endpoint: Error Handling Exception Mapping
// Throws a ValidationException which is caught and mapped to HTTP 400 Bad Request JSON response.
app.MapGet("/api/error", () =>
{
    throw new ValidationException("This is a test validation error caught by ErrorHandlingMiddleware.");
})
.WithName("ErrorEndpoint")
.WithSummary("Test ErrorHandling Middleware exception mapping");

app.Run();

public record CreateOrderRequest(string ItemName, int Quantity);
