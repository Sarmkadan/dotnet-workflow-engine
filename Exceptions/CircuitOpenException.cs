// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetWorkflowEngine.Exceptions;

/// <summary>
/// Thrown when a call is rejected because the circuit guarding its target is open.
/// </summary>
public class CircuitOpenException : WorkflowException
{
    /// <summary>
    /// Gets the key of the circuit that rejected the call.
    /// </summary>
    public string CircuitKey { get; }

    /// <summary>
    /// Gets the approximate time until the circuit admits probe calls.
    /// </summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitOpenException"/> class.
    /// </summary>
    /// <param name="circuitKey">The key of the circuit that rejected the call.</param>
    /// <param name="retryAfter">The approximate time until the circuit admits probe calls.</param>
    /// <exception cref="ArgumentException"><paramref name="circuitKey"/> is <see langword="null"/> or empty.</exception>
    public CircuitOpenException(string circuitKey, TimeSpan retryAfter)
        : base($"Circuit '{circuitKey}' is open; call rejected. Retry after approximately {retryAfter.TotalSeconds:0.#}s.", "CIRCUIT_OPEN")
    {
        ArgumentException.ThrowIfNullOrEmpty(circuitKey);
        CircuitKey = circuitKey;
        RetryAfter = retryAfter;
    }
}
