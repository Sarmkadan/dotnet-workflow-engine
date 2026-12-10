# Condition expressions

Transition conditions are short expressions that decide whether a workflow transition is taken. The `ConditionExpression` of a transition is evaluated by `ExpressionEvaluator` (`Utilities/ExpressionEvaluator.cs`) against the `ExecutionContext` of the running workflow instance. This page describes the supported syntax, operators, how variables are resolved, and what happens on errors.

For how the results are used to select transitions, see [Conditional branching](conditional-branching.md).

## Quick reference

```csharp
bool result = ExpressionEvaluator.Evaluate("${amount} >= 100 && ${approved}", context);

bool isValid = ExpressionEvaluator.ValidateExpression("${amount} >= 100", out var errors);
```

| Form | Example | Meaning |
|------|---------|---------|
| Empty | `""`, `"   "`, `null` | Always `true` |
| Literal | `true`, `false`, `1`, `0` | Constant |
| Variable | `${approved}` | Truthiness of a variable |
| Comparison | `${status} == "active"` | Compare a variable or value with another |
| Numeric comparison | `${amount} > 100` | Compare as numbers |
| Contains operator | `${email} contains "@"` | Substring test |
| Negation | `!${urgent}` | Logical NOT |
| Conjunction / disjunction | `${a} && ${b}`, `${a} \|\| ${b}` | Logical AND / OR |
| Function call | `len(${name}) == 5`, `contains(${tags}, "vip")` | Allowlisted function |

## Syntax

An expression is a sequence of operands joined by the operators below. Whitespace around operators and operands is ignored. Expressions are at most **1024 characters** long.

### Variable references

A variable is referenced as `${name}`:

- The name is case-sensitive. `${Count}` and `${count}` are different variables.
- Whitespace inside the braces is part of the name. `${ name }` looks up the variable `" name "` and does not find `name`.
- The name cannot contain `{` or `}`.

A variable's value is whatever is stored in `ExecutionContext.Variables` under that name. See [Variable resolution](#variable-resolution).

### Literals

- Unquoted words, numbers, and quoted strings are literal values on the right-hand side of an operator: `active`, `100`, `"active"`, and `'active'` all denote text (`'` and `"` are stripped from both ends).
- The whole expression may be the literal `true` or `1` (always `true`) or `false` or `0` (always `false`).

### Operators

| Operator | Kind | Operands | Notes |
|----------|------|----------|-------|
| `==` | Equality | Any | Compares the variable's text (`ToString()`) with the literal. Ordinal and case-sensitive. |
| `!=` | Inequality | Any | Same as `==` with the result negated. A missing variable still yields `false`. |
| `>`, `>=`, `<`, `<=` | Numeric | Numbers | Both sides must parse as numbers (invariant culture, decimal point `.`). Otherwise the result is `false`. |
| `contains` | Substring | Text | `${haystack} contains "needle"`. Ordinal, case-sensitive. A missing variable yields `false`. |
| `&&` | Logical AND | Expressions | All parts must be `true`. |
| `\|\|` | Logical OR | Expressions | At least one part must be `true`. |
| `!` | Logical NOT | Expression | Prefix. `!${x}` negates the truthiness of `${x}`. |

Operators are recognized in this order: `||`, `&&`, a parenthesized group, a `!` prefix, a single function call, a single variable reference, `==`, `!=`, `>=`, `<=`, `>`, `<`, `contains`. The first form that matches decides how the expression is read.

### Precedence and grouping

`||` is split first, then `&&`, so `&&` binds more tightly, as in C#:

| Expression | Evaluated as | Result with `approved = true`, `urgent = false` |
|------------|--------------|-----------------------------------------------|
| `${approved} \|\| ${urgent} && ${urgent}` | `approved \|\| (urgent && urgent)` | `true` |
| `${urgent} && ${approved} \|\| ${approved}` | `(urgent && approved) \|\| approved` | `true` |

Parentheses group operands, for example `(${a} \|\| ${b}) && ${c}`. Unbalanced parentheses are an unrecognized form and throw.

A leading `!` negates the rest of the expression, so `!${x} == 5` means `!(${x} == 5)`.

Text inside **double-quoted** strings is not split on `&&`, `||`, or parentheses:

