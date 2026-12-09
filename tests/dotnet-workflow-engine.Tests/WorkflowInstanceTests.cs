// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using FluentAssertions;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Tests for <see cref="WorkflowInstance"/> construction and state transition guards.
/// </summary>
public class WorkflowInstanceTests
{
    /// <summary>
    /// Verifies that passing a null workflow ID to the constructor is rejected rather than
    /// silently storing a null identifier.
    /// </summary>
    [Fact]
    public void Constructor_WhenWorkflowIdIsNull_ThrowsArgumentNullException()
    {
        var act = () => new WorkflowInstance(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("workflowId");
    }

    /// <summary>
    /// Verifies that passing an empty workflow ID to the constructor is rejected.
    /// </summary>
    [Fact]
    public void Constructor_WhenWorkflowIdIsEmpty_ThrowsArgumentException()
    {
        var act = () => new WorkflowInstance(string.Empty);

        act.Should().Throw<ArgumentException>().WithParameterName("workflowId");
    }

    /// <summary>
    /// Verifies that an in-memory transition does not advance <see cref="WorkflowInstance.Version"/>.
    /// The version is owned by the repository compare-and-swap, so a loaded instance that is
    /// transitioned and then saved must still carry the version it was loaded with.
    /// </summary>
    [Fact]
    public void TransitionTo_WhenValid_DoesNotChangeVersion()
    {
        var instance = new WorkflowInstance("workflow-transition") { Version = 4 };

        instance.TransitionTo(WorkflowStatus.Active);

        instance.Status.Should().Be(WorkflowStatus.Active);
        instance.Version.Should().Be(4);
    }

    /// <summary>
    /// Verifies that an instance in a terminal state (Archived) rejects any further transition.
    /// </summary>
    [Theory]
    [InlineData(WorkflowStatus.Active)]
    [InlineData(WorkflowStatus.Suspended)]
    [InlineData(WorkflowStatus.Cancelled)]
    public void TransitionTo_FromArchived_ThrowsStatusTransitionException(WorkflowStatus target)
    {
        var instance = new WorkflowInstance("workflow-terminal") { Status = WorkflowStatus.Archived };

        var act = () => instance.TransitionTo(target);

        act.Should().Throw<WorkflowStatusTransitionException>();
        instance.Status.Should().Be(WorkflowStatus.Archived);
    }

    /// <summary>
    /// Verifies that an instance in a terminal state (Cancelled) rejects any further transition
    /// and keeps its status unchanged.
    /// </summary>
    [Theory]
    [InlineData(WorkflowStatus.Active)]
    [InlineData(WorkflowStatus.Suspended)]
    [InlineData(WorkflowStatus.Archived)]
    public void TransitionTo_FromCancelled_ThrowsStatusTransitionException(WorkflowStatus target)
    {
        var instance = new WorkflowInstance("workflow-cancelled") { Status = WorkflowStatus.Cancelled };

        var act = () => instance.TransitionTo(target);

        act.Should().Throw<WorkflowStatusTransitionException>();
        instance.Status.Should().Be(WorkflowStatus.Cancelled);
    }
}
