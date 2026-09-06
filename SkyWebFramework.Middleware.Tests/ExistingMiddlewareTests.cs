using SkyWebFramework.Middleware.Core;
using SkyWebFramework.Middleware.PreBuilt;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace SkyWebFramework.Middleware.Tests
{
    public class ExistingMiddlewareTests
    {
        [Fact]
        public async Task ApiKeyAuthMiddleware_ValidKey_AllowsAccess()
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        app.UseEasyMiddleware<ApiKeyAuthMiddleware, ApiKeyAuthOptions>(opt =>
                        {
                            opt.ValidApiKeys = new[] { "valid-key-123" };
                        });
                        app.Run(ctx => ctx.Response.WriteAsync("Authenticated"));
                    });
                });

            using var host = hostBuilder.Start();
            var client = host.GetTestServer().CreateClient();

            var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("X-API-Key", "valid-key-123");
            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Equal("Authenticated", content);
        }

        [Fact]
        public async Task ApiKeyAuthMiddleware_InvalidKey_Returns401()
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        app.UseEasyMiddleware<ApiKeyAuthMiddleware, ApiKeyAuthOptions>(opt =>
                        {
                            opt.ValidApiKeys = new[] { "valid-key-123" };
                        });
                        app.Run(ctx => ctx.Response.WriteAsync("Authenticated"));
                    });
                });

            using var host = hostBuilder.Start();
            var client = host.GetTestServer().CreateClient();

            var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("X-API-Key", "wrong-key");
            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task SecurityHeadersMiddleware_AddsHeaders()
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        app.UseEasySecurityHeaders();
                        app.Run(ctx => ctx.Response.WriteAsync("Secure"));
                    });
                });

            using var host = hostBuilder.Start();
            var client = host.GetTestServer().CreateClient();

            var response = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.Contains("X-Content-Type-Options"));
            Assert.True(response.Headers.Contains("X-Frame-Options"));
        }

        [Fact]
        public async Task CorrelationIdMiddleware_AddsCorrelationIdHeader()
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        app.UseEasyCorrelationId();
                        app.Run(ctx => ctx.Response.WriteAsync("Correlated"));
                    });
                });

            using var host = hostBuilder.Start();
            var client = host.GetTestServer().CreateClient();

            var response = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.Contains("X-Correlation-ID"));
        }
    }
}
