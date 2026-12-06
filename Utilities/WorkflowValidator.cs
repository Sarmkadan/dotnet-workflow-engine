// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetWorkflowEngine.Enums;
using DotNetWorkflowEngine.Models;
using DotNetWorkflowEngine.Utilities;

namespace DotNetWorkflowEngine.Utilities;

/// <summary>
/// Comprehensive workflow validation utility.
/// </summary>
public class WorkflowValidator
{
    /// <summary>
    /// Validates a complete workflow definition.
    /// </summary>
    /// <param name="workflow">The workflow definition to validate.</param>
    /// <returns>A result containing any validation errors and warnings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="workflow"/> is <see langword="null"/>.</exception>
    public static ValidationResult ValidateWorkflow(Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var result = new ValidationResult();

        // Basic validation
        if (string.IsNullOrWhiteSpace(workflow.Id))
            result.AddError("Workflow ID is required");

        if (string.IsNullOrWhiteSpace(workflow.Name))
            result.AddError("Workflow name is required");

        if (workflow.Activities.Count == 0)
            result.AddError("Workflow must have at least one activity");

        // Validate duplicate activity IDs
        ValidateDuplicateActivityIds(workflow, result);

        // Validate activities
        foreach (var activity in workflow.Activities)
        {
            var activityErrors = ValidateActivity(activity);
            if (!activityErrors.IsValid)
            {
                result.AddError($"Invalid activity '{activity.Id}': {string.Join(", ", activityErrors.Errors)}");
            }

            // Validate activity expression
            ValidateActivityExpression(activity, result);
        }

        // Validate transitions
        foreach (var transition in workflow.Transitions)
        {
            var transitionErrors = ValidateTransition(transition, workflow);
            if (!transitionErrors.IsValid)
            {
                result.AddError($"Invalid transition '{transition.Id}': {string.Join(", ", transitionErrors.Errors)}");
            }

            // Validate transition expression
            ValidateTransitionExpression(transition, workflow, result);
        }

        // Validate start and end activities
        if (!string.IsNullOrEmpty(workflow.StartActivityId))
        {
            if (!workflow.Activities.Any(a => a.Id == workflow.StartActivityId))
                result.AddError($"Start activity '{workflow.StartActivityId}' not found");
        }
        else
        {
            result.AddWarning("No start activity defined");
        }

        if (!string.IsNullOrEmpty(workflow.EndActivityId))
        {
            if (!workflow.Activities.Any(a => a.Id == workflow.EndActivityId))
                result.AddError($"End activity '{workflow.EndActivityId}' not found");
        }

        // Validate connectivity
        ValidateConnectivity(workflow, result);

        // Validate cycles (without explicit loop constructs)
        ValidateCycles(workflow, result);

        // Validate all transitions reference existing activities
        ValidateTransitionReferences(workflow, result);

        return result;
    }

    /// <summary>
    /// Validates an activity definition.
    /// </summary>
    /// <param name="activity">The activity definition to validate.</param>
    /// <returns>A result containing any validation errors and warnings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="activity"/> is <see langword="null"/>.</exception>
    public static ValidationResult ValidateActivity(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        var result = new ValidationResult();

        if (string.IsNullOrWhiteSpace(activity.Id))
            result.AddError("Activity ID is required");

        if (string.IsNullOrWhiteSpace(activity.Name))
            result.AddError("Activity name is required");

        if (activity.TimeoutSeconds <= 0)
            result.AddError("Timeout must be greater than zero");

        if (activity.MaxRetries < 0)
            result.AddError("MaxRetries cannot be negative");

        if (activity.MaxRetries > 0 && activity.RetryPolicy == RetryPolicy.NoRetry)
            result.AddWarning("MaxRetries is set but RetryPolicy is NoRetry");

        if (!activity.IsGateway() && activity.RequiresHandler())
        {
            if (string.IsNullOrEmpty(activity.HandlerType))
                result.AddWarning($"Activity '{activity.Id}' requires a handler but none is specified");
        }

        return result;
    }

    /// <summary>
    /// Validates a transition.
    /// </summary>
    /// <param name="transition">The transition to validate.</param>
    /// <param name="workflow">The workflow containing the transition and its referenced activities.</param>
    /// <returns>A result containing any validation errors and warnings.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="transition"/> or <paramref name="workflow"/> is <see langword="null"/>.
    /// </exception>
    public static ValidationResult ValidateTransition(Transition transition, Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(workflow);
        var result = new ValidationResult();

        if (string.IsNullOrWhiteSpace(transition.FromActivityId))
            result.AddError("From activity is required");

        if (string.IsNullOrWhiteSpace(transition.ToActivityId))
            result.AddError("To activity is required");

        if (transition.FromActivityId == transition.ToActivityId)
            result.AddWarning("Transition points to the same activity (self-loop)");

        if (!workflow.Activities.Any(a => a.Id == transition.FromActivityId))
            result.AddError($"From activity '{transition.FromActivityId}' not found in workflow");

        if (!workflow.Activities.Any(a => a.Id == transition.ToActivityId))
            result.AddError($"To activity '{transition.ToActivityId}' not found in workflow");

        // Validate duplicate transition IDs
        if (workflow.Transitions.Count(t => t.Id == transition.Id) > 1)
            result.AddError($"Duplicate transition ID '{transition.Id}'");

        return result;
    }

