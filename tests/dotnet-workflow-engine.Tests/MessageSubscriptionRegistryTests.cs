// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===================================================================

using System.Collections.Concurrent;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

public class MessageSubscriptionRegistryTests
{
    [Fact]
    public void RegisterSubscription_ThenGetWaitingInstances_ReturnsRegisteredInstance()
    {
        var registry = new MessageSubscriptionRegistry();

        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-1");
    }

    [Fact]
    public void GetWaitingInstances_WithUnknownMessageName_ReturnsEmpty()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        registry.GetWaitingInstances("corr-1", "PaymentProcessed").Should().BeEmpty();
    }

    [Fact]
    public void GetWaitingInstances_WithUnknownCorrelationKey_ReturnsEmpty()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        registry.GetWaitingInstances("corr-2", "OrderApproved").Should().BeEmpty();
    }

    [Fact]
    public void GetWaitingInstances_WithNothingRegistered_ReturnsEmpty()
    {
        var registry = new MessageSubscriptionRegistry();

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().BeEmpty();
    }

    [Fact]
    public void GetWaitingInstances_KeysAreCaseSensitive()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("Corr-1", "OrderApproved", "wf-1");

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().BeEmpty();
        registry.GetWaitingInstances("Corr-1", "orderapproved").Should().BeEmpty();
        registry.GetWaitingInstances("Corr-1", "OrderApproved").Should().Equal("wf-1");
    }

    [Fact]
    public void RegisterSubscription_SameCorrelationKeyAndMessageNameTwice_KeepsOnlyLatestInstance()
    {
        var registry = new MessageSubscriptionRegistry();

        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-2");

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-2");
    }

    [Fact]
    public void RegisterSubscription_SameKeyTwice_ReplacedInstanceCannotUnregisterCurrentOne()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-2");

        var removed = registry.UnregisterSubscription("corr-1", "OrderApproved", "wf-1");

        removed.Should().BeFalse();
        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-2");
    }

    [Fact]
    public void RegisterSubscription_SameCorrelationKeyDifferentMessageNames_TracksBoth()
    {
        var registry = new MessageSubscriptionRegistry();

        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");
        registry.RegisterSubscription("corr-1", "PaymentProcessed", "wf-2");

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-1");
        registry.GetWaitingInstances("corr-1", "PaymentProcessed").Should().Equal("wf-2");
    }

    [Fact]
    public void UnregisterSubscription_WithMatchingInstance_RemovesSubscription()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        var removed = registry.UnregisterSubscription("corr-1", "OrderApproved", "wf-1");

        removed.Should().BeTrue();
        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().BeEmpty();
    }

    [Fact]
    public void UnregisterSubscription_WhenNothingRegistered_ReturnsFalse()
    {
        var registry = new MessageSubscriptionRegistry();

        registry.UnregisterSubscription("corr-1", "OrderApproved", "wf-1").Should().BeFalse();
    }

    [Fact]
    public void UnregisterSubscription_WithDifferentMessageName_ReturnsFalseAndKeepsSubscription()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        var removed = registry.UnregisterSubscription("corr-1", "PaymentProcessed", "wf-1");

        removed.Should().BeFalse();
        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-1");
    }

    [Fact]
    public void UnregisterSubscription_WithDifferentInstanceId_ReturnsFalseAndKeepsOtherInstanceSubscription()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        var removed = registry.UnregisterSubscription("corr-1", "OrderApproved", "wf-other");

        removed.Should().BeFalse();
        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-1");
    }

    [Fact]
    public void UnregisterSubscription_IsCaseSensitive()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");

        registry.UnregisterSubscription("CORR-1", "OrderApproved", "wf-1").Should().BeFalse();
        registry.UnregisterSubscription("corr-1", "orderapproved", "wf-1").Should().BeFalse();
        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().Equal("wf-1");
    }

    [Fact]
    public void ClearInstanceSubscriptions_RemovesOnlyThatInstancesSubscriptions()
    {
        var registry = new MessageSubscriptionRegistry();
        registry.RegisterSubscription("corr-1", "OrderApproved", "wf-1");
        registry.RegisterSubscription("corr-2", "PaymentProcessed", "wf-1");
        registry.RegisterSubscription("corr-1", "ShipmentSent", "wf-2");

        registry.ClearInstanceSubscriptions("wf-1");

        registry.GetWaitingInstances("corr-1", "OrderApproved").Should().BeEmpty();
        registry.GetWaitingInstances("corr-2", "PaymentProcessed").Should().BeEmpty();
        registry.GetWaitingInstances("corr-1", "ShipmentSent").Should().Equal("wf-2");
    }

    [Theory]
    [InlineData("", "OrderApproved", "wf-1")]
    [InlineData("corr-1", "", "wf-1")]
    [InlineData("corr-1", "OrderApproved", "")]
    public void RegisterSubscription_WithEmptyArgument_ThrowsArgumentException(string correlationKey, string messageName, string instanceId)
    {
        var registry = new MessageSubscriptionRegistry();

        var act = () => registry.RegisterSubscription(correlationKey, messageName, instanceId);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task RegisterAndLookup_FromManyThreads_AllSubscriptionsAreVisible()
    {
        const int threadCount = 32;
        const int subscriptionsPerThread = 200;
        var registry = new MessageSubscriptionRegistry();
        var failures = new ConcurrentBag<string>();

        var tasks = Enumerable.Range(0, threadCount).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < subscriptionsPerThread; i++)
            {
                var key = $"corr-{t}-{i}";
                var instanceId = $"wf-{t}-{i}";
                registry.RegisterSubscription(key, "OrderApproved", instanceId);

                var waiting = registry.GetWaitingInstances(key, "OrderApproved").ToList();
                if (waiting.Count != 1 || waiting[0] != instanceId)
                {
                    failures.Add(key);
                }
            }
        }));

        await Task.WhenAll(tasks);

        failures.Should().BeEmpty();
        for (var t = 0; t < threadCount; t++)
        {
            for (var i = 0; i < subscriptionsPerThread; i++)
            {
                registry.GetWaitingInstances($"corr-{t}-{i}", "OrderApproved").Should().Equal($"wf-{t}-{i}");
            }
        }
    }

    [Fact]
    public async Task RegisterAndUnregister_FromManyThreadsOnSameKey_LeavesConsistentState()
    {
        const int threadCount = 32;
        const int iterations = 200;
        var registry = new MessageSubscriptionRegistry();

        var tasks = Enumerable.Range(0, threadCount).Select(t => Task.Run(() =>
        {
            var instanceId = $"wf-{t}";
            for (var i = 0; i < iterations; i++)
            {
                registry.RegisterSubscription("corr-shared", "OrderApproved", instanceId);
                registry.UnregisterSubscription("corr-shared", "OrderApproved", instanceId);
            }
        }));

        await Task.WhenAll(tasks);

        // Every register is followed by its own unregister, so nothing may remain.
        registry.GetWaitingInstances("corr-shared", "OrderApproved").Should().BeEmpty();
    }
}
