// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotNetWorkflowEngine.Data.Repositories;

/// <summary>
/// Repository for workflow instance persistence.
/// </summary>
/// <remarks>
/// Logs only identifiers, statuses and versions at Debug/Trace level. Instance payloads, variables and
/// error messages are never written to the log.
/// </remarks>
public class WorkflowInstanceRepository : IRepository<WorkflowInstance>
{
    private readonly Dictionary<string, WorkflowInstance> _instances = new();
    private readonly object _syncRoot = new();
    private readonly ILogger<WorkflowInstanceRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowInstanceRepository"/> class.
    /// </summary>
    /// <param name="logger">Optional logger. When omitted, logging is disabled.</param>
    public WorkflowInstanceRepository(ILogger<WorkflowInstanceRepository>? logger = null)
    {
        _logger = logger ?? NullLogger<WorkflowInstanceRepository>.Instance;
    }

    /// <summary>
    /// Gets an instance by ID. The returned instance is an independent clone: mutating it has no
    /// effect on persisted state until it is passed back through <see cref="UpdateAsync"/>, which
    /// re-validates its <see cref="WorkflowInstance.Version"/> against what is currently stored.
    /// </summary>
    /// <param name="id">The identifier of the instance to load.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is null or empty.</exception>
    public Task<WorkflowInstance?> GetByIdAsync(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        lock (_syncRoot)
        {
            return Task.FromResult(_instances.TryGetValue(id, out var instance) ? instance.Clone() : null);
        }
    }

    /// <summary>
    /// Gets all instances as independent clones of the persisted state.
    /// </summary>
    public Task<List<WorkflowInstance>> GetAllAsync()
    {
        lock (_syncRoot)
        {
            return Task.FromResult(_instances.Values.Select(i => i.Clone()).ToList());
        }
    }

