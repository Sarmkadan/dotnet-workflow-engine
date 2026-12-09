// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===================================================================

using System.Threading;
using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Exceptions;
using DotNetWorkflowEngine.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Services;

/// <summary>
/// Service for executing activities and managing activity handlers.
/// </summary>
/// <remarks>
/// Each call to <see cref="ExecuteAsync"/> produces one <see cref="System.Diagnostics.Activity"/> span on the
/// <see cref="ActivitySourceName"/> source, named <see cref="StepSpanName"/>. The span carries the tags
/// <see cref="StepIdTag"/>, <see cref="StepAttemptTag"/> and <see cref="StepOutcomeTag"/>. Subscribe with an
/// <see cref="System.Diagnostics.ActivityListener"/> or an OpenTelemetry <c>AddSource(ActivitySourceName)</c> call.
/// </remarks>
public class ActivityService
{
    /// <summary>
    /// Name of the <see cref="System.Diagnostics.ActivitySource"/> used for step spans.
    /// </summary>
    public const string ActivitySourceName = "DotNetWorkflowEngine";

    /// <summary>
    /// Name of the span created for each step execution.
    /// </summary>
    public const string StepSpanName = "workflow.step.execute";

    /// <summary>
    /// Span tag holding the step (activity) identifier.
    /// </summary>
    public const string StepIdTag = "workflow.step.id";

    /// <summary>
    /// Span tag holding the attempt number the step finished on (1-based; 0 when rejected before any attempt).
    /// </summary>
    public const string StepAttemptTag = "workflow.step.attempt";

    /// <summary>
    /// Span tag holding the step outcome: the <see cref="ActivityStatus"/> name, <c>Rejected</c> when the circuit is open,
    /// or <c>Failed</c> when the call throws.
    /// </summary>
    public const string StepOutcomeTag = "workflow.step.outcome";

    private static readonly System.Diagnostics.ActivitySource StepActivitySource = new(ActivitySourceName);

    private readonly Dictionary<string, IActivityHandler> _handlers = new();
    private readonly RetryPolicyService _retryPolicyService;
    private readonly CircuitBreakerService? _circuitBreaker;
    private readonly ILogger<ActivityService> _logger;

    /// <summary>
    /// Interface for activity handlers.
    /// </summary>
    public interface IActivityHandler
    {
        /// <summary>
        /// Executes the activity handler.
        /// </summary>
        /// <param name="activity">The activity to execute.</param>
        /// <param name="context">The execution context.</param>
        /// <returns>A task representing the asynchronous operation, returning the handler output keyed by name.</returns>
        Task<Dictionary<string, object?>> ExecuteAsync(Activity activity, ExecutionContext context);
    }

    /// <summary>
    /// Initializes the activity service.
    /// </summary>
    /// <param name="retryPolicyService">The retry policy service used to build retry configurations.</param>
    /// <param name="circuitBreaker">
    /// The optional circuit breaker that guards handler invocations, keyed by <see cref="Activity.HandlerType"/>.
    /// When <see langword="null"/>, activities execute without circuit protection.
    /// </param>
    /// <param name="logger">
    /// The optional logger. Retries are logged at warning level; final failures and timeouts at error level.
    /// When <see langword="null"/>, nothing is logged.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when retry policy service is null.</exception>
    public ActivityService(
        RetryPolicyService retryPolicyService,
        CircuitBreakerService? circuitBreaker = null,
        ILogger<ActivityService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(retryPolicyService);

        _retryPolicyService = retryPolicyService;
        _circuitBreaker = circuitBreaker;
        _logger = logger ?? NullLogger<ActivityService>.Instance;
    }

    /// <summary>
    /// Registers a handler for a specific activity type.
    /// </summary>
    /// <param name="handlerType">The activity type to register the handler for.</param>
    /// <param name="handler">The handler instance to register.</param>
    /// <exception cref="ArgumentNullException">Thrown when handler is null.</exception>
    public void RegisterHandler(string handlerType, IActivityHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handlerType);
        ArgumentNullException.ThrowIfNull(handler);

