using SkyWebFramework.Middleware.Core;
using SkyWebFramework.Middleware.PreBuilt;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SkyWebFramework.Middleware.Tests
{
    public class RequestDeduplicationMiddlewareTests
    {
        private TestServer CreateServer(Action<RequestDeduplicationOptions>? configureOptions, RequestDelegate handler)
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        app.UseEasyRequestDeduplication(configureOptions);
                        app.Run(handler);
                    });
                });

            var host = hostBuilder.Start();
            return host.GetTestServer();
        }

        [Fact]
        public async Task FirstRequest_ExecutesDownstream()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Response Data");
            });

            var client = server.CreateClient();
            var request = new HttpRequestMessage(HttpMethod.Post, "/test");
            request.Headers.Add("X-Request-ID", "req-1");
            request.Content = new StringContent("Hello", Encoding.UTF8, "text/plain");

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, executionCount);
            Assert.False(response.Headers.Contains("X-Request-Deduplicated"));
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("Response Data", body);
        }

        [Fact]
        public async Task DuplicateRequest_DoesNotExecuteTwice_AndReplaysResponse()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Response Data");
            });

            var client = server.CreateClient();

            // First request
            var request1 = new HttpRequestMessage(HttpMethod.Post, "/test");
            request1.Headers.Add("X-Request-ID", "req-dup-1");
            request1.Content = new StringContent("Data", Encoding.UTF8, "text/plain");
            var response1 = await client.SendAsync(request1);
            Assert.Equal(HttpStatusCode.OK, response1.StatusCode);
            Assert.False(response1.Headers.Contains("X-Request-Deduplicated"));

            // Duplicate request
            var request2 = new HttpRequestMessage(HttpMethod.Post, "/test");
            request2.Headers.Add("X-Request-ID", "req-dup-1");
            request2.Content = new StringContent("Data", Encoding.UTF8, "text/plain");
            var response2 = await client.SendAsync(request2);

            Assert.Equal(HttpStatusCode.OK, response2.StatusCode);
            Assert.True(response2.Headers.Contains("X-Request-Deduplicated"));
            Assert.Equal("true", response2.Headers.GetValues("X-Request-Deduplicated").First());
            Assert.Equal(1, executionCount);

            var body2 = await response2.Content.ReadAsStringAsync();
            Assert.Equal("Response Data", body2);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(10)]
        [InlineData(50)]
        public async Task ConcurrentDuplicates_ExecutesDownstreamExactlyOnce(int concurrentCount)
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await Task.Delay(100); // Simulate processing time
                await context.Response.WriteAsync("Concurrent Response");
            });

            var client = server.CreateClient();
            var tasks = new Task<HttpResponseMessage>[concurrentCount];

            for (int i = 0; i < concurrentCount; i++)
            {
                tasks[i] = Task.Run(async () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, "/concurrent");
                    req.Headers.Add("X-Request-ID", "stress-req-id");
                    req.Content = new StringContent("Payload", Encoding.UTF8, "text/plain");
                    return await client.SendAsync(req);
                });
            }

            var responses = await Task.WhenAll(tasks);

            Assert.Equal(1, executionCount);

            int deduplicatedHeaderCount = 0;
            foreach (var resp in responses)
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var content = await resp.Content.ReadAsStringAsync();
                Assert.Equal("Concurrent Response", content);

                if (resp.Headers.Contains("X-Request-Deduplicated"))
                {
                    deduplicatedHeaderCount++;
                }
            }

            Assert.Equal(concurrentCount - 1, deduplicatedHeaderCount);
        }

        [Fact]
        public async Task DifferentRequestIDs_ExecuteIndependently()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync($"Response {executionCount}");
            });

            var client = server.CreateClient();

            var req1 = new HttpRequestMessage(HttpMethod.Post, "/test");
            req1.Headers.Add("X-Request-ID", "id-1");
            var resp1 = await client.SendAsync(req1);

            var req2 = new HttpRequestMessage(HttpMethod.Post, "/test");
            req2.Headers.Add("X-Request-ID", "id-2");
            var resp2 = await client.SendAsync(req2);

            Assert.Equal(2, executionCount);
            Assert.False(resp1.Headers.Contains("X-Request-Deduplicated"));
            Assert.False(resp2.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task MissingRequestID_ExecutesWithoutDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("OK");
            });

            var client = server.CreateClient();

            var req1 = new HttpRequestMessage(HttpMethod.Post, "/test");
            await client.SendAsync(req1);

            var req2 = new HttpRequestMessage(HttpMethod.Post, "/test");
            await client.SendAsync(req2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task UnsupportedHttpMethod_ExecutesWithoutDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("OK");
            });

            var client = server.CreateClient();

            var req1 = new HttpRequestMessage(HttpMethod.Get, "/test");
            req1.Headers.Add("X-Request-ID", "get-id");
            await client.SendAsync(req1);

            var req2 = new HttpRequestMessage(HttpMethod.Get, "/test");
            req2.Headers.Add("X-Request-ID", "get-id");
            await client.SendAsync(req2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task ExpirationWindow_AllowsReExecution()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.DeduplicationWindow = TimeSpan.FromMilliseconds(150);
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Expiring Response");
            });

            var client = server.CreateClient();

            var req1 = new HttpRequestMessage(HttpMethod.Post, "/test");
            req1.Headers.Add("X-Request-ID", "exp-id");
            await client.SendAsync(req1);
            Assert.Equal(1, executionCount);

            await Task.Delay(250);

            var req2 = new HttpRequestMessage(HttpMethod.Post, "/test");
            req2.Headers.Add("X-Request-ID", "exp-id");
            var resp2 = await client.SendAsync(req2);

            Assert.Equal(2, executionCount);
            Assert.False(resp2.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task MaxEntryCleanup_EvictsOldestEntries()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.MaxStoredEntries = 2;
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("OK");
            });

            var client = server.CreateClient();

            // Fill cache with 2 entries
            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "key-1");
            await client.SendAsync(r1);

            await Task.Delay(10);
            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "key-2");
            await client.SendAsync(r2);

            // Adding 3rd key evicts oldest key-1
            await Task.Delay(10);
            var r3 = new HttpRequestMessage(HttpMethod.Post, "/test"); r3.Headers.Add("X-Request-ID", "key-3");
            await client.SendAsync(r3);

            // Access key-1 again -> should re-execute because key-1 was evicted
            var r1Again = new HttpRequestMessage(HttpMethod.Post, "/test"); r1Again.Headers.Add("X-Request-ID", "key-1");
            var resp1Again = await client.SendAsync(r1Again);

            Assert.Equal(4, executionCount);
            Assert.False(resp1Again.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task DisabledMiddleware_BypassesDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.Enabled = false;
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Disabled Test");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "dis-1");
            await client.SendAsync(r1);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "dis-1");
            await client.SendAsync(r2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task ExcludedPaths_BypassesDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.ExcludePaths = new[] { "/excluded" };
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Excluded Path");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/excluded/test"); r1.Headers.Add("X-Request-ID", "exc-1");
            await client.SendAsync(r1);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/excluded/test"); r2.Headers.Add("X-Request-ID", "exc-1");
            await client.SendAsync(r2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task IncludedPaths_AppliesDeduplicationOnlyToMatchingPaths()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.IncludePaths = new[] { "/dedup" };
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("Included Path");
            });

            var client = server.CreateClient();

            // Non-matching path
            var r1 = new HttpRequestMessage(HttpMethod.Post, "/other"); r1.Headers.Add("X-Request-ID", "inc-1");
            await client.SendAsync(r1);
            var r2 = new HttpRequestMessage(HttpMethod.Post, "/other"); r2.Headers.Add("X-Request-ID", "inc-1");
            await client.SendAsync(r2);
            Assert.Equal(2, executionCount);

            // Matching path
            var r3 = new HttpRequestMessage(HttpMethod.Post, "/dedup/test"); r3.Headers.Add("X-Request-ID", "inc-2");
            await client.SendAsync(r3);
            var r4 = new HttpRequestMessage(HttpMethod.Post, "/dedup/test"); r4.Headers.Add("X-Request-ID", "inc-2");
            var resp4 = await client.SendAsync(r4);

            Assert.Equal(3, executionCount);
            Assert.True(resp4.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task FailedFirstRequest_WithCacheFailedResponsesFalse_DoesNotCacheFailureAndAllowsRetry()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.CacheFailedResponses = false;
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                await context.Response.WriteAsync("Error");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "err-1");
            var resp1 = await client.SendAsync(r1);
            Assert.Equal(HttpStatusCode.InternalServerError, resp1.StatusCode);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "err-1");
            var resp2 = await client.SendAsync(r2);
            Assert.Equal(HttpStatusCode.InternalServerError, resp2.StatusCode);

            Assert.Equal(2, executionCount);
            Assert.False(resp2.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task FailedFirstRequest_WithCacheFailedResponsesTrue_ReplaysFailure()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.CacheFailedResponses = true;
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                await context.Response.WriteAsync("Bad Request");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "err-2");
            var resp1 = await client.SendAsync(r1);
            Assert.Equal(HttpStatusCode.BadRequest, resp1.StatusCode);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "err-2");
            var resp2 = await client.SendAsync(r2);
            Assert.Equal(HttpStatusCode.BadRequest, resp2.StatusCode);

            Assert.Equal(1, executionCount);
            Assert.True(resp2.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task OversizedResponse_IsNotCached()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.MaxResponseBodySizeBytes = 100; // Small limit for testing
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                var largeBody = new string('A', 200);
                await context.Response.WriteAsync(largeBody);
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "large-1");
            var resp1 = await client.SendAsync(r1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "large-1");
            var resp2 = await client.SendAsync(r2);
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

            Assert.Equal(2, executionCount);
            Assert.False(resp2.Headers.Contains("X-Request-Deduplicated"));
        }

        [Fact]
        public async Task Cancellation_WaitingDuplicateCancelsItselfWithoutAffectingOwner()
        {
            int executionCount = 0;
            var tcs = new TaskCompletionSource<bool>();

            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await tcs.Task; // Hold execution
                await context.Response.WriteAsync("Owner Finished");
            });

            var client = server.CreateClient();

            // Start Request A (Owner)
            var taskA = Task.Run(async () =>
            {
                var reqA = new HttpRequestMessage(HttpMethod.Post, "/test");
                reqA.Headers.Add("X-Request-ID", "cancel-test-id");
                return await client.SendAsync(reqA);
            });

            await Task.Delay(50); // Ensure Request A is in-flight

            // Request B (Duplicate) with short cancellation token
            using var ctsB = new CancellationTokenSource(100);
            var taskB = Task.Run(async () =>
            {
                var reqB = new HttpRequestMessage(HttpMethod.Post, "/test");
                reqB.Headers.Add("X-Request-ID", "cancel-test-id");
                return await client.SendAsync(reqB, ctsB.Token);
            });

            // Request B should be canceled
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await taskB);

            // Now release Request A
            tcs.SetResult(true);

            var respA = await taskA;
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
            var bodyA = await respA.Content.ReadAsStringAsync();
            Assert.Equal("Owner Finished", bodyA);
            Assert.Equal(1, executionCount);
        }

        [Fact]
        public async Task ReplaySafeHeaders_ExcludesUnsafeHeadersAndRecalculatesContentLength()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                context.Response.Headers["Set-Cookie"] = "session=12345; path=/";
                context.Response.Headers["X-Custom-App-Header"] = "HeaderValue";
                await context.Response.WriteAsync("Sample Content");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "hdr-1");
            var resp1 = await client.SendAsync(r1);
            Assert.True(resp1.Headers.Contains("Set-Cookie"));
            Assert.True(resp1.Headers.Contains("X-Custom-App-Header"));

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "hdr-1");
            var resp2 = await client.SendAsync(r2);

            Assert.Equal(1, executionCount);
            Assert.True(resp2.Headers.Contains("X-Request-Deduplicated"));
            Assert.True(resp2.Headers.Contains("X-Custom-App-Header"));
            Assert.False(resp2.Headers.Contains("Set-Cookie")); // Excluded from replay
            Assert.NotNull(resp2.Content.Headers.ContentLength);
            Assert.Equal("Sample Content".Length, resp2.Content.Headers.ContentLength);
        }

        [Fact]
        public async Task DownstreamException_FaultsTaskAndClearsCache()
        {
            int executionCount = 0;
            using var server = CreateServer(null, context =>
            {
                int count = Interlocked.Increment(ref executionCount);
                if (count == 1)
                {
                    throw new InvalidOperationException("Downstream error");
                }
                return context.Response.WriteAsync("Success on retry");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "ex-id");
            await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(r1));

            // Retry with same ID should execute downstream and succeed
            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "ex-id");
            var resp2 = await client.SendAsync(r2);

            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            Assert.Equal(2, executionCount);
            var body2 = await resp2.Content.ReadAsStringAsync();
            Assert.Equal("Success on retry", body2);
        }

        [Fact]
        public async Task InvalidConfiguration_BypassesDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(opt =>
            {
                opt.HeaderName = ""; // Invalid header name
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("OK");
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "inv-1");
            await client.SendAsync(r1);
            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "inv-1");
            await client.SendAsync(r2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task OversizedRequestIDHeader_BypassesDeduplication()
        {
            int executionCount = 0;
            using var server = CreateServer(null, async context =>
            {
                Interlocked.Increment(ref executionCount);
                await context.Response.WriteAsync("OK");
            });

            var client = server.CreateClient();
            string oversizedId = new string('A', 600); // Exceeds 512 chars limit

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", oversizedId);
            await client.SendAsync(r1);
            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", oversizedId);
            await client.SendAsync(r2);

            Assert.Equal(2, executionCount);
        }

        [Fact]
        public async Task NoContent204_DoesNotSetContentLengthHeader()
        {
            int executionCount = 0;
            using var server = CreateServer(null, context =>
            {
                Interlocked.Increment(ref executionCount);
                context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                return Task.CompletedTask;
            });

            var client = server.CreateClient();

            var r1 = new HttpRequestMessage(HttpMethod.Post, "/test"); r1.Headers.Add("X-Request-ID", "204-id");
            var resp1 = await client.SendAsync(r1);
            Assert.Equal(HttpStatusCode.NoContent, resp1.StatusCode);

            var r2 = new HttpRequestMessage(HttpMethod.Post, "/test"); r2.Headers.Add("X-Request-ID", "204-id");
            var resp2 = await client.SendAsync(r2);

            Assert.Equal(HttpStatusCode.NoContent, resp2.StatusCode);
            Assert.Equal(1, executionCount);
            Assert.True(resp2.Headers.Contains("X-Request-Deduplicated"));
            Assert.False(resp2.Content.Headers.NonValidated.Contains("Content-Length"));
        }

        [Fact]
        public async Task ConcurrentFailedResponse_ServesWaitingRequestsAndPermitsSubsequentRetries()
        {
            int executionCount = 0;
            var ownerEnteredTcs = new TaskCompletionSource<bool>();
            var tcs = new TaskCompletionSource<bool>();

            using var server = CreateServer(opt =>
            {
                opt.CacheFailedResponses = false;
            }, async context =>
            {
                Interlocked.Increment(ref executionCount);
                ownerEnteredTcs.TrySetResult(true);
                await tcs.Task; // Hold execution to simulate in-flight
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                await context.Response.WriteAsync("Server Error");
            });

            var client = server.CreateClient();

            // Request A (Owner)
            var taskA = Task.Run(async () =>
            {
                var reqA = new HttpRequestMessage(HttpMethod.Post, "/test");
                reqA.Headers.Add("X-Request-ID", "concurrent-fail-id");
                return await client.SendAsync(reqA);
            });

            await ownerEnteredTcs.Task; // Wait until Request A is in-flight inside downstream handler

            // Request B (Concurrent Waiter)
            var taskB = Task.Run(async () =>
            {
                var reqB = new HttpRequestMessage(HttpMethod.Post, "/test");
                reqB.Headers.Add("X-Request-ID", "concurrent-fail-id");
                return await client.SendAsync(reqB);
            });

            await Task.Delay(50); // Ensure Request B is waiting on TaskCompletionSource

            // Complete downstream execution for Request A
            tcs.SetResult(true);

            var respA = await taskA;
            var respB = await taskB;

            Assert.Equal(HttpStatusCode.InternalServerError, respA.StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, respB.StatusCode);
            Assert.Equal(1, executionCount); // Downstream executed once for in-flight requests

            // Request C arriving AFTER completion should execute fresh because CacheFailedResponses = false
            var reqC = new HttpRequestMessage(HttpMethod.Post, "/test");
            reqC.Headers.Add("X-Request-ID", "concurrent-fail-id");
            var respC = await client.SendAsync(reqC);

            Assert.Equal(2, executionCount);
            Assert.Equal(HttpStatusCode.InternalServerError, respC.StatusCode);
        }
    }
}
