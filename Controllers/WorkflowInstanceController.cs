// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Services;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Data.Context;

namespace DotNetWorkflowEngine.Controllers;

/// <summary>
/// REST API endpoints for workflow instance management. Handles execution,
/// state transitions, retry logic, and instance lifecycle operations.
/// All endpoints require authentication and audit-log mutations.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class WorkflowInstanceController : ControllerBase
{
    private readonly WorkflowExecutionService _executionService;
    private readonly AuditService _auditService;
    private readonly ILogger<WorkflowInstanceController> _logger;
    private readonly IServiceProvider _serviceProvider;

    public WorkflowInstanceController(
        WorkflowExecutionService executionService,
        AuditService auditService,
        ILogger<WorkflowInstanceController> logger,
        IServiceProvider serviceProvider)
    {
        _executionService = executionService;
        _auditService = auditService;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Executes a workflow instance for a given workflow ID. Creates a new
    /// WorkflowInstance record and begins execution. Returns 202 Accepted with
    /// the instance details and execution status.
    /// </summary>
    /// <remarks>
    /// Execution is synchronous: the instance is created through
    /// <see cref="WorkflowExecutionService.CreateInstance(string, string?, string?)"/>, each entry of
    /// <paramref name="inputData"/> is copied into its context with
    /// <see cref="WorkflowInstance.SetContextVariable(string, object?)"/>, and then
    /// <see cref="WorkflowExecutionService.StartAsync(string)"/> runs the workflow to completion,
    /// suspension or failure before the response is written. The response body is the instance
    /// as it stands after that run, and its <c>Id</c> can be passed to <c>GET {instanceId}</c>.
    /// The instance start is audited by the execution service. The request is not queued through
    /// <c>IWorkflowJobProcessor</c>. Returns 404 when the workflow does not exist, 409 when it is
    /// not active, and 500 for any other failure.
    /// </remarks>
    [HttpPost("{workflowId}/execute")]
    [ProducesResponseType(typeof(WorkflowInstance), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ExecuteWorkflow(
        string workflowId,
        [FromBody] Dictionary<string, object>? inputData = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workflowId))
                return BadRequest(new { error = "Workflow ID cannot be empty" });

            _logger.LogInformation("Executing workflow: {WorkflowId}", workflowId);

            var instance = _executionService.CreateInstance(workflowId, null, User.Identity?.Name);

            if (inputData != null)
            {
                foreach (var (key, value) in inputData)
                    instance.SetContextVariable(key, value);
            }

            await _executionService.StartAsync(instance.Id);

            return Accepted(value: instance);
        }
        catch (WorkflowException ex) when (ex.ErrorCode == "WORKFLOW_NOT_FOUND")
        {
            return NotFound(new { error = $"Workflow '{workflowId}' not found" });
        }
        catch (StateException ex)
        {
            return Conflict(new { error = $"Workflow is {ex.CurrentState} and cannot be executed" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing workflow {WorkflowId}", workflowId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Retrieves the current state and history of a workflow instance.
    /// Includes all activities executed, their results, and current state.
    /// </summary>
    [HttpGet("{instanceId}")]
    [ProducesResponseType(typeof(WorkflowInstance), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetInstance(string instanceId)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }

            _logger.LogInformation("Retrieving instance: {InstanceId}", instanceId);

            var instance = await Task.FromResult(_executionService.GetInstance(instanceId));

            if (instance == null)
                return NotFound(new { error = $"Instance '{instanceId}' not found" });

            return Ok(instance);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Lists all workflow instances with optional filtering by workflow ID, status,
    /// date range, and executed-by user. Supports pagination via skip/take.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<WorkflowInstance>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ListInstances(
        [FromQuery] string? workflowId = null,
        [FromQuery] string? status = null,
        [FromQuery] DateTime? createdFrom = null,
        [FromQuery] DateTime? createdTo = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 50)
    {
        try
        {
                _logger.LogInformation(
                    "Listing instances: workflowId={WorkflowId}, status={Status}, createdFrom={CreatedFrom}, createdTo={CreatedTo}, skip={Skip}, take={Take}",
                    workflowId, status, createdFrom, createdTo, skip, take);

                // Get database context from service provider
                var dbContext = _serviceProvider.GetService<DatabaseContext>();
                if (dbContext == null)
                {
                    _logger.LogError("DatabaseContext not available");
                    return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Database service unavailable" });
                }

                // Use the new filtered and paged method
                var (instances, totalCount) = await dbContext.Instances.GetFilteredPagedAsync(
                    workflowId: workflowId,
                    status: status,
                    createdFrom: createdFrom,
                    createdTo: createdTo,
                    pageNumber: (skip / take) + 1,
                    pageSize: take);

                // Return paginated response with total count
                var response = new
                {
                    items = instances,
                    total = totalCount,
                    page = (skip / take) + 1,
                    pageSize = take,
                    totalPages = (int)Math.Ceiling((double)totalCount / take)
                };

                return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error listing instances");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Retries a failed or suspended workflow instance. Attempts to resume execution
    /// from the last failed activity. Returns 202 Accepted if retry was successfully
    /// queued, or appropriate error code if retry cannot proceed.
    /// </summary>
    [HttpPost("{instanceId}/retry")]
    [ProducesResponseType(typeof(WorkflowInstance), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RetryInstance(string instanceId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return BadRequest(new { error = "Instance ID cannot be empty" });
            }

            _logger.LogInformation("Retrying instance: {InstanceId}", instanceId);

            // Resume execution from where it failed (handles both failed and suspended instances)
            await _executionService.ResumeInstanceAsync(instanceId);

            await _auditService.LogCustomEvent(instanceId, "INSTANCE_RETRY", $"Instance retry initiated by {User.Identity?.Name}");

            return Accepted();
        }
        catch (WorkflowException ex) when (ex.ErrorCode == "INSTANCE_NOT_FOUND")
        {
            return NotFound(new { error = $"Instance '{instanceId}' not found" });
        }
        catch (StateException ex)
        {
            return Conflict(new { error = $"Instance is {ex.CurrentState} and cannot be retried" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrying instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "An unexpected error occurred while retrying the instance" });
        }
    }

    /// <summary>
    /// Terminates a running workflow instance. Can only terminate instances in
    /// Active status. Sets instance to Terminated status and prevents further execution.
    /// </summary>
    [HttpPost("{instanceId}/terminate")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> TerminateInstance(string instanceId, [FromBody] string? reason = null)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }
                return BadRequest(new { error = "Instance ID cannot be empty" });

            _logger.LogInformation("Terminating instance: {InstanceId}, reason={Reason}", instanceId, reason);

            // Terminate the instance (can terminate suspended instances too)
        _executionService.CancelInstance(instanceId, reason);
            await _auditService.LogCustomEvent(instanceId, "INSTANCE_TERMINATED", $"Instance terminated by {User.Identity?.Name}. Reason: {reason ?? "No reason provided"}");

            return NoContent();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error terminating instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Retrieves execution history and detailed activity logs for an instance.
    /// Useful for debugging and understanding execution flow.
    /// </summary>
    [HttpGet("{instanceId}/history")]
    [ProducesResponseType(typeof(IEnumerable<ActivityResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetInstanceHistory(string instanceId)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }
                return BadRequest(new { error = "Instance ID cannot be empty" });

            _logger.LogInformation("Retrieving history for instance: {InstanceId}", instanceId);

            // TODO: Implement history retrieval
            var history = new List<ActivityResult>();

            return Ok(history);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving instance history {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Pauses a running workflow instance. Transitions the instance to Suspended status.
    /// Can only pause instances in Active status. Returns 202 Accepted on success.
    /// </summary>
    [HttpPost("{instanceId}/pause")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> PauseInstance(string instanceId, [FromBody] string? reason = null)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }
                return BadRequest(new { error = "Instance ID cannot be empty" });

            _logger.LogInformation("Pausing instance: {InstanceId}, reason={Reason}", instanceId, reason);

            await _executionService.PauseInstance(instanceId, reason);

            await _auditService.LogCustomEvent(instanceId, "INSTANCE_PAUSED", $"Instance paused by {User.Identity?.Name ?? "unknown"}. Reason: {reason ?? "No reason provided"}");

            return Accepted();
        }
        catch (WorkflowException ex) when (ex.ErrorCode == "INSTANCE_NOT_FOUND")
        {
            return NotFound(new { error = $"Instance '{instanceId}' not found" });
        }
        catch (StateException ex) when (ex.CurrentState == "Suspended" || ex.CurrentState == "WaitingForMessage")
        {
            return Conflict(new { error = $"Instance is already {ex.CurrentState} and cannot be paused" });
        }
        catch (StateException ex)
        {
            return Conflict(new { error = $"Instance is already {ex.CurrentState} and cannot be paused" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error pausing instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Resumes a paused workflow instance. Transitions the instance back to Active status and continues execution.
    /// Can only resume instances in Suspended or WaitingForMessage status. Returns 202 Accepted on success.
    /// </summary>
    [HttpPost("{instanceId}/resume")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ResumeInstance(string instanceId)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }
                return BadRequest(new { error = "Instance ID cannot be empty" });

            _logger.LogInformation("Resuming instance: {InstanceId}", instanceId);

            // Use the existing ResumeInstanceAsync method from the service
            await _executionService.ResumeInstanceAsync(instanceId);

            await _auditService.LogCustomEvent(instanceId, "INSTANCE_RESUMED", $"Instance resumed by {User.Identity?.Name ?? "unknown"}");

            return Accepted();
        }
        catch (WorkflowException ex) when (ex.ErrorCode == "INSTANCE_NOT_FOUND")
        {
            return NotFound(new { error = $"Instance '{instanceId}' not found" });
        }
        catch (StateException ex) when (ex.CurrentState == "Active" || ex.CurrentState == "Archived" || ex.CurrentState == "Cancelled")
        {
            return Conflict(new { error = $"Instance is {ex.CurrentState} and cannot be resumed" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resuming instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Cancels a running workflow instance. Transitions the instance to Cancelled status.
    /// Can only cancel instances in Active status. Returns 202 Accepted on success.
    /// </summary>
    [HttpPost("{instanceId}/cancel")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> CancelInstance(string instanceId, [FromBody] string? reason = null)
    {
        try
        {
            if (instanceId == null)
                {
                    return BadRequest(new { error = "Instance ID cannot be null" });
                }
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    return BadRequest(new { error = "Instance ID cannot be empty" });
                }
                return BadRequest(new { error = "Instance ID cannot be empty" });

            _logger.LogInformation("Cancelling instance: {InstanceId}, reason={Reason}", instanceId, reason);

            _executionService.CancelInstance(instanceId, reason);

            await _auditService.LogCustomEvent(instanceId, "INSTANCE_CANCELLED", $"Instance cancelled by {User.Identity?.Name ?? "unknown"}. Reason: {reason ?? "No reason provided"}");

            return Accepted();
        }
        catch (WorkflowException ex) when (ex.ErrorCode == "INSTANCE_NOT_FOUND")
        {
            return NotFound(new { error = $"Instance '{instanceId}' not found" });
        }
        catch (StateException ex)
        {
            return Conflict(new { error = $"Instance is already {ex.CurrentState} and cannot be cancelled" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling instance {InstanceId}", instanceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }
}
