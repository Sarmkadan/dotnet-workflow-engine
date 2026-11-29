// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using DotNetWorkflowEngine.Configuration;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;

namespace DotNetWorkflowEngine.Services;

/// <summary>
/// Guards workflow step targets with per-key circuit breakers.
/// </summary>
/// <remarks>
/// <para>
/// A circuit moves through three states. <see cref="CircuitState.Closed"/> lets every call through and counts
/// consecutive failures; reaching <see cref="CircuitBreakerOptions.FailureThreshold"/> opens it. While
/// <see cref="CircuitState.Open"/>, calls are rejected with <see cref="CircuitOpenException"/> until
/// <see cref="CircuitBreakerOptions.OpenDuration"/> elapses, after which the circuit becomes
/// <see cref="CircuitState.HalfOpen"/> and admits up to <see cref="CircuitBreakerOptions.HalfOpenProbeCount"/>
/// concurrent probe calls. When that many probes succeed the circuit closes; a single probe failure reopens it.
/// </para>
/// <para>
/// Each transition advances a generation counter. A call admitted under an earlier generation reports its outcome
/// into a circuit that has since moved on, and that outcome is ignored, so late completions cannot close or reopen
/// a circuit they no longer describe.
/// </para>
/// </remarks>
public sealed class CircuitBreakerService
{
    private readonly ConcurrentDictionary<string, Circuit> _circuits = new(StringComparer.Ordinal);
    private readonly CircuitBreakerOptions _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerService"/> class.
    /// </summary>
    /// <param name="options">The circuit breaker configuration applied to every key.</param>
    /// <param name="timeProvider">The time source used for open-duration checks; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="options"/> contains invalid values.</exception>
    public CircuitBreakerService(CircuitBreakerOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets the current state of the circuit for the specified key.
    /// </summary>
    /// <param name="key">The identifier of the guarded target.</param>
    /// <returns>
    /// The current state. An open circuit whose open duration has elapsed is reported as
    /// <see cref="CircuitState.HalfOpen"/>. Keys that have never been called are reported as <see cref="CircuitState.Closed"/>.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    public CircuitState GetState(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (!_circuits.TryGetValue(key, out var circuit))
        {
            return CircuitState.Closed;
        }

        lock (circuit.Gate)
        {
            RefreshState(circuit);
            return circuit.State;
        }
    }

