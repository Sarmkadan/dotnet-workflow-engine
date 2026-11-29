// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetWorkflowEngine.Enums;

/// <summary>
/// Defines the states of a circuit breaker guarding a workflow step target.
/// </summary>
public enum CircuitState
{
    /// <summary>Calls flow through; consecutive failures are counted towards the threshold.</summary>
    Closed = 0,

    /// <summary>Calls are rejected without invoking the target until the open duration elapses.</summary>
    Open = 1,

    /// <summary>A limited number of probe calls are admitted to test whether the target has recovered.</summary>
    HalfOpen = 2
}
