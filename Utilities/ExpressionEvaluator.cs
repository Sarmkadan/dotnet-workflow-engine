// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using DotNetWorkflowEngine.Models;
using System.Text.RegularExpressions;
using System.Threading;
using ExecutionContext = DotNetWorkflowEngine.Models.ExecutionContext;

namespace DotNetWorkflowEngine.Utilities;

/// <summary>
/// Evaluates and validates the condition expressions used by workflow transitions.
/// </summary>
/// <remarks>
/// <para>
/// Expressions read variables from an <see cref="ExecutionContext"/> using <c>${name}</c> references and
/// combine them with comparison (<c>==</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>),
/// logical (<c>&amp;&amp;</c>, <c>||</c>, <c>!</c>), containment (<c>contains</c>), and allowlisted function
/// (<c>len</c>, <c>upper</c>, <c>lower</c>, <c>now</c>, <c>coalesce</c>, <c>contains</c>) syntax.
/// </para>
/// <para>
/// The evaluator is stateless and static. It does not throw for most malformed input; see
/// <see cref="Evaluate(string, ExecutionContext)"/> for the exact rules. See <c>docs/conditions.md</c> for the
/// full syntax reference.
/// </para>
/// </remarks>
public class ExpressionEvaluator
{
    /// <summary>
    /// Maximum allowed expression length to prevent memory exhaustion attacks.
    /// </summary>
    private const int MaxExpressionLength = 1024;

    /// <summary>
    /// Maximum allowed expression nesting depth to prevent stack overflow.
    /// </summary>
    private const int MaxNestingDepth = 20;

