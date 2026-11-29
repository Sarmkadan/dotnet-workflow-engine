// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetWorkflowEngine.Configuration;

/// <summary>
/// Configures the circuit breaker applied to workflow step targets.
/// </summary>
public sealed class CircuitBreakerOptions
{
    /// <summary>Gets or sets the number of consecutive failures that opens a closed circuit. Must be at least 1.</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>Gets or sets how long an open circuit rejects calls before it admits probes. Must be positive.</summary>
    public TimeSpan OpenDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the number of probe calls admitted in the half-open state. The circuit closes after this many
    /// probes succeed, and reopens on the first probe failure. Must be at least 1.
    /// </summary>
    public int HalfOpenProbeCount { get; set; } = 1;

    /// <summary>
    /// Validates the option values.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="FailureThreshold"/> or <see cref="HalfOpenProbeCount"/> is less than 1, or when
    /// <see cref="OpenDuration"/> is not positive.
    /// </exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(FailureThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(OpenDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(HalfOpenProbeCount, 1);
    }
}