    /// <summary>
    /// Validates workflow connectivity and reachability.
    /// </summary>
    private static void ValidateConnectivity(Workflow workflow, ValidationResult result)
    {
        if (string.IsNullOrEmpty(workflow.StartActivityId))
            return;

        var reachable = GetReachableActivities(workflow, workflow.StartActivityId);
        var unreachable = workflow.Activities.Where(a => !reachable.Contains(a.Id)).ToList();

        if (unreachable.Count > 0)
        {
            var unreachableIds = string.Join(", ", unreachable.Select(a => a.Id));
            result.AddWarning($"Unreachable activities from start: {unreachableIds}");
        }

        // Check if all activities can reach the end
        if (!string.IsNullOrEmpty(workflow.EndActivityId))
        {
            foreach (var activity in workflow.Activities.Where(a => a.Id != workflow.EndActivityId))
            {
                var canReachEnd = CanReachActivity(workflow, activity.Id, workflow.EndActivityId);
                if (!canReachEnd && !activity.IsOptional)
                {
                    result.AddWarning($"Activity '{activity.Id}' cannot reach the end activity");
                }
            }
        }
    }

    /// <summary>
    /// Gets all activities reachable from a starting activity.
    /// </summary>
    private static HashSet<string> GetReachableActivities(Workflow workflow, string startId)
    {
        var reachable = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(startId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (reachable.Contains(current))
                continue;

            reachable.Add(current);

            var nextActivities = GetNextActivitiesSafe(workflow, current);
            foreach (var next in nextActivities)
            {
                if (!reachable.Contains(next.Id))
                    queue.Enqueue(next.Id);
            }
        }

        return reachable;
    }

    /// <summary>
    /// Checks if a path exists between two activities.
    /// </summary>
    private static bool CanReachActivity(Workflow workflow, string fromId, string toId)
    {
        if (fromId == toId)
            return true;

        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(fromId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (visited.Contains(current))
                continue;

            visited.Add(current);

            if (current == toId)
                return true;

            var nextActivities = GetNextActivitiesSafe(workflow, current);
            foreach (var next in nextActivities)
            {
                if (!visited.Contains(next.Id))
                    queue.Enqueue(next.Id);
            }
        }

        return false;
    }

    /// <summary>
    /// Validates that all activity IDs are unique.
    /// </summary>
    private static void ValidateDuplicateActivityIds(Workflow workflow, ValidationResult result)
    {
        var activityIds = new HashSet<string>();
        foreach (var activity in workflow.Activities)
        {
            if (activityIds.Contains(activity.Id))
            {
                result.AddError($"Duplicate activity ID '{activity.Id}'");
            }
            else
            {
                activityIds.Add(activity.Id);
            }
        }
    }

    /// <summary>
    /// Validates activity expressions using ExpressionEvaluator.
    /// </summary>
    private static void ValidateActivityExpression(Activity activity, ValidationResult result)
    {
        if (string.IsNullOrWhiteSpace(activity.ConditionExpression))
            return;

        var expressionErrors = new List<string>();
        if (!ExpressionEvaluator.ValidateExpression(activity.ConditionExpression, out expressionErrors))
        {
            foreach (var error in expressionErrors)
            {
                result.AddError($"Activity '{activity.Id}' condition expression validation failed: {error}");
            }
        }
    }

    /// <summary>
    /// Validates transition expressions using ExpressionEvaluator.
    /// </summary>
    private static void ValidateTransitionExpression(Transition transition, Workflow workflow, ValidationResult result)
    {
        if (string.IsNullOrWhiteSpace(transition.ConditionExpression))
            return;

        var expressionErrors = new List<string>();
        if (!ExpressionEvaluator.ValidateExpression(transition.ConditionExpression, out expressionErrors))
        {
            foreach (var error in expressionErrors)
            {
                result.AddError($"Transition '{transition.Id}' condition expression validation failed: {error}");
            }
        }
    }

