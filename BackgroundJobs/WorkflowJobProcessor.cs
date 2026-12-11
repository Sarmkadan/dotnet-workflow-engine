// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using DotNetWorkflowEngine.Services;

namespace DotNetWorkflowEngine.BackgroundJobs;

/// <summary>
/// Background worker that processes pending workflow jobs from a queue.
/// Executes workflow instances asynchronously without blocking the main
/// request/response cycle. Includes automatic retry and error handling.
/// </summary>
public interface IWorkflowJobProcessor
{
    /// <summary>
    /// Enqueues a workflow instance for execution.
    /// </summary>
    Task EnqueueAsync(WorkflowJob job);

    /// <summary>
    /// Gets the count of pending jobs in the queue.
    /// </summary>
    Task<int> GetPendingCountAsync();

    /// <summary>
    /// Gets statistics about processed jobs.
    /// </summary>
    Task<JobProcessorStats> GetStatsAsync();
}

/// <summary>
/// Represents a workflow job to be executed in the background.
/// </summary>
public class WorkflowJob
{
    /// <summary>
    /// Gets or sets the unique identifier of the job.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// Gets or sets the identifier of the workflow definition to execute.
    /// </summary>
    public string? WorkflowId { get; set; }

    /// <summary>
    /// Gets or sets the identifier of the workflow instance created for this job.
    /// </summary>
    public string? InstanceId { get; set; }

    /// <summary>
    /// Gets or sets the input data passed to the workflow instance.
    /// </summary>
    public Dictionary<string, object>? InputData { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when the job was created.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets the UTC timestamp before which the job should not be processed.
    /// </summary>
    public DateTime? ScheduledFor { get; set; }

    /// <summary>
    /// Gets or sets the number of times the job has been retried.
    /// </summary>
    public int RetryCount { get; set; }

    /// <summary>
    /// Gets or sets the priority of the job. Valid values: high, normal, low.
    /// </summary>
    public string? Priority { get; set; } = "normal"; // high, normal, low
}

/// <summary>
/// Statistics about job processing.
/// </summary>
public class JobProcessorStats
{
    /// <summary>
    /// Gets or sets the total number of jobs successfully processed.
    /// </summary>
    public int TotalProcessed { get; set; }

    /// <summary>
    /// Gets or sets the total number of jobs that failed permanently.
    /// </summary>
    public int TotalFailed { get; set; }

    /// <summary>
    /// Gets or sets the total number of jobs that were retried.
    /// </summary>
    public int TotalRetried { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp of the last successfully processed job.
    /// </summary>
    public DateTime? LastProcessedAt { get; set; }

    /// <summary>
    /// Gets or sets the average processing time of successfully processed jobs.
    /// </summary>
    public TimeSpan AvgProcessingTime { get; set; }
}

/// <summary>
/// Background job processor service using a queue-based approach.
/// Runs continuously processing jobs in the background.
/// </summary>
public class WorkflowJobProcessor : BackgroundService, IWorkflowJobProcessor
{
    /// <summary>
    /// Maximum number of attempts per job before it is marked as permanently failed.
    /// </summary>
    private const int MaxRetries = 3;

    /// <summary>
    /// Delay between queue polling iterations, in milliseconds.
    /// </summary>
    private const int QueuePollIntervalMs = 100;

    /// <summary>
    /// Base of the exponential backoff, in seconds: delay = base ^ retryCount.
    /// </summary>
    private const double RetryBackoffBaseSeconds = 2;