    /// <summary>
    /// Forces the circuit for the specified key back to <see cref="CircuitState.Closed"/> and clears its failure history.
    /// </summary>
    /// <param name="key">The identifier of the guarded target.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    public void Reset(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (_circuits.TryGetValue(key, out var circuit))
        {
            lock (circuit.Gate)
            {
                Transition(circuit, CircuitState.Closed);
            }
        }
    }

    /// <summary>
    /// Invokes an operation through the circuit for the specified key.
    /// </summary>
    /// <typeparam name="T">The result type of the operation.</typeparam>
    /// <param name="key">The identifier of the guarded target.</param>
    /// <param name="operation">The operation to invoke when the circuit admits the call.</param>
    /// <param name="isFailure">
    /// An optional predicate that classifies a returned result as a failure, for operations that report failure
    /// through their return value rather than by throwing. When <see langword="null"/>, any returned result is a success.
    /// </param>
    /// <returns>The result produced by <paramref name="operation"/>.</returns>
    /// <remarks>
    /// Exceptions thrown by <paramref name="operation"/> are counted as failures and rethrown unchanged, except
    /// <see cref="OperationCanceledException"/>, which is treated as neutral and does not affect the circuit.
    /// The operation is invoked at most once per call; the breaker is meant to sit outside any retry logic.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/> is <see langword="null"/>.</exception>
    /// <exception cref="CircuitOpenException">Thrown when the circuit rejects the call without invoking <paramref name="operation"/>.</exception>
    public async Task<T> ExecuteAsync<T>(string key, Func<Task<T>> operation, Func<T, bool>? isFailure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(operation);

        var admission = Admit(key);
        T result;

        try
        {
            result = await operation();
        }
        catch (OperationCanceledException)
        {
            Release(key, admission);
            throw;
        }
        catch (Exception)
        {
            Record(key, admission, success: false);
            throw;
        }

        var failed = isFailure?.Invoke(result) ?? false;
        Record(key, admission, success: !failed);
        return result;
    }

    private Admission Admit(string key)
    {
        var circuit = _circuits.GetOrAdd(key, static _ => new Circuit());

        lock (circuit.Gate)
        {
            RefreshState(circuit);

            switch (circuit.State)
            {
                case CircuitState.Closed:
                    return new Admission(circuit.Generation, IsProbe: false);

                case CircuitState.HalfOpen when circuit.InFlightProbes + circuit.SuccessfulProbes < _options.HalfOpenProbeCount:
                    circuit.InFlightProbes++;
                    return new Admission(circuit.Generation, IsProbe: true);

                default:
                    var retryAfter = circuit.State == CircuitState.Open
                        ? circuit.OpenedAt + _options.OpenDuration - _timeProvider.GetUtcNow()
                        : TimeSpan.Zero;
                    throw new CircuitOpenException(key, retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.Zero);
            }
        }
    }

    private void Record(string key, Admission admission, bool success)
    {
        if (!_circuits.TryGetValue(key, out var circuit))
        {
            return;
        }

        lock (circuit.Gate)
        {
            if (admission.Generation != circuit.Generation)
            {
                return;
            }

            switch (success, admission.IsProbe)
            {
                case (true, false):
                    circuit.ConsecutiveFailures = 0;
                    break;

                case (true, true):
                    circuit.InFlightProbes--;
                    circuit.SuccessfulProbes++;
                    if (circuit.SuccessfulProbes >= _options.HalfOpenProbeCount)
                    {
                        Transition(circuit, CircuitState.Closed);
                    }
                    break;

                case (false, true):
                    Transition(circuit, CircuitState.Open);
                    break;

                case (false, false):
                    circuit.ConsecutiveFailures++;
                    if (circuit.ConsecutiveFailures >= _options.FailureThreshold)
                    {
                        Transition(circuit, CircuitState.Open);
                    }
                    break;
            }
        }
    }

    private void Release(string key, Admission admission)
    {
        if (!admission.IsProbe || !_circuits.TryGetValue(key, out var circuit))
        {
            return;
        }

        lock (circuit.Gate)
        {
            if (admission.Generation == circuit.Generation)
            {
                circuit.InFlightProbes--;
            }
        }
    }

    private void RefreshState(Circuit circuit)
    {
        if (circuit.State == CircuitState.Open
            && _timeProvider.GetUtcNow() - circuit.OpenedAt >= _options.OpenDuration)
        {
            Transition(circuit, CircuitState.HalfOpen);
        }
    }

    private void Transition(Circuit circuit, CircuitState next)
    {
        circuit.State = next;
        circuit.Generation++;
        circuit.ConsecutiveFailures = 0;
        circuit.InFlightProbes = 0;
        circuit.SuccessfulProbes = 0;

        if (next == CircuitState.Open)
        {
            circuit.OpenedAt = _timeProvider.GetUtcNow();
        }
    }

    /// <summary>
    /// Mutable state for a single guarded key. All access is serialized through <see cref="Gate"/>.
    /// </summary>
    private sealed class Circuit
    {
        /// <summary>Gets the lock guarding this circuit's state.</summary>
        public object Gate { get; } = new();

        /// <summary>Gets or sets the current state.</summary>
        public CircuitState State { get; set; } = CircuitState.Closed;

        /// <summary>Gets or sets the transition counter used to discard outcomes of stale admissions.</summary>
        public int Generation { get; set; }

        /// <summary>Gets or sets the count of consecutive failures while closed.</summary>
        public int ConsecutiveFailures { get; set; }

        /// <summary>Gets or sets the number of probes admitted and not yet completed while half-open.</summary>
        public int InFlightProbes { get; set; }

        /// <summary>Gets or sets the number of probes that completed successfully while half-open.</summary>
        public int SuccessfulProbes { get; set; }

        /// <summary>Gets or sets the time at which the circuit last opened.</summary>
        public DateTimeOffset OpenedAt { get; set; }
    }

    /// <summary>
    /// Ticket issued when a call is admitted, used to report its outcome against the generation it was admitted under.
    /// </summary>
    /// <param name="Generation">The circuit generation at admission time.</param>
    /// <param name="IsProbe">Whether the call occupies a half-open probe slot.</param>
    private readonly record struct Admission(int Generation, bool IsProbe);
}
