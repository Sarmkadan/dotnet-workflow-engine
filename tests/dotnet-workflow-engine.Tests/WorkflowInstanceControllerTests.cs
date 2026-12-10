using System;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Controllers;
using DotNetWorkflowEngine.Data.Repositories;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Tests for the <c>RetryInstance</c> action of <see cref="WorkflowInstanceController"/>,
/// using a real <see cref="WorkflowExecutionService"/> backed by an in-memory definition
/// service and a mocked audit repository.
/// </summary>
public class WorkflowInstanceControllerTests
{
    private const string WorkflowId = "retry-workflow";
    private const string StartActivityId = "start";

    private readonly WorkflowDefinitionService _definitionService;
    private readonly WorkflowExecutionService _executionService;
    private readonly WorkflowInstanceController _controller;

    /// <summary>
    /// Builds the controller with real execution and audit services and an active workflow definition.
    /// </summary>
    public WorkflowInstanceControllerTests()
    {
        _definitionService = new WorkflowDefinitionService();
        _definitionService.AddWorkflow(new Workflow
        {
            Id = WorkflowId,
            Name = "Retry workflow",
            Status = WorkflowStatus.Active,
            StartActivityId = StartActivityId
        });

        var auditService = new AuditService(new Mock<IAuditRepository>().Object);
        _executionService = new WorkflowExecutionService(
            _definitionService,
            auditService,
            new ActivityService(new RetryPolicyService()));

        _controller = new WorkflowInstanceController(
            _executionService,
            auditService,
            NullLogger<WorkflowInstanceController>.Instance,
            new Mock<IServiceProvider>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    /// <summary>
    /// Creates an active instance with a current activity and pauses it, leaving it in the Suspended state.
    /// </summary>
    /// <returns>The ID of the suspended instance.</returns>
    private async Task<string> CreateSuspendedInstanceAsync()
    {
        var instance = _executionService.CreateInstance(WorkflowId);
        instance.Start();
        instance.CurrentActivityId = StartActivityId;
        await _executionService.PauseInstance(instance.Id, "test suspension");
        return instance.Id;
    }

    /// <summary>
    /// Tests that <see cref="WorkflowInstanceController.RetryInstance(string)"/> returns 202 Accepted
    /// when the instance exists and is suspended.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task RetryInstance_ShouldReturnAccepted_WhenInstanceIsSuspended()
    {
        // Arrange
        var instanceId = await CreateSuspendedInstanceAsync();

        // Act
        var result = await _controller.RetryInstance(instanceId);

        // Assert
        result.Should().BeOfType<AcceptedResult>();
    }

    /// <summary>
    /// Tests that <see cref="WorkflowInstanceController.RetryInstance(string)"/> returns 404 Not Found
    /// when no instance exists with the given ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task RetryInstance_ShouldReturnNotFound_WhenInstanceIsUnknown()
    {
        // Act
        var result = await _controller.RetryInstance("unknown-instance-id");

        // Assert
        result.Should().BeOfType<NotFoundObjectResult>();
    }

    /// <summary>
    /// Tests that <see cref="WorkflowInstanceController.RetryInstance(string)"/> returns 400 Bad Request
    /// when the instance ID consists only of white-space characters.
    /// </summary>
    /// <returns>A task that represents the asynchronous test.</returns>
    [Fact]
    public async Task RetryInstance_ShouldReturnBadRequest_WhenInstanceIdIsWhitespace()
    {
        // Act
        var result = await _controller.RetryInstance("   ");

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
    }
}
