// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===================================================================

using System.Collections.Concurrent;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Services;

/// <summary>
/// Provides read-only access to workflow instances.
/// </summary>
public interface IWorkflowInstanceQuery
{
    /// <summary>
    /// Gets a workflow instance.
    /// </summary>
    /// <param name="instanceId">The ID of the workflow instance to retrieve.</param>
    /// <returns>The matching workflow instance, or <see langword="null"/> if no instance is found.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    WorkflowInstance? GetInstance(string instanceId);

    /// <summary>
    /// Gets all instances for a workflow.
    /// </summary>
    /// <param name="workflowId">The ID of the workflow whose instances are retrieved.</param>
    /// <returns>A list of workflow instances associated with the specified workflow.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="workflowId"/> is null, empty, or consists only of white-space characters.</exception>
    List<WorkflowInstance> GetInstancesByWorkflow(string workflowId);

    /// <summary>
    /// Gets instances by correlation ID.
    /// </summary>
    /// <param name="correlationId">The correlation ID used to identify related instances.</param>
    /// <returns>A list of workflow instances with the specified correlation ID.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="correlationId"/> is null, empty, or consists only of white-space characters.</exception>
    List<WorkflowInstance> GetInstancesByCorrelation(string correlationId);

    /// <summary>
    /// Gets all active instances.
    /// </summary>
    /// <returns>A list containing all active workflow instances.</returns>
    List<WorkflowInstance> GetActiveInstances();
}

/// <summary>
/// Core execution engine for workflows. Manages the full lifecycle of workflow instances -
/// creation, execution, suspension, resumption, completion, and failure handling.
/// </summary>
/// <remarks>
/// <para>
/// Workflow execution follows this sequence:
/// <list type="number">
/// <item>Create an instance via <see cref="CreateInstance"/> from a published workflow definition</item>
/// <item>Start execution with <see cref="StartAsync"/> which runs the start activity</item>
/// <item>Activities execute in sequence, following transitions defined in the workflow graph</item>
/// <item>Instance completes when no more transitions remain, or fails on unhandled exceptions</item>
/// </list>
/// </para>
/// <para>
/// All instances are stored in a thread-safe <see cref="ConcurrentDictionary{TKey,TValue}"/>
/// and can be queried by workflow ID, correlation ID, or status.
/// </para>
/// </remarks>
public class WorkflowExecutionService : IWorkflowInstanceQuery
{
    private readonly ConcurrentDictionary<string, WorkflowInstance> _instances = new();
    private readonly WorkflowDefinitionService _definitionService;
    private readonly AuditService _auditService;
    private readonly ActivityService _activityService;
    private readonly ILogger<WorkflowExecutionService> _logger;

    /// <summary>
    /// Initializes the execution service with required dependencies.
    /// </summary>
    /// <param name="definitionService">The service used to retrieve workflow definitions.</param>
    /// <param name="auditService">The service used to record workflow audit events.</param>
    /// <param name="activityService">The service used to execute workflow activities.</param>
    /// <param name="logger">The optional logger used to record workflow execution events.</param>
    /// <exception cref="ArgumentNullException">Thrown when any dependency is null.</exception>
    public WorkflowExecutionService(
        WorkflowDefinitionService definitionService,
        AuditService auditService,
        ActivityService activityService,
        ILogger<WorkflowExecutionService>? logger = null)
    {
        _definitionService = definitionService ?? throw new ArgumentNullException(nameof(definitionService));
        _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
        _activityService = activityService ?? throw new ArgumentNullException(nameof(activityService));
        _logger = logger ?? NullLogger<WorkflowExecutionService>.Instance;
    }

