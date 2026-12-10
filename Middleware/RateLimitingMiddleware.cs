// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace DotNetWorkflowEngine.Middleware;

/// <summary>
/// Rate limiting middleware that enforces request quotas per client/user.
/// Uses a token bucket algorithm to allow burst traffic while maintaining
/// average rate limits. Configured limits prevent abuse and ensure fair resource
/// allocation. Bypasses rate limiting for service-to-service communication.
///
/// <para>Client identification is hardened against spoofing:</para>
/// <list type="bullet">
/// <item>Authenticated users are identified by their user ID</item>
/// <item>API keys are used when present</item>
/// <item>Client IP addresses are resolved through trusted proxy handling</item>
/// <item>X-Forwarded-For headers are only trusted from configured trusted proxies</item>
/// <item>Returns 429 with Retry-After header when limits are exceeded</item>
/// </list>
/// </summary>
public class RateLimitingMiddleware
{
    private const int TokensConsumedPerRequest = 1;
    private const int TooManyRequestsStatusCode = StatusCodes.Status429TooManyRequests;
    private const string NoTokensRemainingHeaderValue = "0";
    private const string ForwardedForHeaderName = "X-Forwarded-For";
    private const string ApiKeyHeaderName = "X-API-Key";
    private const string RetryAfterHeaderName = "Retry-After";
    private const string RateLimitLimitHeaderName = "X-RateLimit-Limit";
    private const string RateLimitRemainingHeaderName = "X-RateLimit-Remaining";
    private const string RateLimitResetHeaderName = "X-RateLimit-Reset";
    private static readonly string[] ExemptPaths = { "/health", "/status", "/ping" };

    // Trusted proxy addresses (IPv6 loopback); ranges are checked numerically below
    private static readonly IPAddress Ipv6Loopback = IPAddress.Parse("::1");

    // Integer range bounds for trusted proxy checks
    private const ulong Ipv6LinkLocalRangeStart = 0xfe80000000000000;
    private const ulong Ipv6LinkLocalRangeEnd = 0xfebfffffffffffff;
    private const uint PrivateNetwork10RangeStart = 0x0A000000;
    private const uint PrivateNetwork10RangeEnd = 0x0AFFFFFF;
    private const uint PrivateNetwork172RangeStart = 0xAC100000;
    private const uint PrivateNetwork172RangeEnd = 0xAC1FFFFF;
    private const uint PrivateNetwork192RangeStart = 0xC0A80000;
    private const uint PrivateNetwork192RangeEnd = 0xC0A8FFFF;
    private const uint LoopbackRangeStart = 0x7F000000;
    private const uint LoopbackRangeEnd = 0x7FFFFFFF;
    private const uint LinkLocalRangeStart = 0xA9FE0000;
    private const uint LinkLocalRangeEnd = 0xA9FEFFFF;

    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitingMiddleware> _logger;
    private readonly RateLimitConfig _config;
    private readonly Dictionary<string, RateLimitBucket> _buckets = new();
    private readonly HashSet<IPAddress> _trustedProxies;

    /// <summary>
    /// Initializes a new instance of the <see cref="RateLimitingMiddleware"/> class.
    /// </summary>
    /// <param name="next">The next delegate in the request pipeline.</param>
    /// <param name="logger">The logger used to record rate limiting events.</param>
    /// <param name="config">Optional rate limiting configuration; defaults are used when omitted.</param>
    public RateLimitingMiddleware(
        RequestDelegate next,
        ILogger<RateLimitingMiddleware> logger,
        RateLimitConfig? config = null)
    {
        _next = next;
        _logger = logger;
        _config = config ?? new RateLimitConfig();
        // Single trusted addresses. Private, loopback, and link-local ranges are matched
        // by range comparison in IsTrustedProxy instead of being expanded address by address.
        _trustedProxies = new HashSet<IPAddress> { Ipv6Loopback };
    }

