// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Events;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Contains tests for <see cref="EventBus"/> covering type-exact dispatch, error isolation,
/// unsubscription, snapshot semantics during publish, and concurrent subscription.
/// </summary>
public class EventBusTests
{
    private static EventBus CreateEventBus()
    {
        var loggerMock = new Mock<ILogger<EventBus>>();
        return new EventBus(loggerMock.Object);
    }

    /// <summary>
    /// Verifies that publishing an event calls every subscriber of that exact event type
    /// and does not call subscribers of other event types.
    /// </summary>
    [Fact]
    public async Task PublishAsync_CallsAllSubscribersOfExactType_AndNoOthers()
    {
        // Arrange
        var eventBus = CreateEventBus();
        var startedCalls = 0;
        var otherStartedCalls = 0;
        var completedCalls = 0;

        eventBus.Subscribe<WorkflowStartedEvent>(_ => { Interlocked.Increment(ref startedCalls); return Task.CompletedTask; });
        eventBus.Subscribe<WorkflowStartedEvent>(_ => { Interlocked.Increment(ref otherStartedCalls); return Task.CompletedTask; });
        eventBus.Subscribe<WorkflowCompletedEvent>(_ => { Interlocked.Increment(ref completedCalls); return Task.CompletedTask; });

        // Act
        await eventBus.PublishAsync(new WorkflowStartedEvent { WorkflowId = "wf", InstanceId = "inst-1" });

        // Assert
        startedCalls.Should().Be(1);
        otherStartedCalls.Should().Be(1);
        completedCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies that an exception thrown by one handler does not stop the other handlers,
    /// and that PublishAsync completes without throwing.
    /// </summary>
    [Fact]
    public async Task PublishAsync_HandlerThrows_OtherHandlersStillRunAndPublishDoesNotThrow()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<EventBus>>();
        var eventBus = new EventBus(loggerMock.Object);
        var calls = new ConcurrentBag<string>();

        eventBus.Subscribe<WorkflowFailedEvent>(_ => { calls.Add("first"); return Task.CompletedTask; });
        eventBus.Subscribe<WorkflowFailedEvent>(async _ =>
        {
            await Task.Yield();
            calls.Add("throwing-async");
            throw new InvalidOperationException("boom-async");
        });
        eventBus.Subscribe<WorkflowFailedEvent>(_ => { calls.Add("throwing-sync"); throw new InvalidOperationException("boom-sync"); });
        eventBus.Subscribe<WorkflowFailedEvent>(_ => { calls.Add("last"); return Task.CompletedTask; });

        // Act
        Func<Task> publish = () => eventBus.PublishAsync(new WorkflowFailedEvent { ErrorMessage = "failure" });

        // Assert
        await publish.Should().NotThrowAsync();
        calls.Should().HaveCount(4);
        calls.Should().Contain(new[] { "first", "throwing-async", "throwing-sync", "last" });
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Exactly(2));
    }

    /// <summary>
    /// Verifies that unsubscribing a handler removes only that handler and leaves the others in place.
    /// </summary>
    [Fact]
    public async Task Unsubscribe_RemovesOnlyGivenHandler()
    {
        // Arrange
        var eventBus = CreateEventBus();
        var removedCalls = 0;
        var keptCalls = 0;

        Task Removed(WorkflowStartedEvent _) { Interlocked.Increment(ref removedCalls); return Task.CompletedTask; }
        Task Kept(WorkflowStartedEvent _) { Interlocked.Increment(ref keptCalls); return Task.CompletedTask; }

        eventBus.Subscribe<WorkflowStartedEvent>(Removed);
        eventBus.Subscribe<WorkflowStartedEvent>(Kept);

        // Act
        eventBus.Unsubscribe<WorkflowStartedEvent>(Removed);
        await eventBus.PublishAsync(new WorkflowStartedEvent());

        // Assert
        removedCalls.Should().Be(0);
        keptCalls.Should().Be(1);
    }

    /// <summary>
    /// Verifies that a handler subscribed during a publish is not invoked by that publish
    /// (the subscriber list is snapshotted) and is invoked by the next publish.
    /// </summary>
    [Fact]
    public async Task PublishAsync_HandlerSubscribesDuringPublish_NoCollectionModifiedAndSnapshotHolds()
    {
        // Arrange
        var eventBus = CreateEventBus();
        var lateCalls = 0;
        var subscribedDuringPublish = false;

        Task Late(WorkflowStartedEvent _) { Interlocked.Increment(ref lateCalls); return Task.CompletedTask; }

        eventBus.Subscribe<WorkflowStartedEvent>(_ =>
        {
            if (!subscribedDuringPublish)
            {
                subscribedDuringPublish = true;
                eventBus.Subscribe<WorkflowStartedEvent>(Late);
            }

            return Task.CompletedTask;
        });

        // Act
        Func<Task> firstPublish = () => eventBus.PublishAsync(new WorkflowStartedEvent());
        await firstPublish.Should().NotThrowAsync();
        lateCalls.Should().Be(0);

        await eventBus.PublishAsync(new WorkflowStartedEvent());

        // Assert
        lateCalls.Should().Be(1);
    }

    /// <summary>
    /// Verifies that a handler unsubscribed during a publish is still invoked by that publish
    /// (the subscriber list is snapshotted), is not invoked by the next publish, and no
    /// "collection modified" exception is raised.
    /// </summary>
    [Fact]
    public async Task PublishAsync_HandlerUnsubscribesDuringPublish_NoCollectionModifiedAndSnapshotHolds()
    {
        // Arrange
        var eventBus = CreateEventBus();
        var victimCalls = 0;

        Task Victim(WorkflowStartedEvent _) { Interlocked.Increment(ref victimCalls); return Task.CompletedTask; }

        eventBus.Subscribe<WorkflowStartedEvent>(_ =>
        {
            eventBus.Unsubscribe<WorkflowStartedEvent>(Victim);
            return Task.CompletedTask;
        });
        eventBus.Subscribe<WorkflowStartedEvent>(Victim);

        // Act
        Func<Task> firstPublish = () => eventBus.PublishAsync(new WorkflowStartedEvent());
        await firstPublish.Should().NotThrowAsync();

        // Assert
        victimCalls.Should().Be(1);

        await eventBus.PublishAsync(new WorkflowStartedEvent());
        victimCalls.Should().Be(1);
    }

    /// <summary>
    /// Verifies that handlers subscribed concurrently from 20 threads while events are being
    /// published are all retained: none is lost, and the next publish reaches all 20.
    /// </summary>
    [Fact]
    public async Task Subscribe_ConcurrentFromManyThreadsWhilePublishing_LosesNoHandler()
    {
        // Arrange
        const int threadCount = 20;
        var eventBus = CreateEventBus();
        var handlerCalls = new ConcurrentDictionary<int, int>();
        using var start = new ManualResetEventSlim(false);

        var subscribers = Enumerable.Range(0, threadCount)
            .Select(index => Task.Run(() =>
            {
                start.Wait();
                eventBus.Subscribe<WorkflowStartedEvent>(_ =>
                {
                    handlerCalls.AddOrUpdate(index, 1, (_, count) => count + 1);
                    return Task.CompletedTask;
                });
            }))
            .ToArray();

        var publisher = Task.Run(async () =>
        {
            start.Wait();
            for (var i = 0; i < 50; i++)
            {
                await eventBus.PublishAsync(new WorkflowStartedEvent());
            }
        });

        // Act
        start.Set();
        await Task.WhenAll(subscribers);
        await publisher;

        handlerCalls.Clear();
        await eventBus.PublishAsync(new WorkflowStartedEvent());

        // Assert
        handlerCalls.Keys.Should().HaveCount(threadCount);
        handlerCalls.Values.Should().OnlyContain(count => count == 1);
    }

    /// <summary>
    /// Verifies that publishing an event with no subscribers completes successfully without throwing.
    /// </summary>
    [Fact]
    public async Task PublishAsync_NoSubscribers_IsNoOp()
    {
        // Arrange
        var eventBus = CreateEventBus();

        // Act
        Func<Task> publish = () => eventBus.PublishAsync(new WorkflowStartedEvent());

        // Assert
        await publish.Should().NotThrowAsync();
    }
}
