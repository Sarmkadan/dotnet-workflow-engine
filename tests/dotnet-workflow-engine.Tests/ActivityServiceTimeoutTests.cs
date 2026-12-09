// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Xunit;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Verifies the timeout semantics documented on <see cref="ActivityService.ExecuteAsync"/>:
/// <see cref="Activity.TimeoutSeconds"/> is a per-attempt budget, and a timed-out attempt is terminal.
/// </summary>
public class ActivityServiceTimeoutTests
{
    /// <summary>
    /// Verifies that a timed-out attempt is not retried even when <see cref="Activity.MaxRetries"/> allows more attempts.
    /// The handler must run exactly once and the call must return after roughly one timeout window.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenAttemptTimesOut_DoesNotRetryEvenWithRetriesRemaining()
    {
        // Arrange
        var handler = new ScriptedTimeoutHandler(async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return new Dictionary<string, object?>();
        });
        var service = CreateService("timeout-terminal", handler);
        var activity = CreateActivity("timeout-terminal", timeoutSeconds: 1, maxRetries: 3, policy: RetryPolicy.FixedDelay);

        // Act
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.ExecuteAsync(activity, CreateContext());
        stopwatch.Stop();

        // Assert
        result.Status.Should().Be(ActivityStatus.Timeout);
        handler.InvocationCount.Should().Be(1);
        result.AttemptNumber.Should().Be(1);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    /// <summary>
    /// Verifies that each attempt gets a fresh timeout window. Three attempts of 400 ms each, with a 1 s timeout,
    /// together exceed the timeout, yet the activity completes. This shows that the timeout is not a total budget.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_EachAttemptGetsItsOwnTimeoutWindow_TotalTimeMayExceedTimeoutSeconds()
    {
        // Arrange
        var handler = new ScriptedTimeoutHandler(async attempt =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400));
            if (attempt < 3)
                throw new InvalidOperationException($"Transient failure on attempt {attempt}");
            return new Dictionary<string, object?> { ["attempts"] = attempt };
        });
        var service = CreateService("per-attempt-window", handler);
        var activity = CreateActivity("per-attempt-window", timeoutSeconds: 1, maxRetries: 3, policy: RetryPolicy.FixedDelay);

        // Act
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.ExecuteAsync(activity, CreateContext());
        stopwatch.Stop();

        // Assert
        result.Status.Should().Be(ActivityStatus.Completed);
        handler.InvocationCount.Should().Be(3);
        result.GetOutput("attempts").Should().Be(3);
        stopwatch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Verifies that a timeout on a later attempt is reported as <see cref="ActivityStatus.Timeout"/> and that no attempt
    /// follows it. The first attempt fails with an exception, the second times out, and the third is never started.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_TimeoutAfterFailedAttempt_IsReportedAsTimeoutAndStopsRetrying()
    {
        // Arrange
        var handler = new ScriptedTimeoutHandler(async attempt =>
        {
            if (attempt == 1)
                throw new InvalidOperationException("First attempt fails fast");

            await Task.Delay(TimeSpan.FromSeconds(5));
            return new Dictionary<string, object?>();
        });
        var service = CreateService("timeout-after-failure", handler);
        var activity = CreateActivity("timeout-after-failure", timeoutSeconds: 1, maxRetries: 3, policy: RetryPolicy.FixedDelay);

        // Act
        var result = await service.ExecuteAsync(activity, CreateContext());

        // Assert
        result.Status.Should().Be(ActivityStatus.Timeout);
        handler.InvocationCount.Should().Be(2);
        result.AttemptNumber.Should().Be(2);
    }

    private static ActivityService CreateService(string handlerType, ScriptedTimeoutHandler handler)
    {
        var service = new ActivityService(new RetryPolicyService());
        service.RegisterHandler(handlerType, handler);
        return service;
    }

    private static Activity CreateActivity(string handlerType, int timeoutSeconds, int maxRetries, RetryPolicy policy = RetryPolicy.NoRetry) =>
        new()
        {
            Id = $"activity-{handlerType}",
            Name = $"Activity {handlerType}",
            HandlerType = handlerType,
            TimeoutSeconds = timeoutSeconds,
            MaxRetries = maxRetries,
            RetryPolicy = policy
        };

    private static ExecutionContext CreateContext() =>
        new()
        {
            WorkflowInstanceId = "inst-timeout",
            CorrelationId = "corr-timeout"
        };

    /// <summary>
    /// Handler that runs a scripted delegate for each invocation and counts invocations, so tests can
    /// assert how many attempts the service started.
    /// </summary>
    private sealed class ScriptedTimeoutHandler(Func<int, Task<Dictionary<string, object?>>> script) : ActivityService.IActivityHandler
    {
        private int _invocations;

        /// <summary>Gets the number of times the handler has been invoked.</summary>
        public int InvocationCount => _invocations;

        /// <summary>
        /// Runs the scripted delegate for the current invocation.
        /// </summary>
        /// <param name="activity">The activity being executed.</param>
        /// <param name="context">The execution context.</param>
        /// <returns>The output produced by the scripted delegate.</returns>
        public Task<Dictionary<string, object?>> ExecuteAsync(Activity activity, ExecutionContext context)
        {
            var attempt = Interlocked.Increment(ref _invocations);
            return script(attempt);
        }
    }
}
