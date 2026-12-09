// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Data.Repositories;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using FluentAssertions;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Tests for the state-related guards of <see cref="WorkflowInstanceRepository"/>: unknown IDs,
/// invalid transitions (including out of terminal states) and version conflicts on concurrent writes.
/// </summary>
public class WorkflowInstanceRepositoryStateTests
{
    /// <summary>
    /// Verifies that updating an instance ID that was never stored throws
    /// <see cref="WorkflowInstanceNotFoundException"/> and does not create the instance.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenIdUnknown_ThrowsNotFoundAndDoesNotStore()
    {
        var repository = new WorkflowInstanceRepository();
        var ghost = new WorkflowInstance("workflow-ghost") { Status = WorkflowStatus.Active };

        var act = async () => await repository.UpdateAsync(ghost);

        var exception = await act.Should().ThrowAsync<WorkflowInstanceNotFoundException>();
        exception.Which.InstanceId.Should().Be(ghost.Id);
        exception.Which.ErrorCode.Should().Be("INSTANCE_NOT_FOUND");
        (await repository.ExistsAsync(ghost.Id)).Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a status change written directly through <see cref="WorkflowInstanceRepository.UpdateAsync"/>
    /// cannot bypass the state machine and move a stored terminal instance back to an active state.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenStoredStatusTerminal_RejectsStatusChange()
    {
        var repository = new WorkflowInstanceRepository();
        var instance = new WorkflowInstance("workflow-archived");
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Active);
        await repository.UpdateAsync(loaded);

        loaded.TransitionTo(WorkflowStatus.Archived);
        await repository.UpdateAsync(loaded);

        // A stale-free writer forcing the status back to Active must be refused.
        var forged = (await repository.GetByIdAsync(instance.Id))!;
        forged.Status = WorkflowStatus.Active;

        var act = async () => await repository.UpdateAsync(forged);

        await act.Should().ThrowAsync<WorkflowStatusTransitionException>();
        (await repository.GetByIdAsync(instance.Id))!.Status.Should().Be(WorkflowStatus.Archived);
    }

    /// <summary>
    /// Verifies that re-saving a terminal instance with its unchanged status is allowed,
    /// so idempotent writes are not mistaken for invalid transitions.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenStoredStatusTerminalAndUnchanged_Succeeds()
    {
        var repository = new WorkflowInstanceRepository();
        var instance = new WorkflowInstance("workflow-cancel-idem");
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Active);
        await repository.UpdateAsync(loaded);

        loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Cancelled);
        await repository.UpdateAsync(loaded);

        var again = (await repository.GetByIdAsync(instance.Id))!;
        again.SetContextVariable("note", "post-mortem");

        var act = async () => await repository.UpdateAsync(again);

        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Verifies that an instance loaded, transitioned in memory and then saved succeeds. Previously
    /// <c>TransitionTo</c> advanced the version itself, so the compare-and-swap always failed for
    /// the instance's own write.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenLoadedAndTransitioned_SucceedsWithCas()
    {
        var repository = new WorkflowInstanceRepository();
        var instance = new WorkflowInstance("workflow-cas-transition");
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Active);

        var act = async () => await repository.UpdateAsync(loaded);

        await act.Should().NotThrowAsync();
        (await repository.GetByIdAsync(instance.Id))!.Version.Should().Be(1);
    }

    /// <summary>
    /// Verifies that two writers which both loaded the instance and both transition it conflict:
    /// the second write is rejected with <see cref="WorkflowConcurrencyException"/>, and the
    /// first writer's status is preserved.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenTwoWritersTransitionSameInstance_SecondThrowsConcurrency()
    {
        var repository = new WorkflowInstanceRepository();
        var instance = new WorkflowInstance("workflow-race");
        await repository.AddAsync(instance);

        var writerA = (await repository.GetByIdAsync(instance.Id))!;
        var writerB = (await repository.GetByIdAsync(instance.Id))!;

        writerA.TransitionTo(WorkflowStatus.Active);
        writerB.SetContextVariable("owner", "B");

        await repository.UpdateAsync(writerA);

        var act = async () => await repository.UpdateAsync(writerB);

        await act.Should().ThrowAsync<WorkflowConcurrencyException>();
        var stored = (await repository.GetByIdAsync(instance.Id))!;
        stored.Status.Should().Be(WorkflowStatus.Active);
        stored.GetContextVariable("owner").Should().BeNull();
    }
}
