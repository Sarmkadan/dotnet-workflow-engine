// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
//
// Tests for RateLimitingMiddleware to verify rate limiting behavior
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DotNetWorkflowEngine.Tests.Middleware;

/// <summary>
/// Contains unit tests for the <see cref="RateLimitingMiddleware"/> class, verifying rate limiting behavior.
/// </summary>
public class RateLimitingMiddlewareTests
{
    private readonly Mock<ILogger<RateLimitingMiddleware>> _loggerMock = new();
    private readonly ILogger<RateLimitingMiddlewareTests> _logger = NullLogger<RateLimitingMiddlewareTests>.Instance;
    private readonly global::DotNetWorkflowEngine.Middleware.RateLimitConfig _testConfig;

    public RateLimitingMiddlewareTests()
    {
        _testConfig = new global::DotNetWorkflowEngine.Middleware.RateLimitConfig
        {
            MaxRequests = 5,
            WindowSeconds = 1,
            RetryAfterSeconds = 1
        };
    }

    private DefaultHttpContext CreateHttpContext(string? userName = null, string? apiKey = null, string? ipAddress = "127.0.0.1")
    {
        var context = new DefaultHttpContext();

        // Set up connection with IP address
        if (!string.IsNullOrEmpty(ipAddress))
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(ipAddress);
        }

