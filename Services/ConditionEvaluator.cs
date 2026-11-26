using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>The state of one element on the current page, as read by the engine running the workflow.</summary>
public sealed record ElementProbe(int Count, bool Visible, bool Enabled, bool? Checked);

/// <summary>The branch a condition chose, with a readable trace of every comparison that decided it.</summary>
public sealed record ConditionDecision(int Branch, BranchAction Action, IReadOnlyList<string> Trace)
{
    /// <summary>"IF", "ELSE IF 2" or "ELSE".</summary>
    public string BranchName => Branch < 0 ? "ELSE" : Branch == 0 ? "IF" : "ELSE IF " + (Branch + 1);
    public bool IsTrue => Branch >= 0;
}

public sealed class ConditionException(string message) : InvalidOperationException(message);

/// <summary>
/// Evaluates condition trees deterministically: exactly one branch is chosen. A false result is not an error. Missing
/// or unconvertible operands follow the rule's WhenMissing setting (by default they stop the run with a clear reason).
/// </summary>
public static class ConditionEvaluator
{
    public static readonly IReadOnlySet<string> TextOperators = new HashSet<string>(StringComparer.Ordinal)
    { "equals", "notEquals", "contains", "notContains", "startsWith", "endsWith", "matches", "empty", "notEmpty" };
    public static readonly IReadOnlySet<string> NumberOperators = new HashSet<string>(StringComparer.Ordinal)
    { "eq", "ne", "gt", "lt", "ge", "le", "between", "increasedBy", "decreasedBy", "percentChangeGreater" };
    public static readonly IReadOnlySet<string> ElementOperators = new HashSet<string>(StringComparer.Ordinal)
    { "exists", "notExists", "visible", "hidden", "enabled", "disabled", "selected", "notSelected" };
    public static readonly IReadOnlySet<string> DateOperators = new HashSet<string>(StringComparer.Ordinal)
    { "before", "after", "betweenDates", "isToday", "withinLast", "olderThan" };
    public static readonly IReadOnlySet<string> OtherOperators = new HashSet<string>(StringComparer.Ordinal)
    { "isTrue", "isFalse", "fileExists", "fileSizeGreater" };
    public static readonly IReadOnlySet<string> ValueTypes = new HashSet<string>(StringComparer.Ordinal) { "auto", "text", "number", "price", "date", "boolean" };
    public static bool IsKnownOperator(string op) => TextOperators.Contains(op) || NumberOperators.Contains(op) || ElementOperators.Contains(op) || DateOperators.Contains(op) || OtherOperators.Contains(op);
    /// <summary>Operators that take no right-hand value.</summary>
    public static bool IsUnary(string op) => op is "empty" or "notEmpty" or "isTrue" or "isFalse" or "isToday" or "fileExists" || ElementOperators.Contains(op);

    public delegate Task<ElementProbe> Probe(string selector, CancellationToken ct);

    public static async Task<ConditionDecision> DecideAsync(StepCondition condition, WorkflowVariables variables, Probe? probe, CancellationToken ct, Func<DateTimeOffset>? clock = null)
    {
        var trace = new List<string>();
        for (var i = 0; i < condition.Branches.Count; i++)
        {
            var branch = condition.Branches[i];
            var result = await EvaluateAsync(branch.When, variables, probe, trace, ct, clock ?? (() => DateTimeOffset.UtcNow), 0);
            trace.Add($"{(i == 0 ? "IF" : "ELSE IF " + (i + 1))} → {(result ? "TRUE" : "FALSE")}");
            if (result) return new(i, branch.Then, trace);
        }
        return new(-1, condition.Else, trace);
    }