    /// <summary>
    /// Validates that all transitions reference existing activities.
    /// </summary>
    private static void ValidateTransitionReferences(Workflow workflow, ValidationResult result)
    {
        foreach (var transition in workflow.Transitions)
        {
            if (!workflow.Activities.Any(a => a.Id == transition.FromActivityId))
            {
                result.AddError($"Transition '{transition.Id}' references non-existent activity: {transition.FromActivityId}");
            }

            if (!workflow.Activities.Any(a => a.Id == transition.ToActivityId))
            {
                result.AddError($"Transition '{transition.Id}' references non-existent activity: {transition.ToActivityId}");
            }
        }
    }

    /// <summary>
    /// Validates that there are no cycles without explicit loop constructs.
    /// </summary>
    private static void ValidateCycles(Workflow workflow, ValidationResult result)
    {
        if (string.IsNullOrEmpty(workflow.StartActivityId) || workflow.Activities.Count == 0)
            return;

        var visited = new HashSet<string>();
        var recursionStack = new HashSet<string>();

        // Check for cycles starting from each activity
        foreach (var activity in workflow.Activities)
        {
            if (!visited.Contains(activity.Id))
            {
                if (HasCycleDFS(workflow, activity.Id, visited, recursionStack, new HashSet<string>()))
                {
                    result.AddError($"Cycle detected involving activity '{activity.Id}'. Cycles must use explicit loop constructs.");
                }
            }
        }
    }

    /// <summary>
    /// Depth-first search to detect cycles in the workflow graph.
    /// </summary>
    private static bool HasCycleDFS(Workflow workflow, string currentId, HashSet<string> visited, HashSet<string> recursionStack, HashSet<string> path)
    {
        if (recursionStack.Contains(currentId))
            return true;

        if (visited.Contains(currentId))
            return false;

        visited.Add(currentId);
        recursionStack.Add(currentId);
        path.Add(currentId);

        var nextActivities = GetNextActivitiesSafe(workflow, currentId);
        foreach (var nextActivity in nextActivities)
        {
            if (HasCycleDFS(workflow, nextActivity.Id, visited, recursionStack, path))
                return true;
        }

        recursionStack.Remove(currentId);
        path.Remove(currentId);
        return false;
    }

    /// <summary>
    /// Gets the activities that follow <paramref name="activityId"/>, or an empty list when the ID is blank.
    /// Blank IDs are already reported as errors by <see cref="ValidateActivity"/>, so graph traversal
    /// must not throw on them.
    /// </summary>
    private static List<Activity> GetNextActivitiesSafe(Workflow workflow, string activityId)
    {
        return string.IsNullOrWhiteSpace(activityId)
            ? new List<Activity>()
            : workflow.GetNextActivities(activityId);
    }

    /// <summary>
    /// Result of a validation operation.
    /// </summary>
    public class ValidationResult
    {
        private readonly List<string> _errors = new();
        private readonly List<string> _warnings = new();

        /// <summary>
        /// Gets the validation errors.
        /// </summary>
        /// <value>A read-only list of validation error messages.</value>
        public IReadOnlyList<string> Errors => _errors;

        /// <summary>
        /// Gets the validation warnings.
        /// </summary>
        /// <value>A read-only list of validation warning messages.</value>
        public IReadOnlyList<string> Warnings => _warnings;

        /// <summary>
        /// Gets a value indicating whether validation passed without errors.
        /// </summary>
        /// <value><see langword="true"/> when no errors have been added; otherwise, <see langword="false"/>.</value>
        public bool IsValid => _errors.Count == 0;

        /// <summary>
        /// Adds an error to the result.
        /// </summary>
        /// <param name="error">The validation error message to add.</param>
        /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
        public void AddError(string error)
        {
            ArgumentNullException.ThrowIfNull(error);
            _errors.Add(error);
        }

        /// <summary>
        /// Adds a warning to the result.
        /// </summary>
        /// <param name="warning">The validation warning message to add.</param>
        /// <exception cref="ArgumentNullException"><paramref name="warning"/> is <see langword="null"/>.</exception>
        public void AddWarning(string warning)
        {
            ArgumentNullException.ThrowIfNull(warning);
            _warnings.Add(warning);
        }

        /// <summary>
        /// Gets a formatted report of the validation result.
        /// </summary>
        /// <returns>A report containing the validation status, errors, and warnings.</returns>
        public string GetReport()
        {
            var report = new System.Text.StringBuilder();

            if (IsValid)
            {
                report.AppendLine("✓ Validation passed");
            }
            else
            {
                report.AppendLine("✗ Validation failed");
                foreach (var error in _errors)
                    report.AppendLine($"  ERROR: {error}");
            }

            if (_warnings.Count > 0)
            {
                foreach (var warning in _warnings)
                    report.AppendLine($"  WARNING: {warning}");
            }

            return report.ToString();
        }
    }
}
