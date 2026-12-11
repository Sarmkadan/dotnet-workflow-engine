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
using DotNetWorkflowEngine.BackgroundJobs;
using DotNetWorkflowEngine.Data.Repositories;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Unit tests for <see cref="WorkflowJobProcessor"/>, driven through its hosted <c>ExecuteAsync</c> loop.
/// </summary>
public class WorkflowJobProcessorTests
{
    private const string WorkflowId = "job-workflow";
    private const string HandlerType = "Recorder";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Creates a processor backed by a single-activity workflow whose handler records the <c>tag</c>
    /// context variable of every instance it runs.
    /// </summary>
    /// <returns>The processor, its execution service, and the recorded tags in execution order.</returns>
    private static (WorkflowJobProcessor Processor, WorkflowExecutionService ExecutionService, ConcurrentQueue<string> Recorded) CreateProcessor()
    {
        var definitionService = new WorkflowDefinitionService();
        var auditService = new AuditService(new Mock<IAuditRepository>().Object);
        var activityService = new ActivityService(new RetryPolicyService());
        var executionService = new WorkflowExecutionService(definitionService, auditService, activityService);

        var recorded = new ConcurrentQueue<string>();
        var handler = new Mock<ActivityService.IActivityHandler>();
        handler.Setup(h => h.ExecuteAsync(It.IsAny<Activity>(), It.IsAny<ExecutionContext>()))
            .Callback<Activity, ExecutionContext>((_, context) => recorded.Enqueue(context.GetVariable("tag")?.ToString() ?? string.Empty))
            .ReturnsAsync(new Dictionary<string, object?>());
        activityService.RegisterHandler(HandlerType, handler.Object);

        definitionService.AddWorkflow(new Workflow
        {
            Id = WorkflowId,
            Name = "Job workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "record",
            Activities = new List<Activity>
            {
                new() { Id = "record", Name = "Record", Type = "Task", HandlerType = HandlerType }
            }
        });

        var services = new ServiceCollection()
            .AddSingleton(executionService)
            .BuildServiceProvider();

        var processor = new WorkflowJobProcessor(NullLogger<WorkflowJobProcessor>.Instance, services);
        return (processor, executionService, recorded);
    }

    /// <summary>
    /// Runs the processor's background loop until <paramref name="condition"/> holds or the timeout elapses,
    /// then stops it.
    /// </summary>
    /// <param name="processor">The processor to run.</param>
    /// <param name="condition">The condition to wait for.</param>
    private static async Task RunUntilAsync(WorkflowJobProcessor processor, Func<bool> condition)
    {
        await processor.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await processor.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// Tests that jobs that are due in the same tick run in priority order (high, normal, low).
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Fact]
    public async Task ProcessDueJobs_RunsHigherPriorityJobsFirst()
    {
        var (processor, _, recorded) = CreateProcessor();

        await processor.EnqueueAsync(new WorkflowJob { WorkflowId = WorkflowId, Priority = "low", InputData = new() { ["tag"] = "low" } });
        await processor.EnqueueAsync(new WorkflowJob { WorkflowId = WorkflowId, Priority = "normal", InputData = new() { ["tag"] = "normal" } });
        await processor.EnqueueAsync(new WorkflowJob { WorkflowId = WorkflowId, Priority = "high", InputData = new() { ["tag"] = "high" } });

        await RunUntilAsync(processor, () => recorded.Count == 3);

        recorded.Should().Equal("high", "normal", "low");
    }

    /// <summary>
    /// Tests that a job scheduled in the future does not block a job that is already due, even when it was enqueued first.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Fact]
    public async Task ProcessDueJobs_FutureJob_DoesNotBlockDueJob()
    {
        var (processor, executionService, recorded) = CreateProcessor();

        await processor.EnqueueAsync(new WorkflowJob
        {
            WorkflowId = WorkflowId,
            Priority = "high",
            ScheduledFor = DateTime.UtcNow.AddHours(1),
            InputData = new() { ["tag"] = "future" }
        });
        await processor.EnqueueAsync(new WorkflowJob { WorkflowId = WorkflowId, Priority = "low", InputData = new() { ["tag"] = "due" } });

        await RunUntilAsync(processor, () => recorded.Contains("due"));

        recorded.Should().Equal("due");
        executionService.GetInstancesByWorkflow(WorkflowId).Should().HaveCount(1);
        (await processor.GetPendingCountAsync()).Should().Be(1);
    }

    /// <summary>
    /// Tests that the input data of a job is copied into the context of the instance created for it.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Fact]
    public async Task ProcessDueJobs_InputData_ReachesInstanceContext()
    {
        var (processor, executionService, recorded) = CreateProcessor();

        await processor.EnqueueAsync(new WorkflowJob
        {
            WorkflowId = WorkflowId,
            InputData = new() { ["tag"] = "input", ["orderId"] = 42 }
        });

        await RunUntilAsync(processor, () => recorded.Count == 1);

        recorded.Should().Equal("input");
        var instance = executionService.GetInstancesByWorkflow(WorkflowId).Should().ContainSingle().Subject;
        instance.GetContextVariable("orderId").Should().Be(42);
    }
}
