// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Data.Repositories;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotNetWorkflowEngine.Tests;

/// <summary>
/// Tests for the Debug/Trace logging of <see cref="WorkflowInstanceRepository"/>: status transitions,
/// persistence operations and version conflicts, and the guarantee that payload data is never logged.
/// </summary>
public class WorkflowInstanceRepositoryLoggingTests
{
    private const string SecretPayload = "SECRET-PAYLOAD-7f3c";

    /// <summary>
    /// Verifies that an accepted status change is logged at Debug with the instance ID and both statuses.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenStatusChanges_LogsOldAndNewStatus()
    {
        var logger = new CapturingLogger();
        var repository = new WorkflowInstanceRepository(logger);
        var instance = new WorkflowInstance("workflow-log-transition");
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Active);
        await repository.UpdateAsync(loaded);

        var entry = logger.Entries.Should().ContainSingle(e => e.Message.Contains("status transition")).Subject;
        entry.Level.Should().Be(LogLevel.Debug);
        entry.Message.Should().Contain(instance.Id).And.Contain("Draft").And.Contain("Active");
    }

    /// <summary>
    /// Verifies that a rejected status change is logged before the exception is thrown.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenTransitionRejected_LogsRejection()
    {
        var logger = new CapturingLogger();
        var repository = new WorkflowInstanceRepository(logger);
        var instance = new WorkflowInstance("workflow-log-rejected") { Status = WorkflowStatus.Active };
        await repository.AddAsync(instance);

        var forged = (await repository.GetByIdAsync(instance.Id))!;
        forged.Status = WorkflowStatus.Draft;

        var act = async () => await repository.UpdateAsync(forged);

        await act.Should().ThrowAsync<WorkflowStatusTransitionException>();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("rejected by state machine"));
    }

    /// <summary>
    /// Verifies that a stale-version write is logged at Debug with the expected and stored versions.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_WhenVersionStale_LogsConflictWithVersions()
    {
        var logger = new CapturingLogger();
        var repository = new WorkflowInstanceRepository(logger);
        var instance = new WorkflowInstance("workflow-log-conflict");
        await repository.AddAsync(instance);

        var stale = (await repository.GetByIdAsync(instance.Id))!;
        var fresh = (await repository.GetByIdAsync(instance.Id))!;
        await repository.UpdateAsync(fresh);

        var act = async () => await repository.UpdateAsync(stale);

        await act.Should().ThrowAsync<WorkflowConcurrencyException>();
        var entry = logger.Entries.Should().ContainSingle(e => e.Message.Contains("Version conflict")).Subject;
        entry.Level.Should().Be(LogLevel.Debug);
        entry.Message.Should().Contain("expected 0").And.Contain("stored 1");
    }

    /// <summary>
    /// Verifies that the successful compare-and-swap is traced and persistence operations are logged.
    /// </summary>
    [Fact]
    public async Task Persistence_WhenWritesSucceed_LogsTraceAndDebugEntries()
    {
        var logger = new CapturingLogger();
        var repository = new WorkflowInstanceRepository(logger);
        var instance = new WorkflowInstance("workflow-log-persist");
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        await repository.UpdateAsync(loaded);
        await repository.DeleteWithConcurrencyCheckAsync(instance.Id, loaded.Version);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Trace && e.Message.Contains("Version check passed in UpdateAsync"));
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("added with status"));
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("persisted with status"));
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("deleted") && e.Message.Contains(instance.Id));
    }

    /// <summary>
    /// Verifies that payload data (error messages, variables) never appears in any log entry.
    /// </summary>
    [Fact]
    public async Task Logging_NeverContainsPayloadData()
    {
        var logger = new CapturingLogger();
        var repository = new WorkflowInstanceRepository(logger);
        var instance = new WorkflowInstance("workflow-log-payload") { ErrorMessage = SecretPayload };
        await repository.AddAsync(instance);

        var loaded = (await repository.GetByIdAsync(instance.Id))!;
        loaded.TransitionTo(WorkflowStatus.Active);
        await repository.UpdateAsync(loaded);

        var stale = new WorkflowInstance("workflow-log-payload-stale") { Id = instance.Id, ErrorMessage = SecretPayload };
        var act = async () => await repository.UpdateAsync(stale);
        await act.Should().ThrowAsync<WorkflowConcurrencyException>();

        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Should().NotContain(e => e.Message.Contains(SecretPayload));
    }

    /// <summary>
    /// Verifies that a repository created without a logger runs without throwing.
    /// </summary>
    [Fact]
    public async Task Constructor_WithoutLogger_UsesNullLogger()
    {
        var repository = new WorkflowInstanceRepository();
        var instance = new WorkflowInstance("workflow-log-null");

        await repository.AddAsync(instance);

        (await repository.ExistsAsync(instance.Id)).Should().BeTrue();
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger<WorkflowInstanceRepository>
    {
        public List<LogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }
}