    /// <summary>
    /// Creates a new workflow instance from a published workflow definition.
    /// The instance starts in an idle state and must be explicitly started via <see cref="StartAsync"/>.
    /// </summary>
    /// <param name="workflowId">The ID of the workflow definition to instantiate.</param>
    /// <param name="correlationId">Optional business correlation ID for grouping related instances.</param>
    /// <param name="initiatedBy">Optional identifier of the user or system that triggered this instance.</param>
    /// <returns>The newly created <see cref="WorkflowInstance"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="workflowId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when the workflow is not found.</exception>
    /// <exception cref="StateException">Thrown when the workflow is not active.</exception>
    public WorkflowInstance CreateInstance(string workflowId, string? correlationId = null, string? initiatedBy = null)
    {
        ArgumentNullException.ThrowIfNull(workflowId);

        if (string.IsNullOrWhiteSpace(workflowId))
            throw new ArgumentException("Workflow ID cannot be null or empty", nameof(workflowId));

        var workflow = _definitionService.GetWorkflow(workflowId);
        if (workflow == null)
            throw new WorkflowException($"Workflow '{workflowId}' not found", "WORKFLOW_NOT_FOUND");

        if (workflow.Status != WorkflowStatus.Active)
            throw new StateException("Workflow is not active", workflow.Status.ToString(), "Active", workflowId);

        var instance = new WorkflowInstance(workflowId, correlationId)
        {
            InitiatedBy = initiatedBy
        };

        _instances[instance.Id] = instance;
        _auditService.LogInstanceCreated(instance.Id, initiatedBy ?? "System").GetAwaiter().GetResult();
        _logger.LogInformation(
            "Workflow instance created. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}",
            instance.WorkflowId, instance.Id, instance.CorrelationId);

        return instance;
    }

    /// <summary>
    /// Begins executing a workflow instance by running its start activity and following
    /// transitions until completion or failure.
    /// </summary>
    /// <param name="instanceId">The ID of the instance to start.</param>
    /// <returns>The updated <see cref="WorkflowInstance"/> after the start activity completes.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when the instance is not found or has no start activity.</exception>
    /// <exception cref="StateException">Thrown when the instance is neither a draft nor active.</exception>
    public async Task<WorkflowInstance> StartAsync(string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        // A draft instance is started here; an instance the caller already started (Active) runs as-is.
        // Calling Start() on an Active instance would be an invalid Active -> Active transition.
        if (instance.Status == WorkflowStatus.Draft)
        {
            instance.Start();
        }
        else if (!instance.IsActive())
        {
            throw new StateException("Instance is not in active state", instance.Status.ToString(), "Active");
        }
        var workflow = _definitionService.GetWorkflow(instance.WorkflowId);
        if (workflow?.StartActivityId == null)
            throw new WorkflowException("Workflow has no start activity", "NO_START_ACTIVITY");

        await _auditService.LogInstanceStarted(instance.Id);
        _logger.LogInformation(
            "Workflow instance started. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}",
            instance.WorkflowId, instance.Id, instance.CorrelationId);

        // Execute start activity
        await ExecuteActivityAsync(instance, workflow.StartActivityId);
        await CompleteIfFinishedAsync(instance);

        return instance;
    }

    /// <summary>
    /// Completes an instance once a top-level execution run has returned with nothing left to run.
    /// Instances that are suspended, waiting for a message, or still have running activities are left unchanged.
    /// </summary>
    /// <param name="instance">The instance whose top-level <see cref="ExecuteActivityAsync"/> call has returned.</param>
    private async Task CompleteIfFinishedAsync(WorkflowInstance instance)
    {
        if (!instance.IsActive())
            return;

        bool hasActiveActivities;
        lock (instance.ActiveActivities)
            hasActiveActivities = instance.ActiveActivities.Count > 0;
        if (hasActiveActivities)
            return;

        instance.Complete();
        await _auditService.LogInstanceCompleted(instance.Id);
    }

