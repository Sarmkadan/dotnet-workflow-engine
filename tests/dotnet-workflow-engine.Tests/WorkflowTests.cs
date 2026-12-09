// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Contains unit tests for the structural invariant guards on <see cref="Workflow"/>
/// (<see cref="Workflow.EnsureDefinitionInvariants"/>), and their enforcement through
/// <see cref="Workflow.Publish"/> and <see cref="WorkflowDefinitionService.AddWorkflow"/>.
/// </summary>
public class WorkflowTests
{
    /// <summary>Builds a minimal valid linear workflow: start -> middle -> end.</summary>
    private static Workflow CreateLinearWorkflow(string id = "wf-1") => new()
    {
        Id = id,
        Name = "Linear",
        StartActivityId = "start",
        EndActivityId = "end",
        Activities = new List<Activity>
        {
            new() { Id = "start", Name = "Start" },
            new() { Id = "middle", Name = "Middle" },
            new() { Id = "end", Name = "End" }
        },
        Transitions = new List<Transition>
        {
            new() { Id = "t1", FromActivityId = "start", ToActivityId = "middle" },
            new() { Id = "t2", FromActivityId = "middle", ToActivityId = "end" }
        }
    };

    #region Valid definitions

    [Fact]
    public void EnsureDefinitionInvariants_LinearWorkflow_DoesNotThrow()
    {
        var workflow = CreateLinearWorkflow();

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureDefinitionInvariants_EmptyDraft_DoesNotThrow()
    {
        var workflow = new Workflow { Id = "draft", Name = "Draft" };

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureDefinitionInvariants_DiamondDag_DoesNotThrow()
    {
        // Two paths converge on "join": a DAG, not a cycle.
        var workflow = new Workflow
        {
            Id = "diamond",
            Name = "Diamond",
            Activities = new List<Activity>
            {
                new() { Id = "a", Name = "A" },
                new() { Id = "b", Name = "B" },
                new() { Id = "c", Name = "C" },
                new() { Id = "join", Name = "Join" }
            },
            Transitions = new List<Transition>
            {
                new() { Id = "t1", FromActivityId = "a", ToActivityId = "b" },
                new() { Id = "t2", FromActivityId = "a", ToActivityId = "c" },
                new() { Id = "t3", FromActivityId = "b", ToActivityId = "join" },
                new() { Id = "t4", FromActivityId = "c", ToActivityId = "join" }
            }
        };

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().NotThrow();
    }

    #endregion

    #region Argument guards (ArgumentException)

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EnsureDefinitionInvariants_BlankWorkflowId_ThrowsArgumentException(string? id)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Id = id!;

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Id))
            .WithMessage("*Workflow ID*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\t")]
    public void EnsureDefinitionInvariants_BlankWorkflowName_ThrowsArgumentException(string? name)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Name = name!;

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Name))
            .WithMessage("*name*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EnsureDefinitionInvariants_BlankActivityId_ThrowsArgumentException(string? activityId)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = activityId!, Name = "Unnamed" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Activities))
            .WithMessage("*ID*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void EnsureDefinitionInvariants_BlankActivityName_ThrowsArgumentException(string? name)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = "nameless", Name = name! });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Activities))
            .WithMessage("*'nameless'*name*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_NullActivityEntry_ThrowsArgumentException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(null!);

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Activities))
            .WithMessage("*cannot be null*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_NullTransitionEntry_ThrowsArgumentException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(null!);

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Transitions))
            .WithMessage("*cannot be null*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_BlankTransitionId_ThrowsArgumentException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = " ", FromActivityId = "start", ToActivityId = "end" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Transitions))
            .WithMessage("*ID*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EnsureDefinitionInvariants_BlankTransitionSource_ThrowsArgumentException(string? from)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "bad", FromActivityId = from!, ToActivityId = "end" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Transitions))
            .WithMessage("*source*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void EnsureDefinitionInvariants_BlankTransitionTarget_ThrowsArgumentException(string? to)
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "bad", FromActivityId = "start", ToActivityId = to! });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(Workflow.Transitions))
            .WithMessage("*target*");
    }

    #endregion

    #region Invariants (InvalidOperationException)

    [Fact]
    public void EnsureDefinitionInvariants_DuplicateActivityId_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = "middle", Name = "Second middle" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*duplicate activity ID 'middle'*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_DuplicateActivityIdDifferingByCase_DoesNotThrow()
    {
        // IDs are compared ordinally, matching how activities are looked up elsewhere in the engine.
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = "Middle", Name = "Case-variant" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureDefinitionInvariants_TransitionFromUnknownActivity_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "dangling", FromActivityId = "ghost", ToActivityId = "end" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'dangling'*unknown source activity 'ghost'*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_TransitionToUnknownActivity_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "dangling", FromActivityId = "end", ToActivityId = "ghost" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'dangling'*unknown target activity 'ghost'*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_TwoActivityCycle_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "back", FromActivityId = "end", ToActivityId = "start" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*contains a cycle*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_SelfLoop_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "self", FromActivityId = "middle", ToActivityId = "middle" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*contains a cycle*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_CycleOffMainPath_ThrowsInvalidOperationException()
    {
        // The cycle b <-> c is not on the start->end path, but a cycle anywhere still invalidates the definition.
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = "b", Name = "B" });
        workflow.Activities.Add(new Activity { Id = "c", Name = "C" });
        workflow.Transitions.Add(new Transition { Id = "bc", FromActivityId = "b", ToActivityId = "c" });
        workflow.Transitions.Add(new Transition { Id = "cb", FromActivityId = "c", ToActivityId = "b" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*contains a cycle*activities*b*c*");
    }

    [Fact]
    public void EnsureDefinitionInvariants_LongerCycle_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "back", FromActivityId = "end", ToActivityId = "middle" });

        var act = () => workflow.EnsureDefinitionInvariants();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*contains a cycle*");
    }

    #endregion

    #region Enforcement points

    [Fact]
    public void Publish_WithCycle_ThrowsInvalidOperationException_AndDoesNotActivate()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Transitions.Add(new Transition { Id = "back", FromActivityId = "end", ToActivityId = "start" });

        var act = () => workflow.Publish();

        act.Should().Throw<InvalidOperationException>();
        workflow.IsPublished.Should().BeFalse();
    }

    [Fact]
    public void Publish_WithDuplicateActivityId_ThrowsInvalidOperationException()
    {
        var workflow = CreateLinearWorkflow();
        workflow.Activities.Add(new Activity { Id = "start", Name = "Duplicate start" });

        var act = () => workflow.Publish();

        act.Should().Throw<InvalidOperationException>();
        workflow.IsPublished.Should().BeFalse();
    }

    [Fact]
    public void Publish_ValidLinearWorkflow_Activates()
    {
        var workflow = CreateLinearWorkflow();

        workflow.Publish();

        workflow.IsPublished.Should().BeTrue();
    }

    [Fact]
    public void AddWorkflow_WithCycle_ThrowsAndDoesNotRegister()
    {
        var service = new WorkflowDefinitionService();
        var workflow = CreateLinearWorkflow("cyclic");
        workflow.Transitions.Add(new Transition { Id = "back", FromActivityId = "end", ToActivityId = "start" });

        var act = () => service.AddWorkflow(workflow);

        act.Should().Throw<InvalidOperationException>();
        service.GetWorkflow("cyclic").Should().BeNull();
    }

    [Fact]
    public void AddWorkflow_WithDuplicateActivityId_ThrowsInvalidOperationException()
    {
        var service = new WorkflowDefinitionService();
        var workflow = CreateLinearWorkflow("dup");
        workflow.Activities.Add(new Activity { Id = "end", Name = "Second end" });

        var act = () => service.AddWorkflow(workflow);

        act.Should().Throw<InvalidOperationException>();
        service.GetWorkflow("dup").Should().BeNull();
    }

    [Fact]
    public void AddWorkflow_EmptyDraft_IsRegistered()
    {
        var service = new WorkflowDefinitionService();
        var draft = new Workflow { Id = "draft-ok", Name = "Draft" };

        service.AddWorkflow(draft);

        service.GetWorkflow("draft-ok").Should().BeSameAs(draft);
    }

    #endregion
}
