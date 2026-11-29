// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Configuration;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Moq;
using Xunit;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Verifies that <see cref="ActivityService"/> applies the circuit breaker outside its retry loop.
/// </summary>
public class ActivityServiceCircuitBreakerTests
{
    /// <summary>
    /// Verifies that one exhausted retry sequence counts as a single breaker failure, and that once the circuit opens
    /// the handler is no longer invoked.
    /// </summary>
    [Fact]
    public async Task CircuitBreaker_WrapsRetries_CountingEachExhaustedSequenceAsOneFailure()
    {
        var breaker = new CircuitBreakerService(new CircuitBreakerOptions { FailureThreshold = 2 });
        var activityService = new ActivityService(new RetryPolicyService(), breaker);

        var handler = new Mock<ActivityService.IActivityHandler>();
        handler.Setup(h => h.ExecuteAsync(It.IsAny<Activity>(), It.IsAny<ExecutionContext>()))
            .ThrowsAsync(new InvalidOperationException("dependency unavailable"));
        activityService.RegisterHandler("remoteCall", handler.Object);

        var activity = new Activity
        {
            Id = "call-remote",
            Name = "Call remote",
            HandlerType = "remoteCall",
            RetryPolicy = RetryPolicy.FixedDelay,
            MaxRetries = 2,
            TimeoutSeconds = 0
        };
        var context = new ExecutionContext { WorkflowInstanceId = "inst-cb", CorrelationId = "corr-cb" };

        var firstSequence = () => activityService.ExecuteAsync(activity, context);
        await firstSequence.Should().ThrowAsync<ActivityException>();
        handler.Verify(h => h.ExecuteAsync(It.IsAny<Activity>(), It.IsAny<ExecutionContext>()), Times.Exactly(2));
        breaker.GetState("remoteCall").Should().Be(CircuitState.Closed,
            "two attempts within one retry sequence must not trip a threshold of 2");

        var secondSequence = () => activityService.ExecuteAsync(activity, context);
        await secondSequence.Should().ThrowAsync<ActivityException>();
        breaker.GetState("remoteCall").Should().Be(CircuitState.Open);

        var rejected = () => activityService.ExecuteAsync(activity, context);
        var exception = await rejected.Should().ThrowAsync<ActivityException>();
        exception.Which.InnerException.Should().BeOfType<CircuitOpenException>();
        handler.Verify(h => h.ExecuteAsync(It.IsAny<Activity>(), It.IsAny<ExecutionContext>()), Times.Exactly(4),
            "an open circuit must reject the activity before any handler invocation");
    }
}
