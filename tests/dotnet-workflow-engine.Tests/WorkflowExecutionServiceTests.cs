using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using DotNetWorkflowEngine.Data.Repositories;
using FluentAssertions;
using Moq;
using Xunit;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Unit tests for <see cref="WorkflowExecutionService"/>.
/// </summary>
public class WorkflowExecutionServiceTests
{
    private readonly WorkflowExecutionService _executionService;
    private readonly WorkflowDefinitionService _definitionService;
    private readonly Mock<IAuditRepository> _mockAuditRepository;
    private readonly AuditService _auditService;
    private readonly ActivityService _activityService;

    /// <summary>
    /// Initializes services and mocks for testing.
    /// </summary>
    public WorkflowExecutionServiceTests()
    {
        _definitionService = new WorkflowDefinitionService();
        _mockAuditRepository = new Mock<IAuditRepository>();
        _auditService = new AuditService(_mockAuditRepository.Object);
        
        // ActivityService depends on RetryPolicyService, which depends on nothing.
        // Assuming ActivityService can be instantiated simply.
        _activityService = new ActivityService(new RetryPolicyService());

        _executionService = new WorkflowExecutionService(_definitionService, _auditService, _activityService);
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.CreateInstance(string)"/> creates an instance when the workflow is active.
    /// </summary>
    /// <returns>void</returns>
    [Fact]
    public void CreateInstance_ShouldCreateInstance_WhenWorkflowIsActive()
    {
        // Arrange
        var workflowId = "workflow1";
        var workflow = new Workflow { Id = workflowId, Name = "Workflow", Status = WorkflowStatus.Active };
        _definitionService.AddWorkflow(workflow);

        // Act
        var instance = _executionService.CreateInstance(workflowId);

        // Assert
        instance.Should().NotBeNull();
        instance.WorkflowId.Should().Be(workflowId);
        instance.Status.Should().Be(WorkflowStatus.Draft);
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.CreateInstance(string)"/> throws a <see cref="WorkflowException"/> when the workflow is not found.
    /// </summary>
    /// <returns>void</returns>
    [Fact]
    public void CreateInstance_ShouldThrowWorkflowException_WhenWorkflowNotFound()
    {
        // Arrange
        var workflowId = "nonExistent";

        // Act
        Action act = () => _executionService.CreateInstance(workflowId);

        // Assert
        act.Should().Throw<WorkflowException>()
           .WithMessage($"Workflow '{workflowId}' not found");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.CreateInstance(string)"/> throws a <see cref="StateException"/> when the workflow is not active.
    /// </summary>
    /// <returns>void</returns>
    [Fact]
    public void CreateInstance_ShouldThrowStateException_WhenWorkflowIsNotActive()
    {
        // Arrange
        var workflowId = "inactiveWorkflow";
        var workflow = new Workflow { Id = workflowId, Name = "Workflow", Status = WorkflowStatus.Archived };
        _definitionService.AddWorkflow(workflow);

        // Act
        Action act = () => _executionService.CreateInstance(workflowId);

        // Assert
        act.Should().Throw<StateException>()
           .WithMessage("Workflow is not active");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.StartAsync(string)"/> throws a <see cref="WorkflowException"/> when the instance is not found.
    /// </summary>
    /// <returns>void</returns>
    [Fact]
    public async Task StartAsync_ShouldThrowWorkflowException_WhenInstanceNotFound()
    {
        // Act
        Func<Task> act = async () => await _executionService.StartAsync("nonExistent");

        // Assert
        await act.Should().ThrowAsync<WorkflowException>()
           .WithMessage("Instance 'nonExistent' not found");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.GetInstance(string)"/> returns the instance when it exists.
    /// </summary>
    /// <returns>void</returns>
    [Fact]
    public void GetInstance_ShouldReturnInstance_WhenExists()
    {
        // Arrange
        var workflowId = "workflow1";
        var workflow = new Workflow { Id = workflowId, Name = "Workflow", Status = WorkflowStatus.Active };
        _definitionService.AddWorkflow(workflow);
        var instance = _executionService.CreateInstance(workflowId);

        // Act
        var result = _executionService.GetInstance(instance.Id);

        // Assert
        result.Should().NotBeNull();
        result.Id.Should().Be(instance.Id);
    }

    /// <summary>
    /// Registers a Start -> MessageCatchEvent -> End workflow, starts an instance and returns it suspended on the catch event.
    /// </summary>
    /// <returns>The started instance, waiting for the 'PaymentConfirmed' message.</returns>
    private async Task<WorkflowInstance> StartInstanceWaitingForMessageAsync()
    {
        var workflow = new Workflow
        {
            Id = "message-wf",
            Name = "Message workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "start",
            Activities = new List<Activity>
            {
                new() { Id = "start", Name = "Start", Type = "Event" },
                new()
                {
                    Id = "wait",
                    Name = "Wait for payment",
                    Type = "MessageCatchEvent",
                    MessageName = "PaymentConfirmed",
                    CorrelationProperty = "orderId"
                },
                new() { Id = "end", Name = "End", Type = "Event" }
            },
            Transitions = new List<Transition>
            {
                new() { Id = "t1", FromActivityId = "start", ToActivityId = "wait" },
                new() { Id = "t2", FromActivityId = "wait", ToActivityId = "end" }
            }
        };
        _definitionService.AddWorkflow(workflow);

        var instance = _executionService.CreateInstance(workflow.Id);
        instance.SetContextVariable("orderId", "order-42");
        await _executionService.StartAsync(instance.Id);

        instance.Status.Should().Be(WorkflowStatus.WaitingForMessage);
        return instance;
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.ResumeFromMessageAsync"/> moves a workflow past its MessageCatchEvent
    /// and runs the activities that follow it, instead of suspending on the catch event again.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ResumeFromMessageAsync_ShouldContinuePastMessageCatchEvent()
    {
        // Arrange
        var instance = await StartInstanceWaitingForMessageAsync();

        // Act
        await _executionService.ResumeFromMessageAsync(
            instance.Id, "PaymentConfirmed", "order-42", new Dictionary<string, object?>());

        // Assert
        instance.Status.Should().NotBe(WorkflowStatus.WaitingForMessage);
        instance.ExecutedActivities.Should().Contain("wait");
        instance.ExecutedActivities.Should().Contain("end");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.ResumeFromMessageAsync"/> writes the message payload into the
    /// instance context as <c>MessagePayload.*</c> variables.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ResumeFromMessageAsync_ShouldExposePayloadInInstanceContext()
    {
        // Arrange
        var instance = await StartInstanceWaitingForMessageAsync();
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = 125,
            ["currency"] = "EUR"
        };

        // Act
        await _executionService.ResumeFromMessageAsync(instance.Id, "PaymentConfirmed", "order-42", payload);

        // Assert
        instance.GetContextVariable("MessagePayload.amount").Should().Be(125);
        instance.GetContextVariable("MessagePayload.currency").Should().Be("EUR");
    }

    /// <summary>
    /// Registers a gate workflow whose approved branch is conditional on <c>${approved} == true</c>
    /// and whose rejected branch is the default transition.
    /// </summary>
    /// <param name="workflowId">The ID of the workflow to register.</param>
    private void RegisterApprovalWorkflow(string workflowId)
    {
        var workflow = new Workflow
        {
            Id = workflowId,
            Name = "Approval workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "gate",
            Activities = new List<Activity>
            {
                new() { Id = "gate", Name = "Gate", Type = "Event" },
                new() { Id = "approved", Name = "Approved", Type = "Event" },
                new() { Id = "rejected", Name = "Rejected", Type = "Event" }
            },
            Transitions = new List<Transition>
            {
                new() { Id = "t-approved", FromActivityId = "gate", ToActivityId = "approved", ConditionExpression = "${approved} == true" },
                new() { Id = "t-rejected", FromActivityId = "gate", ToActivityId = "rejected", IsDefault = true }
            }
        };
        _definitionService.AddWorkflow(workflow);
    }

    /// <summary>
    /// Creates an instance positioned on <paramref name="currentActivityId"/> and pauses it.
    /// </summary>
    /// <param name="workflowId">The ID of the workflow to instantiate.</param>
    /// <param name="currentActivityId">The activity the paused instance is positioned on.</param>
    /// <returns>The suspended instance.</returns>
    private async Task<WorkflowInstance> CreatePausedInstanceAsync(string workflowId, string currentActivityId)
    {
        var instance = _executionService.CreateInstance(workflowId);
        instance.Start();
        instance.CurrentActivityId = currentActivityId;
        await _executionService.PauseInstance(instance.Id, "test suspension");
        return instance;
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.ResumeInstanceAsync"/> ignores a conditional transition whose
    /// expression is false and follows only the default transition.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ResumeInstanceAsync_ShouldTakeOnlyDefaultBranch_WhenConditionIsFalse()
    {
        // Arrange
        RegisterApprovalWorkflow("approval-false");
        var instance = await CreatePausedInstanceAsync("approval-false", "gate");
        instance.SetContextVariable("approved", false);

        // Act
        await _executionService.ResumeInstanceAsync(instance.Id);

        // Assert
        instance.ExecutedActivities.Should().Contain("rejected");
        instance.ExecutedActivities.Should().NotContain("approved");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.ResumeInstanceAsync"/> moves a suspended instance back to
    /// Active, clears its error message, follows the conditional branch whose expression is true and, because that
    /// branch is the last step, completes the instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ResumeInstanceAsync_ShouldReturnToActive_AndFollowTrueCondition()
    {
        // Arrange
        RegisterApprovalWorkflow("approval-true");
        var instance = await CreatePausedInstanceAsync("approval-true", "gate");
        instance.Status.Should().Be(WorkflowStatus.Suspended);
        // The evaluator compares ToString() output, so a boolean true ("True") never equals the literal true; use the string form.
        instance.SetContextVariable("approved", "true");

        // Act
        await _executionService.ResumeInstanceAsync(instance.Id);

        // Assert
        instance.Status.Should().Be(WorkflowStatus.Archived);
        instance.ErrorMessage.Should().BeNull();
        instance.ExecutedActivities.Should().Contain("approved");
        instance.ExecutedActivities.Should().NotContain("rejected");
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.ResumeInstanceAsync"/> throws a <see cref="StateException"/>
    /// for a cancelled instance and executes no activities.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ResumeInstanceAsync_ShouldThrowStateException_WhenInstanceIsCancelled()
    {
        // Arrange
        RegisterApprovalWorkflow("approval-cancelled");
        var instance = _executionService.CreateInstance("approval-cancelled");
        instance.Start();
        instance.CurrentActivityId = "gate";
        _executionService.CancelInstance(instance.Id, "test cancellation");

        // Act
        Func<Task> act = () => _executionService.ResumeInstanceAsync(instance.Id);

        // Assert
        await act.Should().ThrowAsync<StateException>();
        instance.Status.Should().Be(WorkflowStatus.Cancelled);
        instance.ExecutedActivities.Should().BeEmpty();
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.StartAsync(string)"/> completes a linear workflow once its last
    /// activity has run, so the instance is archived without an error and counted as completed.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task StartAsync_ShouldCompleteInstance_WhenLinearWorkflowFinishes()
    {
        // Arrange
        var workflow = new Workflow
        {
            Id = "linear-wf",
            Name = "Linear workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "first",
            Activities = new List<Activity>
            {
                new() { Id = "first", Name = "First", Type = "Event" },
                new() { Id = "second", Name = "Second", Type = "Event" },
                new() { Id = "third", Name = "Third", Type = "Event" }
            },
            Transitions = new List<Transition>
            {
                new() { Id = "t1", FromActivityId = "first", ToActivityId = "second" },
                new() { Id = "t2", FromActivityId = "second", ToActivityId = "third" }
            }
        };
        _definitionService.AddWorkflow(workflow);
        var instance = _executionService.CreateInstance(workflow.Id);

        // Act
        await _executionService.StartAsync(instance.Id);

        // Assert
        instance.Status.Should().Be(WorkflowStatus.Archived);
        instance.ErrorMessage.Should().BeNull();
        instance.CompletedAt.Should().NotBeNull();
        instance.ExecutedActivities.Should().Equal("first", "second", "third");
        _executionService.GetStatistics().Completed.Should().Be(1);
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.StartAsync(string)"/> leaves an instance waiting on a
    /// MessageCatchEvent in WaitingForMessage and does not count it as completed.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task StartAsync_ShouldKeepInstanceWaitingForMessage_WhenCatchEventIsReached()
    {
        // Arrange & Act
        var instance = await StartInstanceWaitingForMessageAsync();

        // Assert
        instance.Status.Should().Be(WorkflowStatus.WaitingForMessage);
        instance.CompletedAt.Should().BeNull();
        _executionService.GetStatistics().Completed.Should().Be(0);
    }

    /// <summary>
    /// Tests that <see cref="WorkflowExecutionService.StartAsync(string)"/> suspends an instance whose activity fails,
    /// records the error message, rethrows the failure and does not complete the instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task StartAsync_ShouldSuspendInstanceWithError_WhenActivityFails()
    {
        // Arrange
        _activityService.RegisterHandler("failing", new FailingHandler());
        var workflow = new Workflow
        {
            Id = "failing-wf",
            Name = "Failing workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "boom",
            Activities = new List<Activity>
            {
                new() { Id = "boom", Name = "Boom", Type = "Task", HandlerType = "failing" }
            }
        };
        _definitionService.AddWorkflow(workflow);
        var instance = _executionService.CreateInstance(workflow.Id);

        // Act
        Func<Task> act = () => _executionService.StartAsync(instance.Id);

        // Assert
        await act.Should().ThrowAsync<ActivityException>();
        instance.Status.Should().Be(WorkflowStatus.Suspended);
        instance.ErrorMessage.Should().NotBeNullOrEmpty();
        instance.CompletedAt.Should().BeNull();
        _executionService.GetStatistics().Completed.Should().Be(0);
    }

    /// <summary>
    /// Handler that always throws, used to simulate a failing activity.
    /// </summary>
    private sealed class FailingHandler : ActivityService.IActivityHandler
    {
        public Task<Dictionary<string, object?>> ExecuteAsync(Activity activity, DotNetWorkflowEngine.Models.ExecutionContext context)
        {
            throw new InvalidOperationException("Simulated activity failure");
        }
    }

    /// <summary>
    /// Stress test: a Fork with 8 concurrent branches, each setting 50 distinct variables, is run 20 times.
    /// No run may throw, and every variable must be present on the instance at the end.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task ForkBranches_ShouldKeepAllVariables_WhenRunConcurrently()
    {
        // Arrange
        const int branchCount = 8;
        const int variablesPerBranch = 50;
        const int runCount = 20;

        var activityService = new ActivityService(new RetryPolicyService());
        activityService.RegisterHandler("fork-branch", new VariableWritingHandler(variablesPerBranch));
        var executionService = new WorkflowExecutionService(_definitionService, _auditService, activityService);

        var branches = Enumerable.Range(0, branchCount)
            .Select(i => new Activity { Id = $"branch-{i}", Name = $"Branch {i}", Type = "Task", HandlerType = "fork-branch" })
            .ToList();
        var workflow = new Workflow
        {
            Id = "fork-stress",
            Name = "Fork stress workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = "start",
            Activities = new List<Activity>
            {
                new() { Id = "start", Name = "Start", Type = "Event" },
                new() { Id = "fork", Name = "Fork", Type = "ParallelGateway", ExecutionMode = ExecutionMode.Fork }
            }.Concat(branches).ToList(),
            Transitions = new List<Transition> { new() { Id = "t-start", FromActivityId = "start", ToActivityId = "fork" } }
                .Concat(branches.Select(b => new Transition { Id = $"t-{b.Id}", FromActivityId = "fork", ToActivityId = b.Id }))
                .ToList()
        };
        _definitionService.AddWorkflow(workflow);

        // Act
        var instances = new List<WorkflowInstance>();
        for (var run = 0; run < runCount; run++)
        {
            var instance = executionService.CreateInstance(workflow.Id);
            await executionService.StartAsync(instance.Id);
            instances.Add(instance);
        }

        // Assert
        foreach (var instance in instances)
        {
            instance.ErrorMessage.Should().BeNull();
            instance.Status.Should().NotBe(WorkflowStatus.Suspended);
            for (var b = 0; b < branchCount; b++)
            {
                for (var v = 0; v < variablesPerBranch; v++)
                {
                    instance.GetContextVariable($"branch-{b}.var{v}").Should().Be(v);
                }
            }
            instance.Context.Count.Should().Be(branchCount * variablesPerBranch);
        }
    }

    /// <summary>
    /// Handler that yields before writing so that parallel Fork branches interleave on the instance context.
    /// Each invocation sets <c>{activityId}.var{n}</c> for n in [0, count).
    /// </summary>
    private sealed class VariableWritingHandler : ActivityService.IActivityHandler
    {
        private readonly int _count;

        public VariableWritingHandler(int count)
        {
            _count = count;
        }

        public async Task<Dictionary<string, object?>> ExecuteAsync(Activity activity, DotNetWorkflowEngine.Models.ExecutionContext context)
        {
            await Task.Yield();
            for (var v = 0; v < _count; v++)
            {
                context.SetVariable($"{activity.Id}.var{v}", v);
            }
            return new Dictionary<string, object?>();
        }
    }
}