```text
${name} == "R&&D"     → true when ${name} is "R&&D"
```

Single-quoted literals are not protected, so `'R&&D'` is split at `&&`. Comparison operators (`==`, `>`, and so on) inside quoted literals are not protected either.

### Functions

Functions are allowed only from the following allowlist. Names are case-insensitive. Any other function name is rejected by `ValidateExpression`, and evaluates to `false` when used in `Evaluate`.

| Function | Arguments | Returns | Notes |
|----------|-----------|---------|-------|
| `len(x)` | 1 | Length of the text | Missing input gives no value. |
| `upper(x)` | 1 | Upper-cased text (invariant) | |
| `lower(x)` | 1 | Lower-cased text (invariant) | |
| `now()` | 0 | `DateTime.UtcNow` | |
| `coalesce(a, b, ...)` | 2 or more | First argument that has a value | Literals always have a value. |
| `contains(haystack, needle)` | 2 | `true` when `haystack` contains `needle` (ordinal) | Both arguments must have a value. |

Function arguments are separated by commas. Quoted arguments may contain commas. A function can be used:

- **As a whole condition**: `len(${name})` is `true` when the call produces a value. `contains(...)` is `true` only when it matches. For `len`, `upper`, `lower`, `now`, and `coalesce`, a bare call is `true` whenever it produces a value, including an empty string or `0`.
- **As an operand**: `len(${name}) == 5`, `upper(${code}) == "ABC"`, `len(${name}) > 3`.