    // Ordered by when a job becomes due, then by priority rank. The earliest due job is always at the top,
    // so a job scheduled in the future can never hide a job that is already due.
    private readonly PriorityQueue<WorkflowJob, (DateTime DueAt, int PriorityRank)> _jobQueue = new();
    private readonly ILogger<WorkflowJobProcessor> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly JobProcessorStats _stats = new();
    private readonly object _queueLock = new();
    private readonly object _statsLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowJobProcessor"/> class.
    /// </summary>
    /// <param name="logger">The logger used to record processing activity.</param>
    /// <param name="serviceProvider">The service provider used to resolve workflow services.</param>
    public WorkflowJobProcessor(
        ILogger<WorkflowJobProcessor> logger,
        IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Enqueues a job for processing.
    /// </summary>
    public Task EnqueueAsync(WorkflowJob job)
    {
        if (job == null)
            throw new ArgumentNullException(nameof(job));

        job.Id = job.Id ?? Guid.NewGuid().ToString();

        lock (_queueLock)
        {
            _jobQueue.Enqueue(job, (job.ScheduledFor ?? job.CreatedAt, GetPriorityRank(job.Priority)));
            _logger.LogInformation(
                "Job enqueued: {JobId} for workflow {WorkflowId}. Queue depth: {QueueCount}",
                job.Id,
                job.WorkflowId,
                _jobQueue.Count);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Gets the number of pending jobs.
    /// </summary>
    public Task<int> GetPendingCountAsync()
    {
        lock (_queueLock)
        {
            return Task.FromResult(_jobQueue.Count);
        }
    }

    /// <summary>
    /// Gets processor statistics.
    /// </summary>
    public Task<JobProcessorStats> GetStatsAsync()
    {
        lock (_statsLock)
        {
            return Task.FromResult(new JobProcessorStats
            {
                TotalProcessed = _stats.TotalProcessed,
                TotalFailed = _stats.TotalFailed,
                TotalRetried = _stats.TotalRetried,
                LastProcessedAt = _stats.LastProcessedAt,
                AvgProcessingTime = _stats.AvgProcessingTime
            });
        }
    }

    /// <summary>
    /// Main background processing loop. Continuously polls the queue
    /// and processes jobs with delay between iterations.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Workflow job processor started");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ProcessDueJobsAsync();
                await Task.Delay(QueuePollIntervalMs, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Workflow job processor stopping");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fatal error in workflow job processor");
            throw;
        }
    }

    /// <summary>
    /// Maps a job priority to a sort rank: lower values run first.
    /// </summary>
    private static int GetPriorityRank(string? priority)
    {
        return priority?.ToLowerInvariant() switch
        {
            "high" => 0,
            "low" => 2,
            _ => 1
        };
    }

    /// <summary>
    /// Removes every job that is due at the current time and processes them. Jobs due in the same tick
    /// run in priority order. Jobs scheduled for later stay in the queue and do not delay due jobs.
    /// </summary>
    private async Task ProcessDueJobsAsync()
    {
        var now = DateTime.UtcNow;
        var dueJobs = new List<WorkflowJob>();

        lock (_queueLock)
        {
            while (_jobQueue.TryPeek(out _, out var key) && key.DueAt <= now
                && _jobQueue.TryDequeue(out var job, out _))
            {
                dueJobs.Add(job);
            }
        }

        foreach (var job in dueJobs.OrderBy(j => GetPriorityRank(j.Priority)))
        {
            await ProcessJobAsync(job);
        }
    }

    /// <summary>
    /// Executes one job. The first attempt creates an instance seeded with the job's input data;
    /// retries resume that same instance.
    /// </summary>
    private async Task ProcessJobAsync(WorkflowJob job)
    {
        try
        {
            var startTime = DateTime.UtcNow;
            _logger.LogInformation("Processing job: {JobId}", job.Id);

            if (string.IsNullOrWhiteSpace(job.WorkflowId))
                throw new InvalidOperationException($"Job '{job.Id}' has no workflow ID to execute");

            var executionService = _serviceProvider.GetRequiredService<WorkflowExecutionService>();
            if (job.InstanceId == null)
            {
                var instance = executionService.CreateInstance(job.WorkflowId, initiatedBy: "WorkflowJobProcessor");
                job.InstanceId = instance.Id;

                if (job.InputData != null)
                {
                    foreach (var kvp in job.InputData)
                        instance.SetContextVariable(kvp.Key, kvp.Value);
                }

                await executionService.StartAsync(instance.Id);
            }
            else
            {
                await executionService.ResumeInstanceAsync(job.InstanceId);
            }

            var processingTime = DateTime.UtcNow - startTime;
            lock (_statsLock)
            {
                _stats.TotalProcessed++;
                _stats.LastProcessedAt = DateTime.UtcNow;

                // Update average processing time
                _stats.AvgProcessingTime = TimeSpan.FromMilliseconds(
                    (_stats.AvgProcessingTime.TotalMilliseconds * (_stats.TotalProcessed - 1) + processingTime.TotalMilliseconds)
                    / _stats.TotalProcessed);
            }

            _logger.LogInformation(
                "Job completed: {JobId} in {ProcessingTime}ms",
                job.Id,
                processingTime.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing job: {JobId}", job.Id);

            job.RetryCount++;
            if (job.RetryCount < MaxRetries)
            {
                lock (_statsLock)
                    _stats.TotalRetried++;

                // Exponential backoff: delay before retry
                job.ScheduledFor = DateTime.UtcNow.AddSeconds(Math.Pow(RetryBackoffBaseSeconds, job.RetryCount));
                await EnqueueAsync(job);
                _logger.LogWarning(
                    "Job {JobId} re-queued for retry {RetryCount}/{MaxRetries}",
                    job.Id,
                    job.RetryCount,
                    MaxRetries);
            }
            else
            {
                lock (_statsLock)
                    _stats.TotalFailed++;

                _logger.LogError(
                    "Job {JobId} failed after {RetryCount} retries",
                    job.Id,
                    job.RetryCount);
            }
        }
    }
}