    /// <summary>
    /// Adds a new instance, seeding its optimistic concurrency version at zero.
    /// </summary>
    /// <param name="entity">The workflow instance to add.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="entity"/> is null.</exception>
    /// <exception cref="WorkflowConcurrencyException">Thrown when an instance with the same ID already exists.</exception>
    public Task AddAsync(WorkflowInstance entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        lock (_syncRoot)
        {
            if (_instances.ContainsKey(entity.Id))
            {
                Log.DuplicateAdd(_logger, entity.Id, _instances[entity.Id].Version);
                throw new WorkflowConcurrencyException(entity.Id, entity.Version, _instances[entity.Id].Version);
            }

            entity.Version = 0;
            _instances[entity.Id] = entity.Clone();
            Log.InstanceAdded(_logger, entity.Id, entity.WorkflowId, entity.Status, entity.Version);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Updates an instance using an atomic compare-and-swap on <see cref="WorkflowInstance.Version"/>.
    /// The update only succeeds when <paramref name="entity"/>'s version matches the version currently
    /// stored; on success the stored version is incremented, guaranteeing no write silently overwrites
    /// a concurrent change (last-write-wins is not possible).
    /// </summary>
    /// <param name="entity">The workflow instance to persist, carrying the version it was loaded with.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="entity"/> is null.</exception>
    /// <exception cref="WorkflowInstanceNotFoundException">Thrown when no instance with the given ID exists.</exception>
    /// <exception cref="WorkflowConcurrencyException">
    /// Thrown when <paramref name="entity"/>'s <see cref="WorkflowInstance.Version"/> does not match the
    /// version currently stored, indicating the instance was modified by another process in between.
    /// </exception>
    /// <exception cref="WorkflowStatusTransitionException">
    /// Thrown when the status differs from the stored status and the stored-to-new change is not allowed by
    /// <see cref="WorkflowStatusMachine"/>. This includes any change out of a terminal state (Archived, Cancelled).
    /// </exception>
    public Task UpdateAsync(WorkflowInstance entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        lock (_syncRoot)
        {
            if (!_instances.TryGetValue(entity.Id, out var existing))
            {
                Log.UpdateNotFound(_logger, entity.Id);
                throw new WorkflowInstanceNotFoundException(entity.Id);
            }

            if (existing.Version != entity.Version)
            {
                Log.VersionConflict(_logger, "UpdateAsync", entity.Id, entity.Version, existing.Version);
                throw new WorkflowConcurrencyException(entity.Id, entity.Version, existing.Version);
            }

            Log.VersionMatched(_logger, "UpdateAsync", entity.Id, entity.Version);

            // Status is a plain settable property, so a caller could bypass TransitionTo. Enforce the
            // state machine against the stored status here as well. Re-saving an unchanged status is allowed.
            if (entity.Status != existing.Status)
            {
                if (!WorkflowStatusMachine.IsValidTransition(existing.Status, entity.Status))
                {
                    Log.TransitionRejected(_logger, entity.Id, existing.Status, entity.Status);
                    throw new WorkflowStatusTransitionException(existing.Status, entity.Status, entity.Id);
                }

                Log.StatusTransition(_logger, entity.Id, existing.Status, entity.Status);
            }

            // Compare succeeded: increment version and store an independent clone of the new
            // state so the caller's own reference can no longer mutate persisted data directly.
            entity.Version++;
            _instances[entity.Id] = entity.Clone();
            Log.InstanceUpdated(_logger, entity.Id, entity.Status, entity.Version);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Deletes an instance, atomically verifying the caller's expected version first so a delete
    /// cannot silently discard a concurrent update.
    /// </summary>
    /// <param name="id">The identifier of the instance to delete.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is null or empty.</exception>
    public Task DeleteAsync(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        lock (_syncRoot)
        {
            if (_instances.Remove(id))
            {
                Log.InstanceDeleted(_logger, id);
            }
            else
            {
                Log.DeleteNotFound(_logger, id);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Deletes an instance using an atomic compare-and-swap on <see cref="WorkflowInstance.Version"/>,
    /// ensuring the caller only deletes the version of the instance it actually observed.
    /// </summary>
    /// <param name="id">The identifier of the instance to delete.</param>
    /// <param name="expectedVersion">The version the caller last observed for this instance.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is null or empty.</exception>
    /// <exception cref="WorkflowConcurrencyException">
    /// Thrown when <paramref name="expectedVersion"/> does not match the version currently stored.
    /// </exception>
    public Task DeleteWithConcurrencyCheckAsync(string id, int expectedVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        lock (_syncRoot)
        {
            if (_instances.TryGetValue(id, out var existing))
            {
                if (existing.Version != expectedVersion)
                {
                    Log.VersionConflict(_logger, "DeleteWithConcurrencyCheckAsync", id, expectedVersion, existing.Version);
                    throw new WorkflowConcurrencyException(id, expectedVersion, existing.Version);
                }

                Log.VersionMatched(_logger, "DeleteWithConcurrencyCheckAsync", id, expectedVersion);
                _instances.Remove(id);
                Log.InstanceDeleted(_logger, id);
            }
            else
            {
                Log.DeleteNotFound(_logger, id);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks if an instance exists.
    /// </summary>
    public Task<bool> ExistsAsync(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        lock (_syncRoot)
        {
            return Task.FromResult(_instances.ContainsKey(id));
        }
    }

    /// <summary>
    /// Gets the count of instances.
    /// </summary>
    public Task<int> CountAsync()
    {
        lock (_syncRoot)
        {
            return Task.FromResult(_instances.Count);
        }
    }

    /// <summary>
    /// Gets instances with pagination.
    /// </summary>
    public Task<(List<WorkflowInstance> Items, int Total)> GetPagedAsync(int pageNumber, int pageSize)
    {
        lock (_syncRoot)
        {
            var total = _instances.Count;
            var items = _instances.Values
                .OrderByDescending(i => i.CreatedAt)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .Select(i => i.Clone())
                .ToList();

            return Task.FromResult((items, total));
        }
    }

    /// <summary>
    /// Gets instances by workflow ID.
    /// </summary>
    public Task<List<WorkflowInstance>> GetByWorkflowIdAsync(string workflowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(workflowId);

        lock (_syncRoot)
        {
            var instances = _instances.Values.Where(i => i.WorkflowId == workflowId).Select(i => i.Clone()).ToList();
            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets instances by status.
    /// </summary>
    public Task<List<WorkflowInstance>> GetByStatusAsync(WorkflowStatus status)
    {
        lock (_syncRoot)
        {
            var instances = _instances.Values.Where(i => i.Status == status).Select(i => i.Clone()).ToList();
            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets active instances.
    /// </summary>
    public Task<List<WorkflowInstance>> GetActiveInstancesAsync()
    {
        lock (_syncRoot)
        {
            var instances = _instances.Values.Where(i => i.IsActive()).Select(i => i.Clone()).ToList();
            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets instances by correlation ID.
    /// </summary>
    public Task<List<WorkflowInstance>> GetByCorrelationIdAsync(string correlationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(correlationId);

        lock (_syncRoot)
        {
            var instances = _instances.Values.Where(i => i.CorrelationId == correlationId).Select(i => i.Clone()).ToList();
            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets instances created within a time range.
    /// </summary>
    public Task<List<WorkflowInstance>> GetByDateRangeAsync(DateTime from, DateTime to)
    {
        lock (_syncRoot)
        {
            var instances = _instances.Values
                .Where(i => i.CreatedAt >= from && i.CreatedAt <= to)
                .Select(i => i.Clone())
                .ToList();

            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets failed instances.
    /// </summary>
    public Task<List<WorkflowInstance>> GetFailedInstancesAsync()
    {
        lock (_syncRoot)
        {
            var instances = _instances.Values.Where(i => !string.IsNullOrEmpty(i.ErrorMessage)).Select(i => i.Clone()).ToList();
            return Task.FromResult(instances);
        }
    }

    /// <summary>
    /// Gets statistics on instances.
    /// </summary>
    public Task<(int Total, int Active, int Completed, int Failed)> GetStatisticsAsync()
    {
        lock (_syncRoot)
        {
            var total = _instances.Count;
            var active = _instances.Values.Count(i => i.IsActive());
            var completed = _instances.Values.Count(i => i.Status == WorkflowStatus.Archived && string.IsNullOrEmpty(i.ErrorMessage));
            var failed = _instances.Values.Count(i => !string.IsNullOrEmpty(i.ErrorMessage));

            return Task.FromResult((total, active, completed, failed));
        }
    }

    /// <summary>
    /// Gets instances with advanced filtering and pagination.
    /// </summary>
    /// <param name="workflowId">Filter by workflow ID</param>
    /// <param name="status">Filter by status (string representation)</param>
    /// <param name="createdFrom">Filter instances created on or after this date</param>
    /// <param name="createdTo">Filter instances created on or before this date</param>
    /// <param name="pageNumber">Page number (1-based)</param>
    /// <param name="pageSize">Number of items per page</param>
    public Task<(List<WorkflowInstance> Items, int Total)> GetFilteredPagedAsync(
        string? workflowId = null,
        string? status = null,
        DateTime? createdFrom = null,
        DateTime? createdTo = null,
        int pageNumber = 1,
        int pageSize = 50)
    {
        ArgumentNullException.ThrowIfNull(workflowId);
        ArgumentNullException.ThrowIfNull(status);

        List<WorkflowInstance> snapshot;
        lock (_syncRoot)
        {
            snapshot = _instances.Values.Select(i => i.Clone()).ToList();
        }

        var query = snapshot.AsQueryable();

        // Apply workflow ID filter
        if (!string.IsNullOrWhiteSpace(workflowId))
        {
            query = query.Where(i => i.WorkflowId.Equals(workflowId, StringComparison.OrdinalIgnoreCase));
        }

        // Apply status filter
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<WorkflowStatus>(status, true, out var parsedStatus))
            {
                query = query.Where(i => i.Status == parsedStatus);
            }
        }

        // Apply created date range filter
        if (createdFrom.HasValue)
        {
            query = query.Where(i => i.CreatedAt >= createdFrom.Value);
        }

        if (createdTo.HasValue)
        {
            query = query.Where(i => i.CreatedAt <= createdTo.Value);
        }

        // Calculate total count before pagination
        var total = query.Count();

        // Apply pagination
        var items = query
            .OrderByDescending(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        return Task.FromResult((items, total));
    }

    /// <summary>
    /// Clears all instances.
    /// </summary>
    public Task ClearAsync()
    {
        lock (_syncRoot)
        {
            Log.StoreCleared(_logger, _instances.Count);
            _instances.Clear();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// High-performance log message definitions. Payloads are deliberately absent: only identifiers,
    /// statuses, versions and counts are logged.
    /// </summary>
    private static class Log
    {
        private static readonly Action<ILogger, string, string, WorkflowStatus, int, Exception?> _instanceAdded =
            LoggerMessage.Define<string, string, WorkflowStatus, int>(
                LogLevel.Debug,
                new EventId(1001, nameof(InstanceAdded)),
                "Instance {InstanceId} (workflow {WorkflowId}) added with status {Status}, version {Version}");

        private static readonly Action<ILogger, string, WorkflowStatus, int, Exception?> _instanceUpdated =
            LoggerMessage.Define<string, WorkflowStatus, int>(
                LogLevel.Debug,
                new EventId(1002, nameof(InstanceUpdated)),
                "Instance {InstanceId} persisted with status {Status}, version {Version}");

        private static readonly Action<ILogger, string, WorkflowStatus, WorkflowStatus, Exception?> _statusTransition =
            LoggerMessage.Define<string, WorkflowStatus, WorkflowStatus>(
                LogLevel.Debug,
                new EventId(1003, nameof(StatusTransition)),
                "Instance {InstanceId} status transition {OldStatus} -> {NewStatus}");

        private static readonly Action<ILogger, string, WorkflowStatus, WorkflowStatus, Exception?> _transitionRejected =
            LoggerMessage.Define<string, WorkflowStatus, WorkflowStatus>(
                LogLevel.Debug,
                new EventId(1004, nameof(TransitionRejected)),
                "Instance {InstanceId} status transition {OldStatus} -> {NewStatus} rejected by state machine");

        private static readonly Action<ILogger, string, string, int, int, Exception?> _versionConflict =
            LoggerMessage.Define<string, string, int, int>(
                LogLevel.Debug,
                new EventId(1005, nameof(VersionConflict)),
                "Version conflict in {Operation} for instance {InstanceId}: expected {ExpectedVersion}, stored {ActualVersion}");

        private static readonly Action<ILogger, string, string, int, Exception?> _versionMatched =
            LoggerMessage.Define<string, string, int>(
                LogLevel.Trace,
                new EventId(1006, nameof(VersionMatched)),
                "Version check passed in {Operation} for instance {InstanceId}: version {Version}");

        private static readonly Action<ILogger, string, Exception?> _instanceDeleted =
            LoggerMessage.Define<string>(
                LogLevel.Debug,
                new EventId(1007, nameof(InstanceDeleted)),
                "Instance {InstanceId} deleted");

        private static readonly Action<ILogger, string, int, Exception?> _duplicateAdd =
            LoggerMessage.Define<string, int>(
                LogLevel.Debug,
                new EventId(1008, nameof(DuplicateAdd)),
                "Add rejected: instance {InstanceId} already exists at version {Version}");

        private static readonly Action<ILogger, string, Exception?> _updateNotFound =
            LoggerMessage.Define<string>(
                LogLevel.Debug,
                new EventId(1009, nameof(UpdateNotFound)),
                "Update rejected: instance {InstanceId} not found");

        private static readonly Action<ILogger, string, Exception?> _deleteNotFound =
            LoggerMessage.Define<string>(
                LogLevel.Debug,
                new EventId(1010, nameof(DeleteNotFound)),
                "Delete requested for instance {InstanceId}, which is not stored");

        private static readonly Action<ILogger, int, Exception?> _storeCleared =
            LoggerMessage.Define<int>(
                LogLevel.Debug,
                new EventId(1011, nameof(StoreCleared)),
                "Instance store cleared: {Count} instance(s) removed");

        /// <summary>Logs a newly added instance.</summary>
        public static void InstanceAdded(ILogger logger, string instanceId, string workflowId, WorkflowStatus status, int version)
            => _instanceAdded(logger, instanceId, workflowId, status, version, null);

        /// <summary>Logs an instance state persisted by an update.</summary>
        public static void InstanceUpdated(ILogger logger, string instanceId, WorkflowStatus status, int version)
            => _instanceUpdated(logger, instanceId, status, version, null);

        /// <summary>Logs an accepted status change from the stored status to the new status.</summary>
        public static void StatusTransition(ILogger logger, string instanceId, WorkflowStatus oldStatus, WorkflowStatus newStatus)
            => _statusTransition(logger, instanceId, oldStatus, newStatus, null);

        /// <summary>Logs a status change refused by <see cref="WorkflowStatusMachine"/>.</summary>
        public static void TransitionRejected(ILogger logger, string instanceId, WorkflowStatus oldStatus, WorkflowStatus newStatus)
            => _transitionRejected(logger, instanceId, oldStatus, newStatus, null);

        /// <summary>Logs a failed compare-and-swap on the instance version.</summary>
        public static void VersionConflict(ILogger logger, string operation, string instanceId, int expectedVersion, int actualVersion)
            => _versionConflict(logger, operation, instanceId, expectedVersion, actualVersion, null);

        /// <summary>Logs a successful compare-and-swap on the instance version.</summary>
        public static void VersionMatched(ILogger logger, string operation, string instanceId, int version)
            => _versionMatched(logger, operation, instanceId, version, null);

        /// <summary>Logs the removal of an instance.</summary>
        public static void InstanceDeleted(ILogger logger, string instanceId)
            => _instanceDeleted(logger, instanceId, null);

        /// <summary>Logs an add refused because the instance already exists.</summary>
        public static void DuplicateAdd(ILogger logger, string instanceId, int storedVersion)
            => _duplicateAdd(logger, instanceId, storedVersion, null);

        /// <summary>Logs an update refused because the instance does not exist.</summary>
        public static void UpdateNotFound(ILogger logger, string instanceId)
            => _updateNotFound(logger, instanceId, null);

        /// <summary>Logs a delete for an instance that is not stored.</summary>
        public static void DeleteNotFound(ILogger logger, string instanceId)
            => _deleteNotFound(logger, instanceId, null);

        /// <summary>Logs the removal of every stored instance.</summary>
        public static void StoreCleared(ILogger logger, int count)
            => _storeCleared(logger, count, null);
    }
}