    public static async Task<bool> EvaluateAsync(ConditionNode node, WorkflowVariables variables, Probe? probe, List<string> trace, CancellationToken ct, Func<DateTimeOffset> clock, int depth)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > WorkflowLogic.MaximumConditionDepth) throw new ConditionException("The condition is nested too deeply.");
        bool result;
        if (node.Type == "group")
        {
            if (node.Children.Count == 0) throw new ConditionException("A condition group is empty. Add a rule or remove the group.");
            if (node.Op == "or")
            {
                result = false;
                foreach (var child in node.Children) if (await EvaluateAsync(child, variables, probe, trace, ct, clock, depth + 1)) { result = true; break; }
            }
            else
            {
                result = true;
                foreach (var child in node.Children) if (!await EvaluateAsync(child, variables, probe, trace, ct, clock, depth + 1)) { result = false; break; }
            }
            if (node.Not) { result = !result; trace.Add($"NOT ({node.Op.ToUpperInvariant()} group) → {(result ? "TRUE" : "FALSE")}"); }
            return result;
        }
        string description;
        try { (result, description) = await RuleAsync(node, variables, probe, ct, clock); }
        catch (OperandException ex)
        {
            if (node.WhenMissing == "true" || node.WhenMissing == "false")
            {
                result = node.WhenMissing == "true";
                description = $"{Describe(node)}: {ex.Message} Treated as {(result ? "TRUE" : "FALSE")} by this rule's setting";
            }
            else throw new ConditionException($"Condition '{Describe(node)}' could not be evaluated: {ex.Message} The run stopped instead of guessing; set the rule's 'when missing' option if this is expected.");
        }
        if (node.Not) result = !result;
        trace.Add((node.Not ? "NOT " : "") + description + " → " + (result ? "TRUE" : "FALSE"));
        return result;
    }

    private sealed class OperandException(string message) : Exception(message);

    private static async Task<(bool, string)> RuleAsync(ConditionNode rule, WorkflowVariables variables, Probe? probe, CancellationToken ct, Func<DateTimeOffset> clock)
    {
        var op = rule.Operator;
        if (ElementOperators.Contains(op))
        {
            if (probe == null) throw new OperandException("element rules need a page, and none is open.");
            var selector = Value(rule.Selector, variables, "element");
            var state = await probe(selector, ct);
            var label = $"element {Short(selector)} ({state.Count} match{(state.Count == 1 ? "" : "es")})";
            if (op == "exists") return (state.Count > 0, label + " exists");
            if (op == "notExists") return (state.Count == 0, label + " does not exist");
            if (state.Count == 0) throw new OperandException("the element is not on the page.");
            if (state.Count > 1) throw new OperandException("the selector matches more than one element; narrow it.");
            return op switch
            {
                "visible" => (state.Visible, label + " is visible"),
                "hidden" => (!state.Visible, label + " is hidden"),
                "enabled" => (state.Enabled, label + " is enabled"),
                "disabled" => (!state.Enabled, label + " is disabled"),
                "selected" => (state.Checked ?? throw new OperandException("the element cannot be selected or checked."), label + " is selected"),
                _ => (!(state.Checked ?? throw new OperandException("the element cannot be selected or checked.")), label + " is not selected")
            };
        }
        var left = Value(rule.Left, variables, "left value");
        var shown = Show(rule.Left, left, variables);
        switch (op)
        {
            case "isTrue" or "isFalse":
                if (!ValueConversion.TryBoolean(left, out var flag)) throw new OperandException($"'{WorkflowVariables.Trim(left)}' is not true or false.");
                return (op == "isTrue" ? flag : !flag, $"{shown} is {(op == "isTrue" ? "true" : "false")}");
            case "fileExists":
                return (Path.IsPathFullyQualified(left) && File.Exists(left), $"file {shown} exists");
            case "fileSizeGreater":
                if (!Path.IsPathFullyQualified(left) || !File.Exists(left)) throw new OperandException("the file does not exist.");
                var limit = Number(Value(rule.Right, variables, "size"), "size");
                var size = new FileInfo(left).Length;
                return (size > limit, $"size of {shown} ({size:N0} bytes) > {limit:N0}");
            case "empty": return (left.Trim().Length == 0, $"{shown} is empty");
            case "notEmpty": return (left.Trim().Length > 0, $"{shown} is not empty");
        }
        if (DateOperators.Contains(op))
        {
            var date = Date(left);
            var now = clock();
            switch (op)
            {
                case "isToday": return (date.ToLocalTime().Date == now.ToLocalTime().Date, $"{shown} is today");
                case "withinLast" or "olderThan":
                    if (!ValueConversion.TryPeriod(Value(rule.Right, variables, "period"), out var period)) throw new OperandException("the period is not like 7d, 12h or 30m.");
                    return op == "withinLast" ? (date >= now - period && date <= now, $"{shown} within the last {rule.Right}") : (date < now - period, $"{shown} older than {rule.Right}");
                case "betweenDates":
                    var from = Date(Value(rule.Right, variables, "start date")); var to = Date(Value(rule.Right2, variables, "end date"));
                    return (date >= from && date <= to, $"{shown} between {from:yyyy-MM-dd} and {to:yyyy-MM-dd}");
                default:
                    var other = Date(Value(rule.Right, variables, "date"));
                    return op == "before" ? (date < other, $"{shown} before {other:O}") : (date > other, $"{shown} after {other:O}");
            }
        }
        var right = IsUnary(op) ? "" : Value(rule.Right, variables, "right value");
        var rightShown = Show(rule.Right, right, variables);
        var numeric = NumberOperators.Contains(op) || rule.ValueType is "number" or "price"
            || rule.ValueType == "auto" && op is "equals" or "notEquals" && StrictNumber(left) && StrictNumber(right);
        if (numeric && rule.ValueType != "text" && rule.ValueType != "boolean")
        {
            var (l, lc) = Amount(left, rule.ValueType); var (r, rc) = Amount(right, rule.ValueType);
            if (lc.Length > 0 && rc.Length > 0 && lc != rc) throw new OperandException($"the values are in different currencies ({lc} and {rc}) and are never compared as equal.");
            string Text(string verb) => $"{shown} {verb} {rightShown}";
            switch (op)
            {
                case "eq" or "equals": return (l == r, Text("="));
                case "ne" or "notEquals": return (l != r, Text("≠"));
                case "gt": return (l > r, Text(">"));
                case "lt": return (l < r, Text("<"));
                case "ge": return (l >= r, Text("≥"));
                case "le": return (l <= r, Text("≤"));
                case "between":
                    var (upper, uc) = Amount(Value(rule.Right2, variables, "upper bound"), rule.ValueType);
                    if (uc.Length > 0 && lc.Length > 0 && uc != lc) throw new OperandException("the bounds are in a different currency.");
                    return (l >= r && l <= upper, $"{shown} between {rightShown} and {rule.Right2}");
                case "increasedBy" or "decreasedBy" or "percentChangeGreater":
                    var (previous, pc) = Amount(Value(rule.Right2, variables, "compared value"), rule.ValueType);
                    if (pc.Length > 0 && lc.Length > 0 && pc != lc) throw new OperandException("the compared value is in a different currency.");
                    if (op == "percentChangeGreater")
                    {
                        if (previous == 0) throw new OperandException("a percentage change from zero is undefined.");
                        var percent = Math.Abs((l - previous) / previous * 100);
                        return (percent > r, $"change from {Format(previous)} to {Format(l)} ({percent:0.##} %) > {Format(r)} %");
                    }
                    var delta = l - previous;
                    return op == "increasedBy" ? (delta >= r, $"{shown} increased by ≥ {rightShown} (Δ {Format(delta)})") : (-delta >= r, $"{shown} decreased by ≥ {rightShown} (Δ {Format(delta)})");
            }
        }
        if (rule.ValueType == "boolean" && op is "equals" or "notEquals")
        {
            if (!ValueConversion.TryBoolean(left, out var lb) || !ValueConversion.TryBoolean(right, out var rb)) throw new OperandException("a value is not true or false.");
            return (op == "equals" ? lb == rb : lb != rb, $"{shown} {(op == "equals" ? "=" : "≠")} {rightShown}");
        }
        if (rule.ValueType == "date" && op is "equals" or "notEquals")
        {
            var same = Date(left) == Date(right);
            return (op == "equals" ? same : !same, $"{shown} {(op == "equals" ? "=" : "≠")} {rightShown}");
        }
        var comparison = rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return op switch
        {
            "equals" => (string.Equals(left.Trim(), right.Trim(), comparison), $"{shown} equals {rightShown}"),
            "notEquals" => (!string.Equals(left.Trim(), right.Trim(), comparison), $"{shown} does not equal {rightShown}"),
            "contains" => (left.Contains(right, comparison), $"{shown} contains {rightShown}"),
            "notContains" => (!left.Contains(right, comparison), $"{shown} does not contain {rightShown}"),
            "startsWith" => (left.TrimStart().StartsWith(right, comparison), $"{shown} starts with {rightShown}"),
            "endsWith" => (left.TrimEnd().EndsWith(right, comparison), $"{shown} ends with {rightShown}"),
            "matches" => (Matches(left, right, rule.IgnoreCase), $"{shown} matches /{WorkflowVariables.Trim(right)}/"),
            _ => throw new ConditionException($"Unknown comparison '{op}'.")
        };
    }

    internal static bool Matches(string input, string pattern, bool ignoreCase)
    {
        try { return Regex.IsMatch(input, pattern, (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
        catch (RegexMatchTimeoutException) { throw new OperandException("the regular expression took too long on this text."); }
        catch (ArgumentException) { throw new OperandException("the regular expression is invalid."); }
    }

    private static string Value(string template, WorkflowVariables variables, string what)
    {
        try { return variables.Resolve(template ?? ""); }
        catch (InvalidOperationException ex) { throw new OperandException(ex.Message); }
    }
    private static bool StrictNumber(string text) => decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    private static decimal Number(string text, string what) => ValueConversion.TryNumber(text, out var value) ? value : throw new OperandException($"the {what} '{WorkflowVariables.Trim(text)}' is not a number.");
    private static (decimal, string) Amount(string text, string type)
    {
        if (type == "price" || !StrictNumber(text))
        {
            var price = PriceParser.Parse(text);
            if (price.Amount is { } amount) return (amount, price.Currency);
            if (text.Trim().Length == 0) throw new OperandException("the value is empty.");
            throw new OperandException($"'{WorkflowVariables.Trim(text)}' is not a number or price.");
        }
        return (decimal.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture), "");
    }
    private static DateTimeOffset Date(string text) => ValueConversion.TryDate(text, out var date) ? date : throw new OperandException($"'{WorkflowVariables.Trim(text)}' is not a date.");
    private static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static string Short(string text) => WorkflowVariables.Trim(text);

    /// <summary>The operand as written, with its value when it came from a variable (runtime inputs stay hidden).</summary>
    private static string Show(string template, string value, WorkflowVariables variables)
    {
        var names = WorkflowVariables.ReferencedNames(template).ToArray();
        if (names.Length == 0) return "'" + WorkflowVariables.Trim(value) + "'";
        if (names.Any(variables.IsProtected)) return template + " (runtime value hidden)";
        return template + " ('" + WorkflowVariables.Trim(value) + "')";
    }

    public static string Describe(ConditionNode node)
    {
        if (node.Type == "group")
            return (node.Not ? "NOT " : "") + "(" + string.Join(node.Op == "or" ? " OR " : " AND ", node.Children.Select(Describe)) + ")";
        var op = OperatorText(node.Operator);
        var text = ElementOperators.Contains(node.Operator) ? $"element {Short(node.Selector)} {op}"
            : IsUnary(node.Operator) ? $"{Short(node.Left)} {op}"
            : node.Operator is "between" or "betweenDates" ? $"{Short(node.Left)} between {Short(node.Right)} and {Short(node.Right2)}"
            : node.Operator is "increasedBy" or "decreasedBy" or "percentChangeGreater" ? $"{Short(node.Left)} {op} {Short(node.Right)} vs {Short(node.Right2)}"
            : $"{Short(node.Left)} {op} {Short(node.Right)}";
        return (node.Not ? "NOT " : "") + text;
    }

    public static string OperatorText(string op) => op switch
    {
        "equals" => "equals", "notEquals" => "does not equal", "contains" => "contains", "notContains" => "does not contain",
        "startsWith" => "starts with", "endsWith" => "ends with", "matches" => "matches regex", "empty" => "is empty", "notEmpty" => "is not empty",
        "eq" => "=", "ne" => "≠", "gt" => ">", "lt" => "<", "ge" => "≥", "le" => "≤", "between" => "between",
        "increasedBy" => "increased by at least", "decreasedBy" => "decreased by at least", "percentChangeGreater" => "% change greater than",
        "exists" => "exists", "notExists" => "does not exist", "visible" => "is visible", "hidden" => "is hidden", "enabled" => "is enabled",
        "disabled" => "is disabled", "selected" => "is selected", "notSelected" => "is not selected",
        "before" => "is before", "after" => "is after", "betweenDates" => "is between", "isToday" => "is today", "withinLast" => "is within the last", "olderThan" => "is older than",
        "isTrue" => "is true", "isFalse" => "is false", "fileExists" => "file exists", "fileSizeGreater" => "file size greater than (bytes)",
        _ => op
    };
}
