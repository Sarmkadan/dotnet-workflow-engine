// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Configuration;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Services;
using FluentAssertions;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Contains state-transition tests for <see cref="CircuitBreakerService"/>.
/// </summary>
public class CircuitBreakerServiceTests
{
    private const string Key = "payments-api";

    private static readonly TimeSpan OpenDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Creates a breaker with the given threshold and probe count, driven by a manual clock.
    /// </summary>
    private static (CircuitBreakerService Breaker, ManualTimeProvider Clock) Create(int threshold = 3, int probes = 1)
    {
        var clock = new ManualTimeProvider();
        var options = new CircuitBreakerOptions
        {
            FailureThreshold = threshold,
            OpenDuration = OpenDuration,
            HalfOpenProbeCount = probes
        };
        return (new CircuitBreakerService(options, clock), clock);
    }

    /// <summary>
    /// Runs an operation that fails with <see cref="InvalidOperationException"/>.
    /// </summary>
    private static async Task FailAsync(CircuitBreakerService breaker, string key = Key)
    {
        var act = () => breaker.ExecuteAsync<int>(key, () => throw new InvalidOperationException("boom"));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>
    /// Runs an operation that succeeds.
    /// </summary>
    private static Task<int> SucceedAsync(CircuitBreakerService breaker, string key = Key) =>
        breaker.ExecuteAsync(key, () => Task.FromResult(1));

    [Fact]
    public void GetState_ForUnknownKey_IsClosed()
    {
        var (breaker, _) = Create();

        breaker.GetState("never-called").Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task Closed_RemainsClosed_BelowFailureThreshold()
    {
        var (breaker, _) = Create(threshold: 3);

        await FailAsync(breaker);
        await FailAsync(breaker);

        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task Closed_ToOpen_WhenFailureThresholdReached_AndRejectsCalls()
    {
        var (breaker, _) = Create(threshold: 3);
        var invoked = false;

        await FailAsync(breaker);
        await FailAsync(breaker);
        await FailAsync(breaker);

        breaker.GetState(Key).Should().Be(CircuitState.Open);

        var act = () => breaker.ExecuteAsync(Key, () =>
        {
            invoked = true;
            return Task.FromResult(1);
        });

        var exception = await act.Should().ThrowAsync<CircuitOpenException>();
        exception.Which.CircuitKey.Should().Be(Key);
        exception.Which.ErrorCode.Should().Be("CIRCUIT_OPEN");
        invoked.Should().BeFalse("an open circuit must not invoke the guarded operation");
    }

    [Fact]
    public async Task Closed_SuccessResetsConsecutiveFailures()
    {
        var (breaker, _) = Create(threshold: 3);

        await FailAsync(breaker);
        await FailAsync(breaker);
        await SucceedAsync(breaker);
        await FailAsync(breaker);
        await FailAsync(breaker);

        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task Open_ToHalfOpen_OnlyAfterOpenDurationElapses()
    {
        var (breaker, clock) = Create(threshold: 1);
        await FailAsync(breaker);

        clock.Advance(OpenDuration - TimeSpan.FromSeconds(1));
        breaker.GetState(Key).Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(1));
        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);
    }

    [Fact]
    public async Task HalfOpen_ToClosed_WhenProbeSucceeds()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 1);
        await FailAsync(breaker);
        clock.Advance(OpenDuration);

        var result = await SucceedAsync(breaker);

        result.Should().Be(1);
        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task HalfOpen_StaysHalfOpen_UntilAllProbesSucceed()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 2);
        await FailAsync(breaker);
        clock.Advance(OpenDuration);