    /// <summary>
    /// Checks if an IP address is in the trusted proxy list.
    /// </summary>
    private bool IsTrustedProxy(IPAddress ipAddress)
    {
        // Treat IPv4-mapped IPv6 (::ffff:a.b.c.d) as the IPv4 address it represents
        if (ipAddress.IsIPv4MappedToIPv6)
            ipAddress = ipAddress.MapToIPv4();

        if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            // For IPv6, check if it's in any of our ranges (high 64 bits, network byte order)
            var bytes = ipAddress.GetAddressBytes();
            var longValue = BinaryPrimitives.ReadUInt64BigEndian(bytes);
            return _trustedProxies.Contains(ipAddress) ||
                   (longValue >= Ipv6LinkLocalRangeStart && longValue <= Ipv6LinkLocalRangeEnd); // link-local check
        }
        else
        {
            // For IPv4, check if it's in our ranges
            var bytes = ipAddress.GetAddressBytes();
            if (BitConverter.IsLittleEndian)
                Array.Reverse(bytes);
            var ip = BitConverter.ToUInt32(bytes, 0);
            return _trustedProxies.Contains(ipAddress) ||
                   (ip >= PrivateNetwork10RangeStart && ip <= PrivateNetwork10RangeEnd) || // 10.0.0.0/8
                   (ip >= PrivateNetwork172RangeStart && ip <= PrivateNetwork172RangeEnd) || // 172.16.0.0/12
                   (ip >= PrivateNetwork192RangeStart && ip <= PrivateNetwork192RangeEnd) || // 192.168.0.0/16
                   (ip >= LoopbackRangeStart && ip <= LoopbackRangeEnd) ||                 // 127.0.0.0/8
                   (ip >= LinkLocalRangeStart && ip <= LinkLocalRangeEnd);                 // 169.254.0.0/16
        }
    }

    /// <summary>
    /// Resolves the client IP address. X-Forwarded-For is only read when the direct connection
    /// comes from a trusted proxy; otherwise the connection address is returned. The header is
    /// walked from right to left, skipping trusted proxies, and the first untrusted address is
    /// the client. This prevents spoofing, where a client sets X-Forwarded-For to reset its limit.
    /// </summary>
    private IPAddress? GetRealClientIpAddress(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;

        // Only a trusted connection may supply forwarded addresses
        if (remoteIp == null || !IsTrustedProxy(remoteIp))
            return remoteIp;

        if (!context.Request.Headers.TryGetValue(ForwardedForHeaderName, out var xForwardedFor))
            return remoteIp;

        var forwardedIps = xForwardedFor.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // The right-most entry was added by the nearest hop; walk left past trusted proxies
        IPAddress? leftmost = null;
        for (var i = forwardedIps.Length - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(forwardedIps[i], out var hop))
            {
                // An unparseable hop means the chain cannot be trusted beyond this point
                _logger.LogWarning("Ignoring malformed X-Forwarded-For header from trusted proxy {RemoteIp}", remoteIp);
                return remoteIp;
            }

            leftmost = hop;
            if (!IsTrustedProxy(hop))
                return hop;
        }

        // Every hop is a trusted proxy: the left-most entry is the original client
        return leftmost ?? remoteIp;
    }

    /// <summary>
    /// Invokes the middleware, checking rate limit quota for the current request.
    /// Returns 429 Too Many Requests if quota is exceeded, otherwise proceeds.
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // Skip rate limiting for health checks and internal endpoints
        if (IsExemptPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var clientId = GetClientIdentifier(context);
        var bucket = GetOrCreateBucket(clientId);

        if (!bucket.TryConsume(TokensConsumedPerRequest))
        {
            _logger.LogWarning(
                "Rate limit exceeded for client {ClientId}. Limit: {Limit} req/{Window}",
                clientId,
                _config.MaxRequests,
                _config.WindowSeconds);

            context.Response.StatusCode = TooManyRequestsStatusCode;
            context.Response.Headers.Add(RetryAfterHeaderName, _config.RetryAfterSeconds.ToString());
            context.Response.Headers.Add(RateLimitLimitHeaderName, _config.MaxRequests.ToString());
            context.Response.Headers.Add(RateLimitRemainingHeaderName, NoTokensRemainingHeaderValue);

            await context.Response.WriteAsJsonAsync(new
            {
                error = "Rate limit exceeded",
                retryAfter = _config.RetryAfterSeconds
            });

            return;
        }

        // Add rate limit headers now, so they are present on the response whether or not the
        // downstream pipeline has started writing it. Assignment (not Add) avoids duplicate-key errors.
        context.Response.Headers[RateLimitLimitHeaderName] = _config.MaxRequests.ToString();
        context.Response.Headers[RateLimitRemainingHeaderName] = bucket.TokensRemaining.ToString();
        context.Response.Headers[RateLimitResetHeaderName] = ((DateTimeOffset)bucket.ResetTime).ToUnixTimeSeconds().ToString();

        await _next(context);
    }

    /// <summary>
    /// Extracts or creates a client identifier from the request.
    /// Priority: authenticated user ID > API key > resolved client IP address
    /// The client IP address is resolved through trusted proxy handling to prevent spoofing.
    /// </summary>
    private string GetClientIdentifier(HttpContext context)
    {
        // Use authenticated user if available
        if (!string.IsNullOrEmpty(context.User?.Identity?.Name))
            return $"user:{context.User.Identity.Name}";

        // Use API key from header if present
        if (context.Request.Headers.TryGetValue(ApiKeyHeaderName, out var apiKey))
            return $"apikey:{apiKey}";

        // Fall back to resolved client IP address (handles trusted proxies and X-Forwarded-For)
        var clientIp = GetRealClientIpAddress(context);
        var ipString = clientIp?.ToString() ?? "unknown";
        return $"ip:{ipString}";
    }

    /// <summary>
    /// Gets or creates a rate limit bucket for a client.
    /// Buckets are cleaned up when they expire to prevent memory leaks.
    /// </summary>
    private RateLimitBucket GetOrCreateBucket(string clientId)
    {
        lock (_buckets)
        {
            // Clean up expired buckets periodically
            var expiredKeys = _buckets
                .Where(kvp => kvp.Value.IsExpired)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expiredKeys)
                _buckets.Remove(key);

            if (!_buckets.TryGetValue(clientId, out var bucket))
            {
                bucket = new RateLimitBucket(_config.MaxRequests, _config.WindowSeconds);
                _buckets[clientId] = bucket;
            }

            return bucket;
        }
    }

    /// <summary>
    /// Determines if a request path should be exempt from rate limiting.
    /// Typically exempts health checks and status endpoints.
    /// </summary>
    private bool IsExemptPath(PathString path)
    {
        return ExemptPaths.Any(p => path.StartsWithSegments(p));
    }
}