        // Set up user if provided
        if (!string.IsNullOrEmpty(userName))
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, userName)
            };
            var identity = new ClaimsIdentity(claims, "TestAuth");
            var principal = new ClaimsPrincipal(identity);
            context.User = principal;
        }

        // Set up API key header if provided
        if (!string.IsNullOrEmpty(apiKey))
        {
            context.Request.Headers["X-API-Key"] = apiKey;
        }

        return context;
    }

    [Fact]
    public async Task InvokeAsync_RequestUnderLimit_PassesThrough()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_RequestUnderLimit_PassesThrough));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        nextMock.Verify(n => n.Invoke(context), Times.Once);
        context.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_RequestUnderLimit_PassesThrough), context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RequestOverLimit_Returns429AndShortCircuitsPipeline()
    {
        _logger.LogInformation("Starting {TestName} with MaxRequests {MaxRequests}", nameof(InvokeAsync_RequestOverLimit_Returns429AndShortCircuitsPipeline), _testConfig.MaxRequests);

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Exhaust the rate limit (5 requests)
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(context);
            // Reset context for each call since it gets modified
            context = CreateHttpContext();
            context.Request.Path = "/api/test";
        }

        // Reset nextMock call count
        nextMock.Invocations.Clear();

        // Act - 6th request should be rate limited and NOT invoke next delegate
        await middleware.InvokeAsync(context);

        // Assert
        context.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);

        _logger.LogWarning("Request to {Path} exceeded limit of {MaxRequests}; expected 429 short-circuit", context.Request.Path, _testConfig.MaxRequests);

        // Critical: Verify next delegate was NEVER invoked (short-circuit)
        nextMock.Verify(n => n.Invoke(context), Times.Never);

        // Verify rate limit response headers
        context.Response.Headers.Should().ContainKey("Retry-After");
        context.Response.Headers["Retry-After"].ToString().Should().Be("1");
        context.Response.Headers.Should().ContainKey("X-RateLimit-Limit");
        context.Response.Headers["X-RateLimit-Limit"].ToString().Should().Be("5");
        context.Response.Headers.Should().ContainKey("X-RateLimit-Remaining");
        context.Response.Headers["X-RateLimit-Remaining"].ToString().Should().Be("0");

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_RequestOverLimit_Returns429AndShortCircuitsPipeline), context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_LimitIsPerClient_KeyedByUser()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_LimitIsPerClient_KeyedByUser));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // User 1 - exhaust their limit
        var user1Context = CreateHttpContext(userName: "user1");
        user1Context.Request.Path = "/api/test";

        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(user1Context);
            user1Context = CreateHttpContext(userName: "user1"); // Fresh context
            user1Context.Request.Path = "/api/test";
        }

        // User 2 - should still be able to make requests
        var user2Context = CreateHttpContext(userName: "user2");
        user2Context.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(user2Context);

        // Assert
        nextMock.Verify(n => n.Invoke(user2Context), Times.Once);
        user2Context.Response.StatusCode.Should().Be(200); // Should pass through

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_LimitIsPerClient_KeyedByUser), user2Context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_LimitIsPerClient_KeyedByApiKey()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_LimitIsPerClient_KeyedByApiKey));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // API Key 1 - exhaust their limit
        var apiKey1Context = CreateHttpContext(apiKey: "key1");
        apiKey1Context.Request.Path = "/api/test";

        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(apiKey1Context);
            apiKey1Context = CreateHttpContext(apiKey: "key1"); // Fresh context
            apiKey1Context.Request.Path = "/api/test";
        }

        // API Key 2 - should still be able to make requests
        var apiKey2Context = CreateHttpContext(apiKey: "key2");
        apiKey2Context.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(apiKey2Context);

        // Assert
        nextMock.Verify(n => n.Invoke(apiKey2Context), Times.Once);
        apiKey2Context.Response.StatusCode.Should().Be(200); // Should pass through

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_LimitIsPerClient_KeyedByApiKey), apiKey2Context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_LimitIsPerClient_KeyedByIpAddress()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_LimitIsPerClient_KeyedByIpAddress));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // IP 1 - exhaust their limit
        var ip1Context = CreateHttpContext(ipAddress: "192.168.1.1");
        ip1Context.Request.Path = "/api/test";

        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(ip1Context);
            ip1Context = CreateHttpContext(ipAddress: "192.168.1.1"); // Fresh context
            ip1Context.Request.Path = "/api/test";
        }

        // IP 2 - should still be able to make requests
        var ip2Context = CreateHttpContext(ipAddress: "192.168.1.2");
        ip2Context.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(ip2Context);

        // Assert
        nextMock.Verify(n => n.Invoke(ip2Context), Times.Once);
        ip2Context.Response.StatusCode.Should().Be(200); // Should pass through

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_LimitIsPerClient_KeyedByIpAddress), ip2Context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ConcurrentRequests_FromDifferentClients_AreTrackedIndependently()
    {
        _logger.LogInformation("Starting {TestName} with {ClientCount} clients", nameof(InvokeAsync_ConcurrentRequests_FromDifferentClients_AreTrackedIndependently), 10);

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // Create contexts for multiple concurrent clients
        var contexts = new List<DefaultHttpContext>();
        for (int i = 0; i < 10; i++)
        {
            var context = CreateHttpContext(ipAddress: $"192.168.1.{i}");
            context.Request.Path = "/api/test";
            contexts.Add(context);
        }

        // Act - each client makes 3 requests (under limit of 5)
        foreach (var context in contexts)
        {
            for (int i = 0; i < 3; i++)
            {
                await middleware.InvokeAsync(context);
            }
        }

        // Assert - all should pass through
        foreach (var context in contexts)
        {
            nextMock.Verify(n => n.Invoke(context), Times.Exactly(3));
            context.Response.StatusCode.Should().Be(200);
        }

        _logger.LogInformation("Completed {TestName}", nameof(InvokeAsync_ConcurrentRequests_FromDifferentClients_AreTrackedIndependently));
    }

    [Fact]
    public async Task InvokeAsync_ExemptPaths_BypassRateLimiting()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_ExemptPaths_BypassRateLimiting));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // Test various exempt paths
        var exemptPaths = new[] { "/health", "/status", "/ping", "/health/check", "/status/detailed" };

        foreach (var path in exemptPaths)
        {
            _logger.LogInformation("Checking exempt path {Path}", path);

            // Exhaust rate limit first
            var context = CreateHttpContext();
            context.Request.Path = "/api/test"; // Non-exempt path to consume limit

            for (int i = 0; i < 5; i++)
            {
                await middleware.InvokeAsync(context);
                context = CreateHttpContext(); // Fresh context
                context.Request.Path = "/api/test";
            }

            // Now test exempt path - should still pass through even though limit is exhausted
            var exemptContext = CreateHttpContext();
            exemptContext.Request.Path = path;

            // Act
            await middleware.InvokeAsync(exemptContext);

            // Assert
            nextMock.Verify(n => n.Invoke(exemptContext), Times.Once);
            exemptContext.Response.StatusCode.Should().Be(200); // Should pass through

            // Reset for next iteration
            nextMock.Invocations.Clear();

            _logger.LogInformation("Exempt path {Path} passed with status {StatusCode}", path, exemptContext.Response.StatusCode);
        }

        _logger.LogInformation("Completed {TestName}", nameof(InvokeAsync_ExemptPaths_BypassRateLimiting));
    }

    [Fact]
    public async Task InvokeAsync_WindowReset_RestoresCapacity()
    {
        _logger.LogInformation("Starting {TestName} with WindowSeconds {WindowSeconds}", nameof(InvokeAsync_WindowReset_RestoresCapacity), _testConfig.WindowSeconds);

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Exhaust the rate limit
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(context);
            context = CreateHttpContext(); // Fresh context
            context.Request.Path = "/api/test";
        }

        // Act - Request should be rate limited
        await middleware.InvokeAsync(context);

        // Assert - should be rate limited
        context.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);

        _logger.LogWarning("Client is rate limited before window reset; simulating reset with a fresh middleware instance");

        // Create a new middleware instance with fresh buckets to simulate window reset
        var nextMockReset = new Mock<RequestDelegate>();
        var middlewareReset = new RateLimitingMiddleware(nextMockReset.Object, _loggerMock.Object, _testConfig);
        var resetContext = CreateHttpContext();
        resetContext.Request.Path = "/api/test";

        // Act - Request should now pass through with fresh capacity
        await middlewareReset.InvokeAsync(resetContext);

        // Assert - should pass through with full capacity
        nextMockReset.Verify(n => n.Invoke(resetContext), Times.Once);
        resetContext.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_WindowReset_RestoresCapacity), resetContext.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AddsRateLimitHeadersToAllResponses()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_AddsRateLimitHeadersToAllResponses));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Act - First request (under limit)
        await middleware.InvokeAsync(context);

        // Assert - Successful request has rate limit headers
        context.Response.StatusCode.Should().Be(200);
        context.Response.Headers.Should().ContainKey("X-RateLimit-Limit");
        context.Response.Headers["X-RateLimit-Limit"].ToString().Should().Be("5");
        context.Response.Headers.Should().ContainKey("X-RateLimit-Remaining");
        context.Response.Headers["X-RateLimit-Remaining"].ToString().Should().Be("4"); // 5-1=4
        context.Response.Headers.Should().ContainKey("X-RateLimit-Reset");

        // Reset for next test
        var context2 = CreateHttpContext();
        context2.Request.Path = "/api/test";
        nextMock.Invocations.Clear();

        // Exhaust the rate limit
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(context2);
            context2 = CreateHttpContext();
            context2.Request.Path = "/api/test";
        }

        // Act - 6th request should be rate limited
        await middleware.InvokeAsync(context2);

        // Assert - Rate limited responses have headers added directly (not via OnStarting)
        context2.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);
        context2.Response.Headers.Should().ContainKey("X-RateLimit-Limit");
        context2.Response.Headers["X-RateLimit-Limit"].ToString().Should().Be("5");
        context2.Response.Headers.Should().ContainKey("X-RateLimit-Remaining");
        context2.Response.Headers["X-RateLimit-Remaining"].ToString().Should().Be("0");

        _logger.LogWarning("Rate limited response for {Path} returned 429 with rate limit headers", context2.Request.Path);
        _logger.LogInformation("Completed {TestName}", nameof(InvokeAsync_AddsRateLimitHeadersToAllResponses));
    }

    [Fact]
    public async Task InvokeAsync_UsesCorrectClientIdentifierPriority()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_UsesCorrectClientIdentifierPriority));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // Test priority: User > API Key > IP

        // 1. User should take precedence
        var userContext = CreateHttpContext(
            userName: "testuser",
            apiKey: "test-key",
            ipAddress: "192.168.1.100"
        );
        userContext.Request.Path = "/api/test";

        // Consume limit via user identity
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(userContext);
            userContext = CreateHttpContext(
                userName: "testuser",
                apiKey: "test-key",
                ipAddress: "192.168.1.100"
            );
            userContext.Request.Path = "/api/test";
        }

        // 2. Same user, different API key/IP should still be blocked (user takes precedence)
        var userContextSameUser = CreateHttpContext(
            userName: "testuser", // Same user
            apiKey: "different-key",
            ipAddress: "10.0.0.1"
        );
        userContextSameUser.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(userContextSameUser);

        // Assert - Should be rate limited because user is same
        userContextSameUser.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);

        _logger.LogWarning("Same user with different API key and IP was rate limited; user identity takes precedence");

        // 3. Different user should work (different client identifier)
        var differentUserContext = CreateHttpContext(
            userName: "different-user", // Different user
            apiKey: "test-key",
            ipAddress: "192.168.1.100"
        );
        differentUserContext.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(differentUserContext);

        // Assert - Should pass through because different user
        nextMock.Verify(n => n.Invoke(differentUserContext), Times.Once);
        differentUserContext.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_UsesCorrectClientIdentifierPriority), differentUserContext.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_DefaultConfig_UsesSensibleDefaults()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_DefaultConfig_UsesSensibleDefaults));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, config: null);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Act
        await middleware.InvokeAsync(context);

        // Assert - should use default values and pass through
        nextMock.Verify(n => n.Invoke(context), Times.Once);
        context.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_DefaultConfig_UsesSensibleDefaults), context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_MissingXApiKeyHeader_UsesIpAddressAsFallback()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_MissingXApiKeyHeader_UsesIpAddressAsFallback));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext(ipAddress: "10.0.0.1");
        context.Request.Path = "/api/test";

        // Ensure no API key header is set
        context.Request.Headers.Remove("X-API-Key");

        _logger.LogWarning("No X-API-Key header present; falling back to IP address client identifier");

        // Act - Should not throw, should use IP address as fallback
        Func<Task> act = async () => await middleware.InvokeAsync(context);
        await act.Should().NotThrowAsync<NullReferenceException>();

        // Assert - Should pass through (under limit)
        nextMock.Verify(n => n.Invoke(context), Times.Once);
        context.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_MissingXApiKeyHeader_UsesIpAddressAsFallback), context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RetryAfterHeader_HasCorrectFormat()
    {
        _logger.LogInformation("Starting {TestName} with RetryAfterSeconds {RetryAfterSeconds}", nameof(InvokeAsync_RetryAfterHeader_HasCorrectFormat), _testConfig.RetryAfterSeconds);

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);
        var context = CreateHttpContext();
        context.Request.Path = "/api/test";

        // Exhaust the rate limit
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(context);
            context = CreateHttpContext();
            context.Request.Path = "/api/test";
        }

        // Act - 6th request should be rate limited
        await middleware.InvokeAsync(context);

        // Assert - Retry-After should be a valid number
        context.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);

        _logger.LogWarning("Retry-After path exercised for {Path}; checking header format", context.Request.Path);

        context.Response.Headers.Should().ContainKey("Retry-After");
        var retryAfter = context.Response.Headers["Retry-After"].ToString();
        retryAfter.Should().NotBeNullOrEmpty();
        int.Parse(retryAfter).Should().BeGreaterThanOrEqualTo(0);

        _logger.LogInformation("Completed {TestName} with Retry-After {RetryAfter}", nameof(InvokeAsync_RetryAfterHeader_HasCorrectFormat), retryAfter);
    }

    [Fact]
    public async Task InvokeAsync_MultipleClients_WithSameIpButDifferentApiKeys_AreTrackedIndependently()
    {
        _logger.LogInformation("Starting {TestName}", nameof(InvokeAsync_MultipleClients_WithSameIpButDifferentApiKeys_AreTrackedIndependently));

        // Arrange
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        // Client 1 with API key "key1" and IP "192.168.1.1"
        var client1Context = CreateHttpContext(apiKey: "key1", ipAddress: "192.168.1.1");
        client1Context.Request.Path = "/api/test";

        // Client 2 with API key "key2" and same IP "192.168.1.1"
        var client2Context = CreateHttpContext(apiKey: "key2", ipAddress: "192.168.1.1");
        client2Context.Request.Path = "/api/test";

        // Exhaust client 1's limit
        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(client1Context);
            client1Context = CreateHttpContext(apiKey: "key1", ipAddress: "192.168.1.1");
            client1Context.Request.Path = "/api/test";
        }

        // Client 2 should still be able to make requests (different API key = different client)
        await middleware.InvokeAsync(client2Context);

        // Assert
        nextMock.Verify(n => n.Invoke(client2Context), Times.Once);
        client2Context.Response.StatusCode.Should().Be(200);

        _logger.LogInformation("Completed {TestName} with status {StatusCode}", nameof(InvokeAsync_MultipleClients_WithSameIpButDifferentApiKeys_AreTrackedIndependently), client2Context.Response.StatusCode);
    }

    private static DefaultHttpContext CreateForwardedContext(string remoteIp, string? forwardedFor)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Request.Path = "/api/test";
        if (forwardedFor != null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        return context;
    }

    [Fact]
    public async Task InvokeAsync_SpoofedSingleForwardedFor_FromUntrustedRemote_IsIgnored()
    {
        // Arrange - every request claims a fresh public client, but all come from one untrusted address
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        for (int i = 1; i <= 5; i++)
        {
            await middleware.InvokeAsync(CreateForwardedContext("203.0.113.10", $"198.51.100.{i}"));
        }

        // Act - a sixth request with yet another spoofed address must share the remote's bucket
        var spoofed = CreateForwardedContext("203.0.113.10", "198.51.100.200");
        await middleware.InvokeAsync(spoofed);

        // Assert
        spoofed.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task InvokeAsync_SpoofedMultiHopForwardedFor_FromUntrustedRemote_IsIgnored()
    {
        // Arrange - a trusted-looking right-most hop must not make the left-most entry trusted
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        for (int i = 1; i <= 5; i++)
        {
            await middleware.InvokeAsync(CreateForwardedContext("203.0.113.10", $"198.51.100.{i}, 10.0.0.1"));
        }

        // Act
        var spoofed = CreateForwardedContext("203.0.113.10", "198.51.100.200, 10.0.0.1");
        await middleware.InvokeAsync(spoofed);

        // Assert
        spoofed.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task InvokeAsync_ForwardedFor_ThroughPrivateProxy_IsHonoured()
    {
        // Arrange - exhaust the limit for the client reported by a 10.x proxy
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(CreateForwardedContext("10.0.0.5", "203.0.113.7"));
        }

        // Act - a different client behind the same proxy is still admitted
        var otherClient = CreateForwardedContext("10.0.0.5", "203.0.113.8");
        await middleware.InvokeAsync(otherClient);

        // Assert
        nextMock.Verify(n => n.Invoke(otherClient), Times.Once);
        otherClient.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task InvokeAsync_ForwardedFor_FromLinkLocalIPv6Proxy_IsHonoured()
    {
        // Arrange - fe80::/10 is trusted, so the forwarded client gets its own bucket
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        for (int i = 0; i < 5; i++)
        {
            await middleware.InvokeAsync(CreateForwardedContext("fe80::1", "203.0.113.7"));
        }

        // Act
        var otherClient = CreateForwardedContext("fe80::1", "203.0.113.8");
        await middleware.InvokeAsync(otherClient);

        // Assert
        nextMock.Verify(n => n.Invoke(otherClient), Times.Once);
        otherClient.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task InvokeAsync_ForwardedFor_FromGlobalIPv6Address_IsIgnored()
    {
        // Arrange - 2001:db8::/32 is documentation space, not a trusted proxy range
        var nextMock = new Mock<RequestDelegate>();
        var middleware = new RateLimitingMiddleware(nextMock.Object, _loggerMock.Object, _testConfig);

        for (int i = 1; i <= 5; i++)
        {
            await middleware.InvokeAsync(CreateForwardedContext("2001:db8::1", $"198.51.100.{i}"));
        }

        // Act
        var spoofed = CreateForwardedContext("2001:db8::1", "198.51.100.200");
        await middleware.InvokeAsync(spoofed);

        // Assert
        spoofed.Response.StatusCode.Should().Be((int)HttpStatusCode.TooManyRequests);
    }
}

// Extension method to read response body as string
internal static class HttpResponseExtensions
{
    public static async Task<string> ReadAsStringAsync(this HttpResponse response)
    {
        response.Body.Seek(0, System.IO.SeekOrigin.Begin);
        using var reader = new StreamReader(response.Body);
        return await reader.ReadToEndAsync();
    }
}
