// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetWorkflowEngine.Exceptions;

/// <summary>
/// Exception thrown when an operation targets a workflow instance ID that does not exist in the store.
/// </summary>
public class WorkflowInstanceNotFoundException : WorkflowException
{
    /// <summary>
    /// Gets the identifier of the instance that could not be found.
    /// </summary>
    public string InstanceId { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowInstanceNotFoundException"/> class.
    /// </summary>
    /// <param name="instanceId">The identifier of the instance that could not be found.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="instanceId"/> is null or empty.</exception>
    public WorkflowInstanceNotFoundException(string instanceId)
        : base($"Workflow instance '{instanceId}' was not found.", "INSTANCE_NOT_FOUND")
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        InstanceId = instanceId;
    }
}