/// <summary>
/// Configuration for rate limiting behavior.
/// </summary>
public class RateLimitConfig
{
    private const int DefaultMaxRequests = 100;
    private const int DefaultWindowSeconds = 60;
    private const int DefaultRetryAfterSeconds = 60;

    /// <summary>
    /// Gets or sets the maximum number of requests allowed within the time window.
    /// </summary>
    public int MaxRequests { get; set; } = DefaultMaxRequests;
    /// <summary>
    /// Gets or sets the duration of the rate limiting window in seconds.
    /// </summary>
    public int WindowSeconds { get; set; } = DefaultWindowSeconds;
    /// <summary>
    /// Gets or sets the number of seconds a client must wait before retrying after being rate limited.
    /// </summary>
    public int RetryAfterSeconds { get; set; } = DefaultRetryAfterSeconds;
}

/// <summary>
/// Token bucket for tracking and limiting requests per client.
/// Implements the token bucket algorithm for fair rate limiting.
/// </summary>
internal class RateLimitBucket
{
    private readonly int _maxTokens;
    private readonly double _refillRate;
    private double _tokens;
    private DateTime _lastRefill;

    public DateTime ResetTime { get; private set; }
    public int TokensRemaining => (int)_tokens;
    public bool IsExpired => DateTime.UtcNow > ResetTime;

    public RateLimitBucket(int maxTokens, int windowSeconds)
    {
        _maxTokens = maxTokens;
        _tokens = maxTokens;
        _refillRate = maxTokens / (double)windowSeconds; // tokens per second
        _lastRefill = DateTime.UtcNow;
        ResetTime = DateTime.UtcNow.AddSeconds(windowSeconds);
    }

    /// <summary>
    /// Attempts to consume a token from the bucket. Refills tokens based on
    /// elapsed time since the last refill, then checks if quota allows consumption.
    /// </summary>
    public bool TryConsume(int count)
    {
        lock (this)
        {
            RefillTokens();

            if (_tokens >= count)
            {
                _tokens -= count;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Refills tokens based on elapsed time and the refill rate.
    /// Ensures a smooth flow of available quota over the time window.
    /// </summary>
    private void RefillTokens()
    {
        var now = DateTime.UtcNow;
        var elapsedSeconds = (now - _lastRefill).TotalSeconds;
        var tokensToAdd = elapsedSeconds * _refillRate;

        _tokens = Math.Min(_maxTokens, _tokens + tokensToAdd);
        _lastRefill = now;
    }
}