    /// <summary>
    /// Executes a specific activity within an instance.
    /// </summary>
    /// <param name="instance">The workflow instance in which to execute the activity.</param>
    /// <param name="activityId">The ID of the activity to execute.</param>
    /// <returns>A task that represents the asynchronous activity execution.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="instance"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="activityId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when workflow or activity not found.</exception>
    /// <exception cref="ActivityException">Thrown when activity execution fails.</exception>
    public async Task ExecuteActivityAsync(WorkflowInstance instance, string activityId)
    {
        if (instance == null)
            throw new ArgumentNullException(nameof(instance));

        ArgumentNullException.ThrowIfNull(activityId);

        if (string.IsNullOrWhiteSpace(activityId))
            throw new ArgumentException("Activity ID cannot be null or empty", nameof(activityId));

        var workflow = _definitionService.GetWorkflow(instance.WorkflowId);
        if (workflow == null)
            throw new WorkflowException($"Workflow '{instance.WorkflowId}' not found", "WORKFLOW_NOT_FOUND");

        var activity = workflow.Activities.FirstOrDefault(a => a.Id == activityId);
        if (activity == null)
            throw new WorkflowException($"Activity '{activityId}' not found", "ACTIVITY_NOT_FOUND");

        instance.CurrentActivityId = activityId;
        lock (instance.ActiveActivities)
            instance.ActiveActivities.Add(activityId);

        // Handle MessageCatchEvent: suspend the workflow and wait for an external message.
        // The correlation key is read from the instance context (set by a prior activity).
        if (activity.Type == "MessageCatchEvent")
        {
            if (string.IsNullOrWhiteSpace(activity.MessageName))
                throw new ValidationException($"MessageCatchEvent '{activityId}' must specify a MessageName.", "MESSAGE_NAME_REQUIRED");
            if (string.IsNullOrWhiteSpace(activity.CorrelationProperty))
                throw new ValidationException($"MessageCatchEvent '{activityId}' must specify a CorrelationProperty.", "CORRELATION_PROPERTY_REQUIRED");

            var correlationKey = instance.GetContextVariable(activity.CorrelationProperty)?.ToString();
            if (string.IsNullOrWhiteSpace(correlationKey))
                throw new WorkflowException($"Correlation property '{activity.CorrelationProperty}' evaluated to null or empty for MessageCatchEvent '{activityId}'.", "CORRELATION_KEY_MISSING");

            instance.SetContextVariable("WaitingForMessageName", activity.MessageName);
            instance.SetContextVariable("WaitingForCorrelationKey", correlationKey);
            instance.SetContextVariable("WaitingActivityId", activityId);
            instance.TransitionTo(WorkflowStatus.WaitingForMessage);

            await _auditService.LogCustomEvent(instance.Id, "WorkflowSuspended",
                $"Workflow suspended at MessageCatchEvent '{activityId}', waiting for message '{activity.MessageName}' with correlation key '{correlationKey}'",
                "Info", activityId);
            _logger.LogWarning(
                "Workflow instance suspended waiting for a message. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ActivityId: {ActivityId}",
                instance.WorkflowId, instance.Id, instance.CorrelationId, activityId);

            lock (instance.ActiveActivities)
                instance.ActiveActivities.Remove(activityId);
            return;
        }

        try
        {
            var context = new ExecutionContext
            {
                WorkflowInstanceId = instance.Id,
                ActivityId = activityId,
                CorrelationId = instance.CorrelationId ?? instance.Id
            };

            // Seed the activity's execution context with the instance's current variables so
            // handlers and condition expressions see state produced by previously executed activities.
            foreach (var kvp in instance.GetContextSnapshot())
                context.SetVariable(kvp.Key, kvp.Value);

            foreach (var param in activity.InputParameters)
            {
                context.SetActivityInput(param.Key, param.Value);
            }

            var result = await _activityService.ExecuteAsync(activity, context);

            // Persist any variables the handler set on the execution context back onto the
            // instance so subsequent activities and transition conditions can see them.
            foreach (var kvp in context.Variables)
                instance.SetContextVariable(kvp.Key, kvp.Value);

            foreach (var mapping in activity.OutputMapping)
            {
                if (result.Output.TryGetValue(mapping.Key, out var value))
                {
                    instance.SetContextVariable(mapping.Value, value);
                }
            }

            instance.RecordActivityExecution(activityId);
            await _auditService.LogActivityCompleted(instance.Id, activityId, result);

            var nextActivities = ResolveNextActivities(workflow, activityId, instance);

            // For a Fork (parallel split) gateway, execute all branches concurrently.
            // Every branch exception is captured so that a composite fault is surfaced
            // instead of letting the join barrier wait indefinitely.
            if (activity.ExecutionMode == ExecutionMode.Fork)
            {
                var branchExceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
                await Task.WhenAll(nextActivities.Select(async next =>
                {
                    try
                    {
                        await ExecuteActivityAsync(instance, next.Id);
                    }
                    catch (Exception ex)
                    {
                        branchExceptions.Add(ex);
                    }
                }));

                if (branchExceptions.Count > 0)
                {
                    var composite = new AggregateException(
                        $"Parallel gateway '{activityId}': {branchExceptions.Count} branch(es) failed.",
                        branchExceptions);
                    await _auditService.LogActivityFailed(instance.Id, activityId, composite.Message);
                    instance.Fail(composite.Message);
                    _logger.LogWarning(
                        "Workflow activity failed. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ActivityId: {ActivityId}",
                        instance.WorkflowId, instance.Id, instance.CorrelationId, activityId);
                    _logger.LogError(
                        composite,
                        "Unhandled workflow activity failure. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ActivityId: {ActivityId}",
                        instance.WorkflowId, instance.Id, instance.CorrelationId, activityId);
                    throw composite;
                }
            }
            else
            {
                foreach (var next in nextActivities)
                {
                    await ExecuteActivityAsync(instance, next.Id);
                }
            }
        }
        catch (AggregateException)
        {
            // Already logged and failed inside the Fork branch above; just propagate.
            throw;
        }
        catch (Exception ex)
        {
            await _auditService.LogActivityFailed(instance.Id, activityId, ex.Message);
            instance.Fail(ex.Message);
            _logger.LogWarning(
                "Workflow activity failed. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ActivityId: {ActivityId}",
                instance.WorkflowId, instance.Id, instance.CorrelationId, activityId);
            _logger.LogError(
                ex,
                "Unhandled workflow activity failure. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ActivityId: {ActivityId}",
                instance.WorkflowId, instance.Id, instance.CorrelationId, activityId);
            throw;
        }
        finally
        {
            lock (instance.ActiveActivities)
                instance.ActiveActivities.Remove(activityId);
        }
    }