        await SucceedAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);

        await SucceedAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task HalfOpen_ToOpen_WhenProbeFails_AndOpenDurationRestarts()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 1);
        await FailAsync(breaker);
        clock.Advance(OpenDuration);

        await FailAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.Open);

        clock.Advance(OpenDuration - TimeSpan.FromSeconds(1));
        breaker.GetState(Key).Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(1));
        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);
    }

    [Fact]
    public async Task HalfOpen_LimitsConcurrentProbes_ToConfiguredCount()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 1);
        await FailAsync(breaker);
        clock.Advance(OpenDuration);

        var probeGate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = breaker.ExecuteAsync(Key, () => probeGate.Task);

        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);
        Func<Task> rejected = () => breaker.ExecuteAsync(Key, () => Task.FromResult(2));
        await rejected.Should().ThrowAsync<CircuitOpenException>();

        probeGate.SetResult(1);
        (await probe).Should().Be(1);
        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task HalfOpen_ReleasesProbeSlot_WhenProbeIsCancelled()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 1);
        await FailAsync(breaker);
        clock.Advance(OpenDuration);

        var cancelled = () => breaker.ExecuteAsync<int>(Key, () => throw new OperationCanceledException());
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);
        (await SucceedAsync(breaker)).Should().Be(1);
        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task Cancellation_DoesNotCountTowardFailureThreshold()
    {
        var (breaker, _) = Create(threshold: 2);

        for (var i = 0; i < 5; i++)
        {
            var cancelled = () => breaker.ExecuteAsync<int>(Key, () => throw new OperationCanceledException());
            await cancelled.Should().ThrowAsync<OperationCanceledException>();
        }

        breaker.GetState(Key).Should().Be(CircuitState.Closed);
    }

    [Fact]
    public async Task StaleCompletion_FromBeforeCircuitOpened_IsIgnoredWhenHalfOpen()
    {
        var (breaker, clock) = Create(threshold: 1, probes: 1);
        var slowGate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = breaker.ExecuteAsync(Key, () => slowGate.Task);

        await FailAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.Open);
        clock.Advance(OpenDuration);
        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen);

        slowGate.SetResult(1);
        (await slow).Should().Be(1);

        breaker.GetState(Key).Should().Be(CircuitState.HalfOpen,
            "a call admitted before the circuit opened must not count as a half-open probe success");
    }

    [Fact]
    public async Task ResultPredicate_CountsReturnedFailureAsFailure()
    {
        var (breaker, _) = Create(threshold: 2);

        for (var i = 0; i < 2; i++)
        {
            await breaker.ExecuteAsync(Key, () => Task.FromResult(-1), r => r < 0);
        }

        breaker.GetState(Key).Should().Be(CircuitState.Open);
    }

    [Fact]
    public async Task Keys_AreIsolated_FailuresOnOneKeyDoNotOpenAnother()
    {
        var (breaker, _) = Create(threshold: 1);

        await FailAsync(breaker, "inventory");

        breaker.GetState("inventory").Should().Be(CircuitState.Open);
        breaker.GetState("shipping").Should().Be(CircuitState.Closed);
        (await SucceedAsync(breaker, "shipping")).Should().Be(1);
    }

    [Fact]
    public async Task Reset_ClosesOpenCircuit_AndClearsFailureHistory()
    {
        var (breaker, _) = Create(threshold: 2);
        await FailAsync(breaker);
        await FailAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.Open);

        breaker.Reset(Key);

        breaker.GetState(Key).Should().Be(CircuitState.Closed);
        await FailAsync(breaker);
        breaker.GetState(Key).Should().Be(CircuitState.Closed, "failure history was cleared by Reset");
    }

    [Fact]
    public void Constructor_RejectsInvalidOptions()
    {
        var act = () => new CircuitBreakerService(new CircuitBreakerOptions { FailureThreshold = 0 });

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("FailureThreshold");
    }

    /// <summary>
    /// A time provider whose clock only moves when told to.
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => _now;

        /// <summary>
        /// Moves the clock forward by the specified amount.
        /// </summary>
        /// <param name="amount">The amount of time to advance.</param>
        public void Advance(TimeSpan amount) => _now += amount;
    }
}