        if (string.IsNullOrWhiteSpace(handlerType))
            throw new ArgumentException("Handler type cannot be null or empty", nameof(handlerType));

        _handlers[handlerType] = handler;
    }

    /// <summary>
    /// Executes an activity with its configured retry policy.
    /// </summary>
    /// <param name="activity">The activity to execute.</param>
    /// <param name="context">The execution context.</param>
    /// <returns>A task representing the asynchronous operation, returning the <see cref="ActivityResult"/>.</returns>
    /// <remarks>
    /// <see cref="Activity.TimeoutSeconds"/> is a per-attempt budget, not a budget for the whole call.
    /// Each attempt starts its own window of <c>TimeoutSeconds</c>; retry delays are not counted against any window.
    /// <para>
    /// A timed-out attempt is terminal: the result is <see cref="ActivityStatus.Timeout"/> and no further attempts
    /// are made, even when <see cref="Activity.MaxRetries"/> allows more. Only exceptions thrown by the handler are retried.
    /// </para>
    /// <para>
    /// The total run time is therefore bounded above by <c>attempts * TimeoutSeconds</c> plus the sum of retry delays,
    /// where <c>attempts</c> is the number of attempts the retry policy allows. The bound is reached only when every
    /// attempt fails with an exception close to the timeout. A single timeout ends the call immediately.
    /// This method has no overall deadline; callers that need one must impose it themselves, for example with
    /// <c>ExecuteAsync(...).WaitAsync(timeout)</c>.
    /// </para>
    /// <para>
    /// The handler is not given a cancellation token. When an attempt times out, the call returns without
    /// waiting for the handler, so the handler's work may keep running after the result is returned.
    /// </para>
    /// <para>
    /// When a circuit breaker is configured, it sits outside the retry loop: an open circuit rejects the activity
    /// before any attempt is made, and the whole retry sequence counts as one outcome (a final failure or timeout
    /// is one failure, regardless of how many attempts were made).
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="activity"/> or <paramref name="context"/> is null.</exception>
    /// <exception cref="ValidationException">Thrown if activity validation fails.</exception>
    /// <exception cref="ActivityException">
    /// Thrown if execution fails after all retries, or if the handler's circuit is open and the call is rejected.
    /// </exception>
    public virtual async Task<ActivityResult> ExecuteAsync(Activity activity, ExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(activity.Id))
            throw new ValidationException("Activity ID cannot be empty", "INVALID_ACTIVITY_ID", "Activity");

        if (!activity.Validate(out var errors))
        {
            throw new ValidationException("Invalid activity configuration", errors, activity.Name);
        }

        var retryConfig = BuildRetryConfig(activity);

        // Tags are passed at creation so listeners and samplers see the step id from ActivityStarted onward.
        using var span = StepActivitySource.StartActivity(
            name: StepSpanName,
            kind: System.Diagnostics.ActivityKind.Internal,
            tags: new System.Diagnostics.ActivityTagsCollection { { StepIdTag, activity.Id } });

        try
        {
            var result = await ExecuteGuardedAsync(activity, context, retryConfig);

            span?.SetTag(StepAttemptTag, result.AttemptNumber);
            span?.SetTag(StepOutcomeTag, result.Status.ToString());
            if (result.Status == ActivityStatus.Timeout)
            {
                span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "Step timed out");
            }

            return result;
        }
        catch (Exception ex)
        {
            var attempt = ex is ActivityException activityEx ? activityEx.AttemptNumber : 0;
            var rejected = ex is ActivityException { InnerException: CircuitOpenException };

            span?.SetTag(StepAttemptTag, attempt);
            span?.SetTag(StepOutcomeTag, rejected ? "Rejected" : "Failed");
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Runs the activity through the circuit breaker (when it applies) and then its retry loop.
    /// </summary>
    private async Task<ActivityResult> ExecuteGuardedAsync(Activity activity, ExecutionContext context, Models.RetryPolicyConfig retryConfig)
    {
        if (_circuitBreaker is null || !IsCircuitGuarded(activity, context))
        {
            return await ExecuteWithRetriesAsync(activity, context, retryConfig);
        }

        try
        {
            return await _circuitBreaker.ExecuteAsync(
                activity.HandlerType!,
                () => ExecuteWithRetriesAsync(activity, context, retryConfig),
                static result => result.Status is ActivityStatus.Failed or ActivityStatus.Timeout);
        }
        catch (CircuitOpenException ex)
        {
            throw new ActivityException(ex.Message, activity.Id, 0, context.CorrelationId, ex);
        }
    }

    /// <summary>
    /// Determines whether an activity invokes a registered handler and therefore must pass through the circuit breaker.
    /// Gateways, skipped activities, and activities without a registered handler bypass the breaker so they neither
    /// consume a half-open probe slot nor count as target failures.
    /// </summary>
    private bool IsCircuitGuarded(Activity activity, ExecutionContext context) =>
        !activity.IsGateway()
        && activity.RequiresHandler()
        && !string.IsNullOrEmpty(activity.HandlerType)
        && _handlers.ContainsKey(activity.HandlerType)
        && (activity.ConditionExpression is null || EvaluateCondition(activity.ConditionExpression, context));

    /// <summary>
    /// Runs the activity's attempts under its retry policy until it succeeds, is skipped, times out, or exhausts retries.
    /// </summary>
    private async Task<ActivityResult> ExecuteWithRetriesAsync(Activity activity, ExecutionContext context, Models.RetryPolicyConfig retryConfig)
    {
        var result = new ActivityResult(activity.Id);

        int attemptNumber = 0;
        while (attemptNumber < retryConfig.MaxAttempts)
        {
            attemptNumber++;
            result.AttemptNumber = attemptNumber;
            result.TotalAttempts = retryConfig.MaxAttempts;

            try
            {
                // Handle gateways without handlers
                if (activity.IsGateway())
                {
                    HandleGateway(activity, context, result);
                    return result;
                }

                // Check for conditional skip
                if (activity.ConditionExpression != null && !EvaluateCondition(activity.ConditionExpression, context))
                {
                    result.SetSkipped("Conditional expression evaluated to false");
                    return result;
                }

                // Execute activity handler
                if (!activity.RequiresHandler())
                {
                    result.SetSuccess(new Dictionary<string, object?>());
                    return result;
                }

                if (string.IsNullOrEmpty(activity.HandlerType) || !_handlers.TryGetValue(activity.HandlerType, out var handler))
                {
                    throw new ActivityException($"No handler registered for type '{activity.HandlerType}'", activity.Id);
                }

                context.ActivityId = activity.Id;

                // Enforce timeout if configured
                if (activity.TimeoutSeconds > 0)
                {
                    using var cts = new CancellationTokenSource();
                    cts.CancelAfter(TimeSpan.FromSeconds(activity.TimeoutSeconds));

                    try
                    {
                        var output = await handler.ExecuteAsync(activity, context).WaitAsync(cts.Token);
                        result.SetSuccess(output);
                        return result;
                    }
                    catch (OperationCanceledException)
                    {
                        // Timeouts are terminal: the attempt's window is spent, so the call returns without retrying.
                        result.SetTimeout();
                        _logger.LogError(
                            "Activity {ActivityId} timed out after {TimeoutSeconds}s on attempt {Attempt}/{MaxAttempts}",
                            activity.Id, activity.TimeoutSeconds, attemptNumber, retryConfig.MaxAttempts);
                        return result;
                    }
                }
                else
                {
                    var output = await handler.ExecuteAsync(activity, context);
                    result.SetSuccess(output);
                    return result;
                }
            }
            catch (Exception ex)
            {
                result.SetFailure(ex.Message, ex.StackTrace);

                // Check if we should retry
                if (!retryConfig.ShouldRetry(attemptNumber, ex.GetType().Name))
                {
                    var message = attemptNumber >= retryConfig.MaxAttempts
                        ? $"Activity '{activity.Id}' failed after {attemptNumber} attempt(s), retry attempts exhausted: {ex.Message}"
                        : $"Activity '{activity.Id}' failed after {attemptNumber} attempt(s): {ex.Message}";

                    _logger.LogError(
                        ex,
                        "Activity {ActivityId} failed on attempt {Attempt}/{MaxAttempts}; no retries left",
                        activity.Id, attemptNumber, retryConfig.MaxAttempts);

                    throw new ActivityException(
                        message,
                        activity.Id,
                        attemptNumber,
                        context.CorrelationId,
                        ex
                    );
                }

                // Wait before retry
                var delayMs = retryConfig.CalculateDelayMs(attemptNumber);
                _logger.LogWarning(
                    ex,
                    "Activity {ActivityId} attempt {Attempt}/{MaxAttempts} failed with {ExceptionType}; retrying in {DelayMs} ms",
                    activity.Id, attemptNumber, retryConfig.MaxAttempts, ex.GetType().Name, delayMs);
                await Task.Delay(delayMs);
            }
        }

        _logger.LogError(
            "Activity {ActivityId} exhausted all {MaxAttempts} retry attempts",
            activity.Id, retryConfig.MaxAttempts);

        throw new ActivityException(
            $"Activity '{activity.Id}' exhausted all retry attempts",
            activity.Id,
            attemptNumber,
            context.CorrelationId
        );
    }

    /// <summary>
    /// Handles gateway activities (fork/join).
    /// </summary>
    private void HandleGateway(Activity activity, ExecutionContext context, ActivityResult result)
    {
        result.SetSuccess(new Dictionary<string, object?>());
    }

    /// <summary>
    /// Evaluates a condition expression.
    /// </summary>
    private bool EvaluateCondition(string expression, ExecutionContext context)
    {
        if (string.IsNullOrEmpty(expression))
            return true;

        if (expression == "true")
            return true;
        if (expression == "false")
            return false;

        // Check if it's a variable reference
        if (expression.StartsWith("${") && expression.EndsWith("}"))
        {
            var varName = expression.Substring(2, expression.Length - 3);
            var value = context.GetVariable(varName);
            return value is true or 1 or "true";
        }

        return true;
    }

    /// <summary>
    /// Builds retry configuration from activity settings.
    /// </summary>
    private Models.RetryPolicyConfig BuildRetryConfig(Activity activity)
    {
        if (activity == null)
            throw new ArgumentNullException(nameof(activity));

        var config = activity.RetryPolicy switch
        {
            RetryPolicy.FixedDelay => Models.RetryPolicyConfig.CreateFixedDelay(
                activity.MaxRetries,
                Constants.WorkflowConstants.DefaultRetryDelayMs
            ),
            RetryPolicy.ExponentialBackoff => Models.RetryPolicyConfig.CreateExponentialBackoff(
                activity.MaxRetries,
                Constants.WorkflowConstants.DefaultRetryDelayMs,
                Constants.WorkflowConstants.MaxBackoffDelayMs
            ),
            RetryPolicy.LinearBackoff => Models.RetryPolicyConfig.CreateFixedDelay(
                activity.MaxRetries,
                Constants.WorkflowConstants.DefaultRetryDelayMs
            ),
            _ => Models.RetryPolicyConfig.CreateNoRetry()
        };

        return config;
    }

    /// <summary>
    /// Gets all registered handlers.
    /// </summary>
    /// <returns>A list of registered handler type names.</returns>
    public List<string> GetRegisteredHandlerTypes()
    {
        return _handlers.Keys.ToList();
    }

    /// <summary>
    /// Validates activity before execution.
    /// </summary>
    /// <param name="activity">The activity to validate.</param>
    /// <param name="errors">Output list of validation errors if validation fails.</param>
    /// <returns>True if the activity is valid, false otherwise.</returns>
    public bool ValidateActivity(Activity activity, out List<string> errors)
    {
        if (activity == null)
        {
            errors = new List<string> { "Activity cannot be null" };
            return false;
        }

        return activity.Validate(out errors);
    }
}