    /// <summary>
    /// Completes a workflow instance.
    /// </summary>
    /// <param name="instanceId">The ID of the workflow instance to complete.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when instance not found.</exception>
    public void CompleteInstance(string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        instance.Complete();
        _auditService.LogInstanceCompleted(instanceId).GetAwaiter().GetResult();
        _logger.LogInformation(
            "Workflow instance completed. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}",
            instance.WorkflowId, instance.Id, instance.CorrelationId);
    }

    /// <summary>
    /// Fails a workflow instance with error message.
    /// </summary>
    /// <param name="instanceId">The ID of the workflow instance to fail.</param>
    /// <param name="errorMessage">The error message that describes the failure.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> or <paramref name="errorMessage"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when instance not found.</exception>
    public virtual void FailInstance(string instanceId, string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(errorMessage);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        if (string.IsNullOrWhiteSpace(errorMessage))
            throw new ArgumentException("Error message cannot be null or empty", nameof(errorMessage));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        instance.Fail(errorMessage);
        _auditService.LogInstanceFailed(instanceId, errorMessage).GetAwaiter().GetResult();
        _logger.LogWarning(
            "Workflow instance failed. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, ErrorMessage: {ErrorMessage}",
            instance.WorkflowId, instance.Id, instance.CorrelationId, errorMessage);
    }