    /// <summary>
    /// Maximum evaluation time per expression to prevent denial of service.
    /// </summary>
    private static readonly TimeSpan MaxEvaluationTime = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Allowlist of permitted function names that can be called from expressions.
    /// This prevents access to dangerous APIs like reflection, file I/O, or environment access.
    /// </summary>
    private static readonly HashSet<string> AllowedFunctionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "len",
        "upper",
        "lower",
        "now",
        "coalesce",
        "contains"
    };

    /// <summary>
    /// Evaluates a condition expression against the variables in <paramref name="context"/>.
    /// </summary>
    /// <param name="expression">
    /// The expression to evaluate. A <see langword="null"/>, empty, or whitespace-only expression evaluates to
    /// <see langword="true"/>.
    /// </param>
    /// <param name="context">The execution context that supplies variable values.</param>
    /// <returns><see langword="true"/> when the expression holds; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The expression is longer than 1024 characters, matches no supported form (for example <c>foo</c> or
    /// <c>${x} =~ 5</c>), or has an empty operand next to <c>&amp;&amp;</c> or <c>||</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">A function call nests more than 20 levels deep.</exception>
    /// <remarks>
    /// <para>
    /// <b>Evaluation rules.</b> Literals <c>true</c>/<c>1</c> are <see langword="true"/> and <c>false</c>/<c>0</c>
    /// are <see langword="false"/>. <c>||</c> is split first and <c>&amp;&amp;</c> second, so <c>&amp;&amp;</c>
    /// binds more tightly, as in C#. Text inside double quotes or parentheses is not split. A fully parenthesised
    /// expression is evaluated as its contents, and a leading <c>!</c> negates the rest of the expression, so
    /// <c>!${x} == 5</c> means <c>!(${x} == 5)</c>. Comparisons are ordinal and case-sensitive for
    /// strings; numeric operators parse both sides as invariant-culture doubles.
    /// </para>
    /// <para>
    /// <b>Missing variables.</b> A reference to a variable that is not in <paramref name="context"/> is
    /// <see langword="null"/>. A bare reference to it is <see langword="false"/>. Comparisons against it are
    /// <see langword="false"/> for every operator, including <c>!=</c>.
    /// </para>
    /// <para>
    /// <b>Unrecognized input.</b> An expression that matches no supported form, such as <c>foo</c> or <c>${a</c>,
    /// throws <see cref="ArgumentException"/> instead of guessing a result, so a typo in a transition condition
    /// is reported rather than taking a branch. <see cref="ValidateExpression"/> does not detect these cases.
    /// </para>
    /// <para>
    /// <b>Side effects.</b> Each call to an allowlisted function stores its result in the context as
    /// <c>_&lt;function&gt;_result</c> (for example <c>_len_result</c>), even when the result is <see langword="false"/>.
    /// Results are not cached. Each evaluation depends on the variable values in <paramref name="context"/>,
    /// so caching by expression text alone would return stale results for other contexts.
    /// </para>
    /// </remarks>
    public static bool Evaluate(string expression, ExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Handle null expression for backward compatibility
        if (expression == null)
        {
            return true;
        }

        // Validate expression length to prevent memory exhaustion
        if (expression.Length > MaxExpressionLength)
        {
            throw new ArgumentException($"Expression length exceeds maximum allowed length of {MaxExpressionLength} characters.", nameof(expression));
        }

        if (string.IsNullOrWhiteSpace(expression))
        {
            return true;
        }

        expression = expression.Trim();

        // Literal values
        if (expression == "true" || expression == "1")
        {
            return true;
        }

        if (expression == "false" || expression == "0")
        {
            return false;
        }

        // Logical AND / OR must be evaluated before individual comparisons: a compound
        // expression like "${amount} > \"500\" && ${approved}" also contains ">" and would
        // otherwise be misparsed as a single numeric comparison across the whole string.
        // OR is split first so that AND binds more tightly, as in C#. Every operand is evaluated,
        // so a malformed operand throws even when an earlier operand already decides the result.
        var orParts = SplitOutsideLiterals(expression, "||");
        if (orParts.Count > 1)
        {
            ThrowIfAnyOperandMissing(orParts, expression);
            var orResults = orParts.Select(p => Evaluate(p.Trim(), context)).ToList();
            return orResults.Any(r => r);
        }

        var andParts = SplitOutsideLiterals(expression, "&&");
        if (andParts.Count > 1)
        {
            ThrowIfAnyOperandMissing(andParts, expression);
            var andResults = andParts.Select(p => Evaluate(p.Trim(), context)).ToList();
            return andResults.All(r => r);
        }

        // Parenthesised grouping: "(${a} || ${b})"
        if (IsWrappedInParentheses(expression))
        {
            return Evaluate(expression.Substring(1, expression.Length - 2).Trim(), context);
        }

        // Logical NOT applies to the rest of the expression, so "!${x} == 5" is "!(${x} == 5)"
        if (expression.StartsWith("!"))
        {
            return !Evaluate(expression.Substring(1).Trim(), context);
        }

        // A single function call: len(), coalesce(), contains(), ...
        if (IsSingleFunctionCall(expression))
        {
            return EvaluateFunctionCall(expression, context);
        }

        // Variable reference: ${variable_name}
        if (IsSingleVariableReference(expression))
        {
            return ConvertToBoolean(ExtractValue(expression, context));
        }

        // Comparison expressions: ${variable} == value
        if (expression.Contains("=="))
        {
            return EvaluateComparison(expression, context, "==", (a, b) => a == b);
        }

        if (expression.Contains("!="))
        {
            return EvaluateComparison(expression, context, "!=", (a, b) => a != b);
        }

        if (expression.Contains(">="))
        {
            return EvaluateNumericComparison(expression, context, ">=", (a, b) => a >= b);
        }

        if (expression.Contains("<="))
        {
            return EvaluateNumericComparison(expression, context, "<=", (a, b) => a <= b);
        }

        if (expression.Contains(">"))
        {
            return EvaluateNumericComparison(expression, context, ">", (a, b) => a > b);
        }

        if (expression.Contains("<"))
        {
            return EvaluateNumericComparison(expression, context, "<", (a, b) => a < b);
        }

        // String contains operator: ${var} contains "text"
        if (expression.Contains(" contains "))
        {
            return EvaluateContains(expression, context);
        }

        throw new ArgumentException($"Unrecognized condition expression: '{expression}'.", nameof(expression));
    }

    /// <summary>
    /// Splits an expression on each occurrence of <paramref name="separator"/> that lies outside double-quoted
    /// text and outside parentheses.
    /// </summary>
    /// <param name="expression">The expression to split.</param>
    /// <param name="separator">The operator text to split on, such as <c>||</c>.</param>
    /// <returns>The untrimmed parts. Contains one element when the separator does not occur at the top level.</returns>
    private static List<string> SplitOutsideLiterals(string expression, string separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var inQuotes = false;
        var start = 0;

        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];

            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && c == '(')
            {
                depth++;
            }
            else if (!inQuotes && c == ')')
            {
                depth--;
            }
            else if (!inQuotes && depth == 0 && string.CompareOrdinal(expression, i, separator, 0, separator.Length) == 0)
            {
                parts.Add(expression.Substring(start, i - start));
                i += separator.Length - 1;
                start = i + 1;
            }
        }

        parts.Add(expression.Substring(start));
        return parts;
    }

    /// <summary>
    /// Determines whether the first character is an opening parenthesis that closes at the last character.
    /// </summary>
    /// <param name="expression">The trimmed expression to check.</param>
    /// <returns><see langword="true"/> when the whole expression is one parenthesised group.</returns>
    private static bool IsWrappedInParentheses(string expression)
    {
        if (expression.Length < 2 || expression[0] != '(' || expression[^1] != ')')
        {
            return false;
        }

        var depth = 0;
        var inQuotes = false;

        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];

            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && c == '(')
            {
                depth++;
            }
            else if (!inQuotes && c == ')')
            {
                depth--;

                // The opening parenthesis closed before the end, e.g. "(${a}) && (${b})"
                if (depth == 0 && i < expression.Length - 1)
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    /// <summary>
    /// Throws when an operand of a <c>&amp;&amp;</c> or <c>||</c> split is empty, such as the trailing part of <c>${a} &amp;&amp;</c>.
    /// </summary>
    /// <param name="parts">The operands produced by the split.</param>
    /// <param name="expression">The full expression, used in the error message.</param>
    /// <exception cref="ArgumentException">An operand is empty or whitespace.</exception>
    private static void ThrowIfAnyOperandMissing(List<string> parts, string expression)
    {
        if (parts.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException($"Missing operand in condition expression: '{expression}'.", nameof(expression));
        }
    }

    /// <summary>
    /// Evaluates a single allowlisted function call used as a condition.
    /// </summary>
    /// <param name="expression">The function call expression, for example <c>len(${name})</c>.</param>
    /// <param name="context">The execution context.</param>
    /// <returns>
    /// For <c>contains</c>, the match result. For other functions, <see langword="true"/> when the call
    /// produced a non-null value. Unknown functions and failed calls return <see langword="false"/>.
    /// </returns>
    private static bool EvaluateFunctionCall(string expression, ExecutionContext context)
    {
        var match = Regex.Match(expression, @"^(\w+)\((.*)\)$", RegexOptions.Singleline);
        if (!match.Success)
        {
            return false;
        }

        var functionName = match.Groups[1].Value;

        // Security check: verify function is in allowlist
        if (!AllowedFunctionNames.Contains(functionName))
        {
            return false;
        }

        // Enforce maximum nesting depth
        if (GetNestingDepth(expression) > MaxNestingDepth)
        {
            throw new InvalidOperationException($"Expression nesting depth exceeds maximum allowed depth of {MaxNestingDepth} levels.");
        }

        object? value;
        try
        {
            value = EvaluateFunctionValue(functionName, match.Groups[2].Value, context);
        }
        catch
        {
            // If function evaluation fails, treat as non-matching
            return false;
        }

        if (value == null)
        {
            return false;
        }

        // Expose the computed value to callers through the context, e.g. "_len_result"
        context.SetVariable($"_{functionName.ToLowerInvariant()}_result", value);

        // contains() is a predicate; the other functions succeed when they produce a value
        if (string.Equals(functionName, "contains", StringComparison.OrdinalIgnoreCase))
        {
            return value is true;
        }

        return true;
    }

    /// <summary>
    /// Determines whether the whole expression is one function call, such as <c>len(${a})</c>,
    /// rather than a call followed by other operators, such as <c>len(${a}) == 4</c>.
    /// </summary>
    /// <param name="expression">The expression to check.</param>
    /// <returns><see langword="true"/> when the expression is exactly one function call.</returns>
    private static bool IsSingleFunctionCall(string expression)
    {
        var open = expression.IndexOf('(');
        if (open <= 0 || !expression.EndsWith(')'))
        {
            return false;
        }

        for (var i = 0; i < open; i++)
        {
            if (!char.IsLetterOrDigit(expression[i]) && expression[i] != '_')
            {
                return false;
            }
        }

        // The parenthesis that opens the call must be closed by the final character
        var depth = 0;
        for (var i = open; i < expression.Length; i++)
        {
            if (expression[i] == '(')
            {
                depth++;
            }
            else if (expression[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i == expression.Length - 1;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Calculates the nesting depth of function calls in an expression.
    /// </summary>
    /// <param name="expression">The expression to analyze.</param>
    /// <returns>The nesting depth.</returns>
    private static int GetNestingDepth(string expression)
    {
        int depth = 0;
        int maxDepth = 0;

        for (int i = 0; i < expression.Length; i++)
        {
            if (expression[i] == '(')
            {
                depth++;
                if (depth > maxDepth)
                {
                    maxDepth = depth;
                }
            }
            else if (expression[i] == ')')
            {
                depth--;
            }
        }

        return maxDepth;
    }

    /// <summary>
    /// Evaluates equality/inequality comparison.
    /// </summary>
    /// <param name="expression">The comparison expression.</param>
    /// <param name="context">The execution context.</param>
    /// <param name="op">The operator.</param>
    /// <param name="comparer">The comparison function.</param>
    /// <returns>The comparison result.</returns>
    private static bool EvaluateComparison(string expression, ExecutionContext context, string op, Func<string, string, bool> comparer)
    {
        var parts = expression.Split(new[] { op }, StringSplitOptions.None);
        if (parts.Length != 2)
        {
            return false;
        }

        var left = ExtractValue(parts[0].Trim(), context);

        // A missing variable never satisfies a comparison, including "!="
        if (left == null)
        {
            return false;
        }

        var right = parts[1].Trim().Trim('"', '\'');

        return comparer(left.ToString() ?? "", right);
    }

    /// <summary>
    /// Evaluates numeric comparisons.
    /// </summary>
    /// <param name="expression">The comparison expression.</param>
    /// <param name="context">The execution context.</param>
    /// <param name="op">The operator.</param>
    /// <param name="comparer">The comparison function.</param>
    /// <returns>The comparison result.</returns>
    private static bool EvaluateNumericComparison(string expression, ExecutionContext context, string op, Func<double, double, bool> comparer)
    {
        var parts = expression.Split(new[] { op }, StringSplitOptions.None);
        if (parts.Length != 2)
        {
            return false;
        }

        var left = ExtractValue(parts[0].Trim(), context);
        if (left == null)
        {
            return false;
        }

        var right = parts[1].Trim().Trim('"', '\'');

        if (double.TryParse(left.ToString(),System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var leftNum) &&
            double.TryParse(right, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rightNum))
        {
            return comparer(leftNum, rightNum);
        }

        return false;
    }

    /// <summary>
    /// Evaluates string contains operation.
    /// </summary>
    /// <param name="expression">The contains expression.</param>
    /// <param name="context">The execution context.</param>
    /// <returns>The result.</returns>
    private static bool EvaluateContains(string expression, ExecutionContext context)
    {
        var parts = expression.Split(new[] { " contains " }, StringSplitOptions.None);
        if (parts.Length != 2)
        {
            return false;
        }

        var left = ExtractValue(parts[0].Trim(), context);
        var right = parts[1].Trim().Trim('"', '\'');

        return left?.ToString()?.Contains(right) ?? false;
    }

    /// <summary>
    /// Extracts a value from a variable reference, a function call, or a literal.
    /// </summary>
    /// <param name="expression">The operand to extract from.</param>
    /// <param name="context">The execution context.</param>
    /// <returns>
    /// The value, or <see langword="null"/> when a referenced variable is missing or a function produces no value.
    /// </returns>
    private static object? ExtractValue(string expression, ExecutionContext context)
    {
        expression = expression.Trim();

        // Variable reference
        if (IsSingleVariableReference(expression))
        {
            return context.GetVariable(expression.Substring(2, expression.Length - 3));
        }

        // Function call used as an operand, e.g. len(${name}) == 4
        if (IsSingleFunctionCall(expression))
        {
            var match = Regex.Match(expression, @"^(\w+)\((.*)\)$", RegexOptions.Singleline);
            if (match.Success && AllowedFunctionNames.Contains(match.Groups[1].Value))
            {
                return EvaluateFunctionValue(match.Groups[1].Value, match.Groups[2].Value, context);
            }

            return null;
        }

        // Literal value
        return expression.Trim('"', '\'');
    }

    /// <summary>
    /// Determines whether the expression is exactly one variable reference (e.g. "${name}")
    /// with no additional braces or operators outside of it.
    /// </summary>
    /// <param name="expression">The expression to check.</param>
    /// <returns>True if it's a single variable reference.</returns>
    private static bool IsSingleVariableReference(string expression)
    {
        if (!expression.StartsWith("${") || !expression.EndsWith("}"))
        {
            return false;
        }

        var inner = expression.Substring(2, expression.Length - 3);
        return !inner.Contains('{') && !inner.Contains('}');
    }

    /// <summary>
    /// Converts a value to boolean.
    /// </summary>
    /// <param name="value">The value to convert.</param>
    /// <returns>The boolean result.</returns>
    private static bool ConvertToBoolean(object? value)
    {
        if (value == null)
        {
            return false;
        }

        if (value is bool b)
        {
            return b;
        }

        if (value is int i)
        {
            return i != 0;
        }

        if (value is long l)
        {
            return l != 0;
        }

        if (value is double d)
        {
            return d != 0;
        }

        if (value is string s)
        {
            return !string.IsNullOrEmpty(s) && !s.Equals("false", StringComparison.OrdinalIgnoreCase) && s != "0";
        }

        return true;
    }

    /// <summary>
    /// Computes the value of an allowlisted function.
    /// </summary>
    /// <param name="functionName">The function name (case-insensitive).</param>
    /// <param name="arguments">The raw argument list between the parentheses.</param>
    /// <param name="context">The execution context.</param>
    /// <returns>
    /// The computed value, or <see langword="null"/> when the arguments are invalid or the input is missing.
    /// </returns>
    private static object? EvaluateFunctionValue(string functionName, string arguments, ExecutionContext context)
    {
        var argList = ParseArguments(arguments);

        switch (functionName.ToLowerInvariant())
        {
            case "len":
                {
                    if (argList.Count != 1)
                    {
                        return null;
                    }

                    return ExtractValue(argList[0], context)?.ToString()?.Length;
                }

            case "upper":
                {
                    if (argList.Count != 1)
                    {
                        return null;
                    }

                    return ExtractValue(argList[0], context)?.ToString()?.ToUpperInvariant();
                }

            case "lower":
                {
                    if (argList.Count != 1)
                    {
                        return null;
                    }

                    return ExtractValue(argList[0], context)?.ToString()?.ToLowerInvariant();
                }

            case "now":
                return DateTime.UtcNow;

            case "coalesce":
                {
                    if (argList.Count < 2)
                    {
                        return null;
                    }

                    // First argument that has a value (null means missing)
                    foreach (var arg in argList)
                    {
                        var value = ExtractValue(arg, context);
                        if (value != null)
                        {
                            return value;
                        }
                    }

                    return null;
                }

            case "contains":
                {
                    if (argList.Count != 2)
                    {
                        return null;
                    }

                    var haystack = ExtractValue(argList[0], context)?.ToString();
                    var needle = ExtractValue(argList[1], context)?.ToString();
                    if (haystack == null || needle == null)
                    {
                        return null;
                    }

                    return haystack.Contains(needle, StringComparison.Ordinal);
                }

            default:
                return null;
        }
    }

    /// <summary>
    /// Parses comma-separated arguments, handling quoted strings and variable references.
    /// </summary>
    /// <param name="arguments">The arguments string.</param>
    /// <returns>The parsed arguments.</returns>
    private static List<string> ParseArguments(string arguments)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';

        for (int i = 0; i < arguments.Length; i++)
        {
            var c = arguments[i];

            if (c == '"' || c == '\'')
            {
                if (inQuotes && c == quoteChar)
                {
                    inQuotes = false;
                    quoteChar = '\0';
                }
                else if (!inQuotes)
                {
                    inQuotes = true;
                    quoteChar = c;
                }
                current.Append(c);
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0 || arguments.EndsWith(","))
        {
            result.Add(current.ToString().Trim());
        }

        return result;
    }

    /// <summary>
    /// Validates the syntax and permitted function names of a condition expression without evaluating it.
    /// </summary>
    /// <param name="expression">
    /// The expression to validate. A <see langword="null"/>, empty, or whitespace-only expression is valid.
    /// </param>
    /// <param name="errors">
    /// When this method returns, contains a description of each validation error found. The list is empty
    /// when the expression is valid. It is never <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="expression"/> is valid; otherwise,
    /// <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The check is shallow. It rejects expressions longer than 1024 characters, unbalanced <c>{</c>/<c>}</c>,
    /// expressions with no operator, variable reference, or function call, and function names outside the
    /// allowlist. It does not parse operands or check variable names. A bare <c>1</c> or <c>0</c> is reported as
    /// invalid even though <see cref="Evaluate(string, ExecutionContext)"/> accepts it. Validation does not
    /// detect the unrecognized-input case, so an expression can be valid here and still not match any supported form.
    /// </remarks>
    public static bool ValidateExpression(string expression, out List<string> errors)
    {
        errors = new List<string>();

        if (string.IsNullOrWhiteSpace(expression))
        {
            return true;
        }

        // Check for maximum length
        if (expression.Length > MaxExpressionLength)
        {
            errors.Add($"Expression length exceeds maximum allowed length of {MaxExpressionLength} characters.");
            return false;
        }

        // Check for balanced braces
        var openBraces = expression.Count(c => c == '{');
        var closeBraces = expression.Count(c => c == '}');
        if (openBraces != closeBraces)
        {
            errors.Add("Unbalanced braces in expression");
        }

        // Check for valid operators
        var validOps = new[] { "==", "!=", ">=", "<=", ">", "<", "&&", "||", "contains" };
        var hasOperator = validOps.Any(op => expression.Contains(op)) || expression.StartsWith("!");

        if (!hasOperator && !expression.StartsWith("${") && expression != "true" && expression != "false")
        {
            // Check if it's a function call
            var match = Regex.Match(expression, @"^(\w+)\(.*\)$", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                errors.Add("Expression must contain a valid operator or variable reference");
            }
            else
            {
                // Validate function name is in allowlist
                var functionName = match.Groups[1].Value;
                if (!AllowedFunctionNames.Contains(functionName))
                {
                    errors.Add($"Function '{functionName}' is not permitted. Only the following functions are allowed: {string.Join(", ", AllowedFunctionNames)}");
                }
            }
        }

        return errors.Count == 0;
    }
}