Function calls may nest, up to 20 levels deep. See [Error behavior](#error-behavior).

## Variable resolution

`Evaluate` reads variables through `ExecutionContext.GetVariable(name)`, which looks up `ExecutionContext.Variables` by exact name:

- A variable that is not present resolves to `null`.
- A variable whose value is `null` also resolves to `null`.
- Values are used as stored (no conversion on read). Typical types are `bool`, `int`, `long`, `double`, `string`, and `DateTime`.

How a value is used depends on the form it appears in:

| Form | Used as |
|------|---------|
| `${x}` on its own | Truthiness (see below) |
| `${x} == lit`, `!=`, `contains` | `ToString()` text |
| `${x} > n`, `>=`, `<`, `<=` | Parsed as a number (`double`, invariant culture) |
| `len`, `upper`, `lower`, `coalesce`, `contains` args | `ToString()` text |

**Truthiness** for a bare `${x}`:

| Value | Result |
|-------|--------|
| `null` or missing | `false` |
| `bool` | Its value |
| `int`, `long`, `double` | `false` only for `0` |
| `string` | `false` for `""`, `"false"` (any case), and `"0"`; `true` otherwise |
| Any other type | `true` |

### Gotchas

- **Booleans compare as `"True"` and `"False"`.** `${approved} == true` is `false` when `approved` is the boolean `true`, because its text is `True` and the comparison is case-sensitive. Use `${approved}` for truthiness, or store the value as the string `"true"`.
- **`==` on strings is case-sensitive.** `${status} == 'ACTIVE'` is `false` for `"active"`. Use `upper(${status}) == "ACTIVE"` to compare ignoring case.
- **Numbers from strings.** `"12.5"` compares as a number, so `${n} > 12` is `true`. A non-numeric string makes a numeric comparison `false` (for example `${s} > 1` when `s` is `"hello"`).

## Examples

Assume a context with `approved = true`, `urgent = false`, `amount = 250`, `status = "active"`, `name = "Alice"`.

| Expression | Result | Why |
|------------|--------|-----|
| `${approved}` | `true` | Boolean `true` |
| `!${urgent}` | `true` | `urgent` is `false` |
| `${amount} > 100` | `true` | `250 > 100` |
| `${amount} > "100"` | `true` | Quotes are stripped before parsing |
| `${amount} == 250` | `true` | `"250"` text match |
| `${status} == "active"` | `true` | Exact, case-sensitive match |
| `${status} != "inactive"` | `true` | Not equal |
| `${approved} && ${amount} > 100` | `true` | Both parts hold |
| `${urgent} \|\| ${status} == "active"` | `true` | Second part holds |
| `${status} contains "ct"` | `true` | Substring match |
| `len(${name}) == 5` | `true` | `"Alice"` has 5 characters |
| `len(${name}) > 3` | `true` | Numeric comparison of the length |
| `upper(${name}) == "ALICE"` | `true` | Case-insensitive comparison via `upper` |
| `contains(${status}, "act")` | `true` | Function form of `contains` |
| `coalesce(${nickname}, "guest") == "guest"` | `true` | `nickname` is missing, so the literal is used |
| `${missing} == x` | `false` | Missing variables never match |
| `${missing} != x` | `false` | Missing variables never match, even for `!=` |
| `${amount} > 1000` | `false` | `250 > 1000` is false |
| `now()` | `true` | Always produces a value |

Typical transition conditions in a workflow:

```text
${amount} >= 1000 && ${managerApproved}            → high-value path
${priority} == "high" || ${urgent}                  → escalation path
!${approved}                                        → rejection path
len(${reviewerEmail}) > 0                           → only when an email is set
```

### Validating expressions

`ValidateExpression` checks an expression without evaluating it, and returns the error messages:

```csharp
if (!ExpressionEvaluator.ValidateExpression(transition.ConditionExpression, out var errors))
{
    // errors: e.g. "Unbalanced braces in expression"
}
```

`ConditionalBranchingService` calls this check when it validates transitions. Use it when loading workflow definitions so that mistakes are reported before execution.

## Error behavior

Malformed input that is not a supported form throws (see the unrecognized-form row). Otherwise, evaluation avoids throwing on bad data. The cases are:

| Situation | Result |
|-----------|--------|
| `null`, empty, or whitespace-only expression | `true` |
| Expression longer than 1024 characters | Throws `ArgumentException` (parameter `expression`) |
| `context` is `null` | Throws `ArgumentNullException` |
| Function call nested more than 20 levels deep | Throws `InvalidOperationException` |
| Missing variable (in a comparison, `contains`, or numeric operator) | `false` |
| Missing variable (bare `${x}`) | `false` |
| Comparison of a non-numeric value with a numeric operator | `false` |
| Unknown function name (for example `unknown(${x})`) | `false` |
| Wrong number of function arguments (for example `len(${a}, ${b})` or `coalesce(${a})`) | `false` |
| Function that throws during evaluation | `false` |
| Unbalanced `{` or `}` (for example `${a`) | Throws `ArgumentException`, and `ValidateExpression` reports an error |
| Unrecognized form (for example `foo`, `${a`, or `${x} =~ 5`) | Throws `ArgumentException`. `ValidateExpression` does not report it. |
| Empty operand next to `&&` or `\|\|` (for example `${a} &&`) | Throws `ArgumentException`. |
| Bare `1` or `0` | `true` / `false` respectively, but `ValidateExpression` reports an error |

Two points follow from this table:

1. **An unrecognized expression throws.** It does not evaluate to `true`. `ConditionalBranchingService` records the error as a non-matching transition. During execution, `WorkflowExecutionService` fails the instance with the error message. When an instance resumes, the exception propagates to the caller and the instance is not marked failed. A typo such as `${amont} > 100` still does not fail on its own, because the missing variable makes it `false`. Validate expressions when workflows are loaded to catch syntax problems early.
2. **Validation and evaluation disagree on `1` and `0`.** `Evaluate("1")` is `true`, but `ValidateExpression("1")` reports an error. Prefer `true` and `false` in definitions.

`Evaluate` does not catch exceptions from the parser. It only catches exceptions from individual function calls, which turn into `false`.

### Side effects

Each call to an allowlisted function stores its result in the context under `_<function>_result` (lowercase function name), even when the result is `false`:

```csharp
ExpressionEvaluator.Evaluate("len(${name}) == 5", context);
// context.GetVariable("_len_result") is now 5
```

Later transitions and activities can read these values. Do not rely on a result being absent when a function was not called.

### Caching

Results are not cached. A condition depends on the variables in the context, so the same text can give different results for different instances.

## Limitations

- No operator precedence beyond the `||`-then-`&&` split order and the `!` rule described above.
- No arithmetic (`+`, `-`, `*`, `/`).
- No property access, indexers, or method calls beyond the allowlist.
- Only double-quoted literals protect `&&`, `||`, and parentheses. Comparison operators inside quoted literals are not protected.
- Equality and `contains` are case-sensitive; use `upper` or `lower` to compare ignoring case.