    /// <summary>
    /// Gets a workflow instance.
    /// </summary>
    /// <param name="instanceId">The ID of the workflow instance to retrieve.</param>
    /// <returns>The matching workflow instance, or <see langword="null"/> if no instance is found.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    public WorkflowInstance? GetInstance(string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        _instances.TryGetValue(instanceId, out var instance);
        return instance;
    }

    /// <summary>
    /// Gets all instances for a workflow.
    /// </summary>
    /// <param name="workflowId">The ID of the workflow whose instances are retrieved.</param>
    /// <returns>A list of workflow instances associated with the specified workflow.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="workflowId"/> is null, empty, or consists only of white-space characters.</exception>
    public List<WorkflowInstance> GetInstancesByWorkflow(string workflowId)
    {
        ArgumentNullException.ThrowIfNull(workflowId);

        if (string.IsNullOrWhiteSpace(workflowId))
            throw new ArgumentException("Workflow ID cannot be null or empty", nameof(workflowId));

        return _instances.Values.Where(i => i.WorkflowId == workflowId).ToList();
    }

    /// <summary>
    /// Gets instances by correlation ID.
    /// </summary>
    /// <param name="correlationId">The correlation ID used to identify related instances.</param>
    /// <returns>A list of workflow instances with the specified correlation ID.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="correlationId"/> is null, empty, or consists only of white-space characters.</exception>
    public virtual List<WorkflowInstance> GetInstancesByCorrelation(string correlationId)
    {
        ArgumentNullException.ThrowIfNull(correlationId);

        if (string.IsNullOrWhiteSpace(correlationId))
            throw new ArgumentException("Correlation ID cannot be null or empty", nameof(correlationId));

        return _instances.Values.Where(i => i.CorrelationId == correlationId).ToList();
    }

    /// <summary>
    /// Gets all active instances.
    /// </summary>
    /// <returns>A list containing all active workflow instances.</returns>
    public List<WorkflowInstance> GetActiveInstances()
    {
        return _instances.Values.Where(i => i.IsActive()).ToList();
    }

    /// <summary>
    /// Resumes a suspended or waiting instance.
    /// </summary>
    /// <param name="instanceId">The ID of the workflow instance to resume.</param>
    /// <returns>A task that represents the asynchronous resume operation.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when the instance, its current activity, or its workflow is not found.</exception>
    /// <exception cref="StateException">Thrown when the instance is cancelled, archived, or waiting for a message.</exception>
    public async Task ResumeInstanceAsync(string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        if (instance.Status is WorkflowStatus.Cancelled or WorkflowStatus.Archived or WorkflowStatus.WaitingForMessage)
            throw new StateException($"Instance '{instanceId}' cannot be resumed while {instance.Status}.", instance.Status.ToString(), "Suspended or Active", instanceId);

        if (instance.CurrentActivityId == null)
            throw new WorkflowException("Instance has no current activity", "NO_CURRENT_ACTIVITY");

        var workflow = _definitionService.GetWorkflow(instance.WorkflowId);
        if (workflow == null)
            throw new WorkflowException($"Workflow '{instance.WorkflowId}' not found", "WORKFLOW_NOT_FOUND");

        if (!instance.IsActive())
        {
            instance.TransitionTo(WorkflowStatus.Active);
            instance.ErrorMessage = null;
        }

        await _auditService.LogInstanceResumed(instanceId);

        // Continue along the outgoing transitions of the current activity, honouring conditions and the default branch.
        var nextActivities = ResolveNextActivities(workflow, instance.CurrentActivityId, instance);
        foreach (var activity in nextActivities)
        {
            await ExecuteActivityAsync(instance, activity.Id);
        }
        await CompleteIfFinishedAsync(instance);
    }

    /// <summary>
    /// Resumes a workflow instance that was suspended waiting for a message.
    /// </summary>
    /// <param name="instanceId">The ID of the instance to resume.</param>
    /// <param name="messageName">The name of the message that arrived.</param>
    /// <param name="correlationKey">The correlation key of the message.</param>
    /// <param name="messagePayload">The payload of the message.</param>
    /// <returns>A task that represents the asynchronous resume operation.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/>, <paramref name="messageName"/>, or <paramref name="correlationKey"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="messagePayload"/> is <see langword="null"/>.</exception>
    /// <exception cref="WorkflowException">Thrown if the instance is not found, not waiting for a message, or the message details don't match.</exception>
    /// <exception cref="StateException">Thrown if the instance is in an unexpected state.</exception>
    public virtual async Task ResumeFromMessageAsync(string instanceId, string messageName, string correlationKey, Dictionary<string, object?> messagePayload)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(messageName);
        ArgumentNullException.ThrowIfNull(correlationKey);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        if (string.IsNullOrWhiteSpace(messageName))
            throw new ArgumentException("Message name cannot be null or empty", nameof(messageName));

        if (string.IsNullOrWhiteSpace(correlationKey))
            throw new ArgumentException("Correlation key cannot be null or empty", nameof(correlationKey));

        if (messagePayload == null)
            throw new ArgumentNullException(nameof(messagePayload));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        if (instance.Status != WorkflowStatus.WaitingForMessage)
            throw new StateException($"Instance '{instanceId}' is not waiting for a message.", instance.Status.ToString(), WorkflowStatus.WaitingForMessage.ToString());

        var expectedMessageName = instance.GetContextVariable("WaitingForMessageName")?.ToString();
        var expectedCorrelationKey = instance.GetContextVariable("WaitingForCorrelationKey")?.ToString();
        var waitingActivityId = instance.GetContextVariable("WaitingActivityId")?.ToString();

        if (expectedMessageName != messageName || expectedCorrelationKey != correlationKey || string.IsNullOrWhiteSpace(waitingActivityId))
        {
            await _auditService.LogCustomEvent(instance.Id, "MessageMismatch",
                $"Received message '{messageName}' with key '{correlationKey}' but instance was waiting for '{expectedMessageName}' with key '{expectedCorrelationKey}'.",
                "Error", waitingActivityId);
            throw new WorkflowException("Message correlation mismatch or waiting activity not found in instance context.", "MESSAGE_CORRELATION_MISMATCH");
        }

        // Clear waiting message metadata
        instance.Context.Remove("WaitingForMessageName");
        instance.Context.Remove("WaitingForCorrelationKey");
        instance.Context.Remove("WaitingActivityId");

        instance.TransitionTo(WorkflowStatus.Active);
        await _auditService.LogCustomEvent(instance.Id, "MessageReceived",
            $"Workflow instance resumed by message '{messageName}' with key '{correlationKey}'.",
            "Info", waitingActivityId);

        var workflow = _definitionService.GetWorkflow(instance.WorkflowId);
        if (workflow == null)
            throw new WorkflowException($"Workflow '{instance.WorkflowId}' not found", "WORKFLOW_NOT_FOUND");

        if (!workflow.Activities.Any(a => a.Id == waitingActivityId))
            throw new WorkflowException($"Waiting activity '{waitingActivityId}' not found in workflow definition.", "ACTIVITY_NOT_FOUND");

        // Make the message payload readable by downstream activities and transition conditions.
        foreach (var entry in messagePayload)
        {
            instance.SetContextVariable($"MessagePayload.{entry.Key}", entry.Value);
        }

        // The MessageCatchEvent has received its message, so it is complete. Record it and
        // continue along its outgoing transitions instead of suspending on it again.
        instance.RecordActivityExecution(waitingActivityId);
        var waitingResult = new ActivityResult(waitingActivityId);
        waitingResult.SetSuccess(new Dictionary<string, object?>());
        await _auditService.LogActivityCompleted(instance.Id, waitingActivityId, waitingResult);

        var nextActivities = ResolveNextActivities(workflow, waitingActivityId, instance);
        foreach (var next in nextActivities)
        {
            await ExecuteActivityAsync(instance, next.Id);
        }
    }

    /// <summary>
    /// Gets instance statistics.
    /// </summary>
    /// <returns>A tuple containing the total, active, completed, and failed instance counts.</returns>
    public (int Total, int Active, int Completed, int Failed) GetStatistics()
    {
        var total = _instances.Count;
        var active = _instances.Values.Count(i => i.IsActive());
        var completed = _instances.Values.Count(i => i.Status == WorkflowStatus.Archived && i.ErrorMessage == null);
        var failed = _instances.Values.Count(i => i.ErrorMessage != null);

        return (total, active, completed, failed);
    }

    /// <summary>
    /// Cancels a workflow instance. Sets the instance status to Cancelled and prevents further execution.
    /// </summary>
    /// <param name="instanceId">The ID of the instance to cancel.</param>
    /// <param name="reason">Optional reason for cancellation.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when the instance is not found.</exception>
    /// <exception cref="StateException">Thrown when the instance is already completed or cancelled.</exception>
    public virtual void CancelInstance(string instanceId, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        if (instance.IsCompletedOrCancelled())
            throw new StateException("Instance is already completed or cancelled", instance.Status.ToString(), "Active, Archived, or Cancelled", instanceId);

        instance.Cancel();
        _auditService.LogCustomEvent(instanceId, "InstanceCancelled",
            $"Instance cancelled. Reason: {reason ?? "No reason provided"}",
            "Info").GetAwaiter().GetResult();
    }

    /// <summary>
    /// Pauses a workflow instance. Sets the instance status to Suspended and prevents further execution.
    /// </summary>
    /// <param name="instanceId">The ID of the instance to pause.</param>
    /// <param name="reason">Optional reason for pausing.</param>
    /// <returns>A task that represents the asynchronous pause operation.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null, empty, or consists only of white-space characters.</exception>
    /// <exception cref="WorkflowException">Thrown when the instance is not found.</exception>
    /// <exception cref="StateException">Thrown when the instance is already completed or cancelled.</exception>
    public virtual async Task PauseInstance(string instanceId, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(instanceId);

        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Instance ID cannot be null or empty", nameof(instanceId));

        var instance = GetInstance(instanceId);
        if (instance == null)
            throw new WorkflowException($"Instance '{instanceId}' not found", "INSTANCE_NOT_FOUND");

        if (instance.IsCompletedOrCancelled())
            throw new StateException("Instance is already completed or cancelled", instance.Status.ToString(), "Active, Suspended, or WaitingForMessage", instanceId);

        instance.Suspend(reason);
        await _auditService.LogInstancePaused(instanceId, reason);
        _logger.LogWarning(
            "Workflow instance suspended. WorkflowId: {WorkflowId}, InstanceId: {InstanceId}, CorrelationId: {CorrelationId}, Reason: {Reason}",
            instance.WorkflowId, instance.Id, instance.CorrelationId, reason);
    }

    /// <summary>
    /// Determines which activities to execute next after <paramref name="activityId"/> completes,
    /// honouring each outgoing transition's <c>ConditionExpression</c> against the instance's
    /// context variables. Conditional transitions are only followed when their expression
    /// evaluates to true; unconditional transitions are always followed; a default transition
    /// (<see cref="Transition.IsDefault"/>) is only used when nothing else matched. A condition that
    /// <see cref="Utilities.ExpressionEvaluator"/> cannot parse makes this method throw <see cref="ArgumentException"/>.
    /// </summary>
    private static List<Activity> ResolveNextActivities(Workflow workflow, string activityId, WorkflowInstance instance)
    {
        var outgoing = workflow.Transitions.Where(t => t.FromActivityId == activityId).ToList();
        if (outgoing.Count == 0)
            return new List<Activity>();

        var evalContext = new ExecutionContext { WorkflowInstanceId = instance.Id };
        foreach (var kvp in instance.GetContextSnapshot())
            evalContext.SetVariable(kvp.Key, kvp.Value);

        var conditionals = outgoing.Where(t => !t.IsDefault && t.ConditionExpression != null).ToList();
        var unconditionals = outgoing.Where(t => !t.IsDefault && t.ConditionExpression == null).ToList();
        var defaults = outgoing.Where(t => t.IsDefault).ToList();

        var selected = conditionals
            .Where(t => Utilities.ExpressionEvaluator.Evaluate(t.ConditionExpression!, evalContext))
            .ToList();

        selected.AddRange(unconditionals);

        if (selected.Count == 0 && defaults.Count > 0)
        {
            selected.Add(defaults.OrderByDescending(t => t.Priority).First());
        }

        var targetIds = selected.Select(t => t.ToActivityId).ToHashSet(StringComparer.Ordinal);
        return workflow.Activities.Where(a => targetIds.Contains(a.Id)).ToList();
    }
}
