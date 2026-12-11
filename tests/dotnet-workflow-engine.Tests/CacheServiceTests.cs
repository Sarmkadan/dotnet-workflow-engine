// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Caching;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Contains tests for <see cref="MemoryCacheService"/>, backed by a real <see cref="MemoryCache"/>.
/// </summary>
public class MemoryCacheServiceTests
{
    /// <summary>
    /// Clock whose time is moved explicitly by the test, so expiration can be exercised without sleeping.
    /// </summary>
    private sealed class ManualClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => UtcNow = UtcNow.Add(by);
    }

    private sealed record Widget(string Name, int Size);

    private static (MemoryCacheService Service, MemoryCache Cache, ManualClock Clock) CreateService(
        TimeSpan? defaultExpiration = null)
    {
        var clock = new ManualClock();
        var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var logger = new Mock<ILogger<MemoryCacheService>>();
        var service = new MemoryCacheService(cache, logger.Object, defaultExpiration);
        return (service, cache, clock);
    }

    /// <summary>
    /// Verifies that a value stored with SetAsync is returned unchanged by GetAsync.
    /// </summary>
    [Fact]
    public async Task SetAsync_ThenGetAsync_RoundTripsValue()
    {
        // Arrange
        var (service, cache, _) = CreateService();
        var widget = new Widget("gear", 3);

        // Act
        await service.SetAsync("widget:1", widget);
        var result = await service.GetAsync<Widget>("widget:1");

        // Assert
        result.Should().BeSameAs(widget);
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that an entry is evicted once the custom expiration has elapsed on the cache clock,
    /// and is still present before that point.
    /// </summary>
    [Fact]
    public async Task SetAsync_WithCustomExpiration_EvictsEntryAfterExpiration()
    {
        // Arrange
        var (service, cache, clock) = CreateService();
        await service.SetAsync("short", new Widget("temp", 1), TimeSpan.FromSeconds(30));

        // Act & Assert: still cached just before the TTL
        clock.Advance(TimeSpan.FromSeconds(29));
        (await service.GetAsync<Widget>("short")).Should().NotBeNull();

        // Act & Assert: evicted once the TTL has passed
        clock.Advance(TimeSpan.FromSeconds(2));
        (await service.GetAsync<Widget>("short")).Should().BeNull();
        (await service.ExistsAsync("short")).Should().BeFalse();
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that the default expiration passed to the constructor is applied when no explicit
    /// expiration is provided.
    /// </summary>
    [Fact]
    public async Task SetAsync_WithoutExpiration_UsesConstructorDefault()
    {
        // Arrange
        var (service, cache, clock) = CreateService(defaultExpiration: TimeSpan.FromMinutes(5));
        await service.SetAsync("defaulted", new Widget("d", 1));

        // Act
        clock.Advance(TimeSpan.FromMinutes(4));
        var beforeExpiry = await service.ExistsAsync("defaulted");
        clock.Advance(TimeSpan.FromMinutes(2));
        var afterExpiry = await service.ExistsAsync("defaulted");

        // Assert
        beforeExpiry.Should().BeTrue();
        afterExpiry.Should().BeFalse();
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that RemoveAsync deletes an entry and that ExistsAsync reflects the change.
    /// </summary>
    [Fact]
    public async Task RemoveAsync_DeletesEntry_AndExistsAsyncReflectsIt()
    {
        // Arrange
        var (service, cache, _) = CreateService();
        await service.SetAsync("to-remove", new Widget("x", 1));
        (await service.ExistsAsync("to-remove")).Should().BeTrue();

        // Act
        await service.RemoveAsync("to-remove");

        // Assert
        (await service.ExistsAsync("to-remove")).Should().BeFalse();
        (await service.GetAsync<Widget>("to-remove")).Should().BeNull();
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that ExistsAsync returns false for a key that was never set.
    /// </summary>
    [Fact]
    public async Task ExistsAsync_ReturnsFalse_ForUnknownKey()
    {
        // Arrange
        var (service, cache, _) = CreateService();

        // Act
        var exists = await service.ExistsAsync("never-set");

        // Assert
        exists.Should().BeFalse();
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that GetOrLoadAsync invokes the provider exactly once on a miss and serves
    /// the cached value without invoking the provider on the subsequent hit.
    /// </summary>
    [Fact]
    public async Task GetOrLoadAsync_InvokesProviderOnlyOnMiss()
    {
        // Arrange
        var (service, cache, _) = CreateService();
        var calls = 0;
        Task<Widget> Provider()
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new Widget("loaded", 7));
        }

        // Act
        var first = await service.GetOrLoadAsync("load-once", Provider);
        var second = await service.GetOrLoadAsync("load-once", Provider);

        // Assert
        calls.Should().Be(1);
        first.Name.Should().Be("loaded");
        second.Should().BeSameAs(first);
        cache.Dispose();
    }

    /// <summary>
    /// Verifies that a null provider result is not stored, so the next call invokes the provider again.
    /// </summary>
    [Fact]
    public async Task GetOrLoadAsync_NullProviderResult_IsNotCached()
    {
        // Arrange
        var (service, cache, _) = CreateService();
        var calls = 0;
        Task<Widget> Provider()
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<Widget>(null!);
        }

        // Act
        var first = await service.GetOrLoadAsync("null-result", Provider);
        var second = await service.GetOrLoadAsync("null-result", Provider);

        // Assert
        first.Should().BeNull();
        second.Should().BeNull();
        calls.Should().Be(2);
        (await service.ExistsAsync("null-result")).Should().BeFalse();
        cache.Dispose();
    }

    /// <summary>
    /// Documents the current cache-stampede behaviour: ten concurrent callers that miss on a cold key
    /// each invoke the provider, because there is no single-flight coordination. If single-flight is
    /// introduced, this assertion should be flipped to expect exactly one provider invocation.
    /// </summary>
    [Fact]
    public async Task GetOrLoadAsync_ConcurrentMiss_InvokesProviderPerCaller()
    {
        // Arrange
        var (service, cache, _) = CreateService();
        var calls = 0;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<Widget> Provider()
        {
            Interlocked.Increment(ref calls);
            // Hold the provider open long enough that every caller observes the cold key.
            await Task.Delay(200);
            return new Widget("cold", 1);
        }

        // Act
        var callers = Enumerable.Range(0, 10)
            .Select(async _ =>
            {
                await start.Task;
                return await service.GetOrLoadAsync("cold-key", Provider);
            })
            .ToArray();
        start.SetResult();
        var results = await Task.WhenAll(callers);

        // Assert
        results.Should().OnlyContain(w => w != null && w.Name == "cold");
        calls.Should().BeGreaterThan(1);
        cache.Dispose();
    }
}

/// <summary>
/// Contains tests for <see cref="DistributedCacheService"/>, backed by <see cref="MemoryDistributedCache"/>
/// and, for failure paths, by a mocked <see cref="IDistributedCache"/>.
/// </summary>
public class DistributedCacheServiceTests
{
    private sealed record Order(string Id, decimal Total, string[] Lines, DateTime PlacedUtc);

    private static DistributedCacheService CreateService(IDistributedCache cache)
    {
        var logger = new Mock<ILogger<DistributedCacheService>>();
        return new DistributedCacheService(cache, logger.Object);
    }

    private static IDistributedCache CreateMemoryDistributedCache() =>
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

    /// <summary>
    /// Verifies that a complex object survives a JSON serialize/deserialize round-trip through the cache.
    /// </summary>
    [Fact]
    public async Task SetAsync_ThenGetAsync_RoundTripsComplexObjectAsJson()
    {
        // Arrange
        var service = CreateService(CreateMemoryDistributedCache());
        var order = new Order("ord-42", 199.95m, new[] { "bolt", "nut" }, new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc));

        // Act
        await service.SetAsync("order:42", order);
        var result = await service.GetAsync<Order>("order:42");

        // Assert
        result.Should().NotBeNull();
        result.Should().BeEquivalentTo(order);
    }

    /// <summary>
    /// Verifies that GetAsync returns null, rather than throwing, when the stored bytes are not valid JSON.
    /// </summary>
    [Fact]
    public async Task GetAsync_InvalidJsonBytes_ReturnsNullWithoutThrowing()
    {
        // Arrange
        var distributed = CreateMemoryDistributedCache();
        await distributed.SetAsync("corrupt", Encoding.UTF8.GetBytes("{not valid json"));
        var service = CreateService(distributed);

        // Act
        var act = async () => await service.GetAsync<Order>("corrupt");

        // Assert
        await act.Should().NotThrowAsync();
        (await service.GetAsync<Order>("corrupt")).Should().BeNull();
    }

    /// <summary>
    /// Verifies that SetAsync swallows exceptions thrown by the underlying distributed cache
    /// instead of propagating them to the caller.
    /// </summary>
    [Fact]
    public async Task SetAsync_WhenUnderlyingCacheThrows_SwallowsException()
    {
        // Arrange
        var distributed = new Mock<IDistributedCache>();
        distributed
            .Setup(c => c.SetAsync(
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<DistributedCacheEntryOptions>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("backend unavailable"));
        var service = CreateService(distributed.Object);

        // Act
        var act = async () => await service.SetAsync("any-key", new Order("x", 1m, Array.Empty<string>(), DateTime.UtcNow));

        // Assert
        await act.Should().NotThrowAsync();
        distributed.Verify(
            c => c.SetAsync(
                "any-key",
                It.IsAny<byte[]>(),
                It.IsAny<DistributedCacheEntryOptions>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
