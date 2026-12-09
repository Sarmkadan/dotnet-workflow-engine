// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using WorkflowExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Contains tests for the OpenTelemetry-compatible step spans and retry/error logging emitted by <see cref="ActivityService"/>.
/// </summary>
public class ActivityServiceTelemetryTests
{
    /// <summary>
    /// Verifies that every step execution creates an <see cref="System.Diagnostics.Activity"/> span that is started and
    /// stopped, and that the span carries the step id, final attempt number and outcome.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_CreatesAndStopsSpanForEachStep()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var okId = $"telemetry-ok-{suffix}";
        var retryId = $"telemetry-retry-{suffix}";
        var failId = $"telemetry-fail-{suffix}";
        var timeoutId = $"telemetry-timeout-{suffix}";
        var stepIds = new HashSet<string> { okId, retryId, failId, timeoutId };

        var started = new List<System.Diagnostics.Activity>();
        var stopped = new List<System.Diagnostics.Activity>();
        var gate = new object();

        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == ActivityService.ActivitySourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = span => { lock (gate) { if (IsStep(span, stepIds)) started.Add(span); } },
            ActivityStopped = span => { lock (gate) { if (IsStep(span, stepIds)) stopped.Add(span); } }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var service = new ActivityService(new RetryPolicyService());
        service.RegisterHandler("telemetry-ok", new DelegateHandler((_, _) =>
            Task.FromResult(new Dictionary<string, object?>())));

        var attempts = 0;
        service.RegisterHandler("telemetry-flaky", new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("transient");
            }
            return Task.FromResult(new Dictionary<string, object?>());
        }));

        service.RegisterHandler("telemetry-broken", new DelegateHandler((_, _) =>
            throw new InvalidOperationException("boom")));

        service.RegisterHandler("telemetry-slow", new DelegateHandler(async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return new Dictionary<string, object?>();
        }));

        var context = new WorkflowExecutionContext { WorkflowInstanceId = "inst-telemetry", CorrelationId = "corr-telemetry" };

        var okResult = await service.ExecuteAsync(
            CreateActivity(okId, "telemetry-ok", RetryPolicy.NoRetry, maxRetries: 0), context);

        var retryResult = await service.ExecuteAsync(
            CreateActivity(retryId, "telemetry-flaky", RetryPolicy.FixedDelay, maxRetries: 2), context);

        var failAction = () => service.ExecuteAsync(
            CreateActivity(failId, "telemetry-broken", RetryPolicy.NoRetry, maxRetries: 0), context);
        await failAction.Should().ThrowAsync<ActivityException>();

        var timeoutResult = await service.ExecuteAsync(
            CreateActivity(timeoutId, "telemetry-slow", RetryPolicy.NoRetry, maxRetries: 0, timeoutSeconds: 1), context);

        okResult.Status.Should().Be(ActivityStatus.Completed);
        retryResult.Status.Should().Be(ActivityStatus.Completed);
        timeoutResult.Status.Should().Be(ActivityStatus.Timeout);

        foreach (var stepId in stepIds)
        {
            started.Count(s => StepId(s) == stepId).Should().Be(1, $"step {stepId} should start exactly one span");
            stopped.Count(s => StepId(s) == stepId).Should().Be(1, $"step {stepId} should stop exactly one span");
        }

        Find(stopped, okId).GetTagItem(ActivityService.StepAttemptTag).Should().Be(1);
        Find(stopped, okId).GetTagItem(ActivityService.StepOutcomeTag).Should().Be("Completed");

        Find(stopped, retryId).GetTagItem(ActivityService.StepAttemptTag).Should().Be(2);
        Find(stopped, retryId).GetTagItem(ActivityService.StepOutcomeTag).Should().Be("Completed");

        Find(stopped, failId).GetTagItem(ActivityService.StepOutcomeTag).Should().Be("Failed");
        Find(stopped, failId).Status.Should().Be(System.Diagnostics.ActivityStatusCode.Error);

        Find(stopped, timeoutId).GetTagItem(ActivityService.StepOutcomeTag).Should().Be("Timeout");
        Find(stopped, timeoutId).Status.Should().Be(System.Diagnostics.ActivityStatusCode.Error);

        Find(stopped, okId).OperationName.Should().Be(ActivityService.StepSpanName);
    }

    /// <summary>
    /// Verifies that retries are logged as warnings and the final failure is logged as an error.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_LogsWarningOnRetryAndErrorOnFinalFailure()
    {
        var logger = new Mock<ILogger<ActivityService>>();
        var service = new ActivityService(new RetryPolicyService(), null, logger.Object);
        service.RegisterHandler("telemetry-always-fails", new DelegateHandler((_, _) =>
            throw new InvalidOperationException("nope")));

        var activity = CreateActivity($"telemetry-log-{Guid.NewGuid():N}", "telemetry-always-fails",
            RetryPolicy.FixedDelay, maxRetries: 2);

        var act = () => service.ExecuteAsync(activity,
            new WorkflowExecutionContext { WorkflowInstanceId = "inst-log", CorrelationId = "corr-log" });
        await act.Should().ThrowAsync<ActivityException>();

        logger.Verify(l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        logger.Verify(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    private static bool IsStep(System.Diagnostics.Activity span, ISet<string> stepIds) =>
        span.OperationName == ActivityService.StepSpanName && stepIds.Contains(StepId(span) ?? string.Empty);

    private static string? StepId(System.Diagnostics.Activity span) =>
        span.GetTagItem(ActivityService.StepIdTag) as string;

    private static System.Diagnostics.Activity Find(IEnumerable<System.Diagnostics.Activity> spans, string stepId) =>
        spans.Single(s => StepId(s) == stepId);

    private static Activity CreateActivity(
        string id,
        string handlerType,
        RetryPolicy retryPolicy,
        int maxRetries,
        int timeoutSeconds = 30)
    {
        return new Activity
        {
            Id = id,
            Name = "Telemetry Activity",
            HandlerType = handlerType,
            RetryPolicy = retryPolicy,
            MaxRetries = maxRetries,
            TimeoutSeconds = timeoutSeconds
        };
    }

    /// <summary>
    /// Handler backed by a delegate, so each test can script its own behaviour.
    /// </summary>
    private sealed class DelegateHandler : ActivityService.IActivityHandler
    {
        private readonly Func<Activity, WorkflowExecutionContext, Task<Dictionary<string, object?>>> _execute;

        public DelegateHandler(Func<Activity, WorkflowExecutionContext, Task<Dictionary<string, object?>>> execute)
        {
            _execute = execute;
        }

        public Task<Dictionary<string, object?>> ExecuteAsync(Activity activity, WorkflowExecutionContext context) =>
            _execute(activity, context);
    }
}
