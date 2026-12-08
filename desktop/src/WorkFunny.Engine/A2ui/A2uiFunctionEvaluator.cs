using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WorkFunny.Engine.A2ui;

/// <summary>
/// Pure, allowlist-only built-in function evaluator for A2UI 1.0 expressions.
/// Enforces a hard nesting cap of <see cref="MaxNestingDepth"/> (5) and uses
/// zero reflection, zero dynamic code generation, and zero eval.
/// </summary>
public static class A2uiFunctionEvaluator
{
    public const int MaxNestingDepth = 5;

    private static readonly HashSet<string> AllowedFunctions = new(StringComparer.Ordinal)
    {
        // String
        "concat", "upper", "lower", "trim", "substring", "length", "replace", "contains",
        // Math
        "add", "sub", "mul", "div", "min", "max", "round", "abs",
        // Logic & comparison
        "eq", "neq", "gt", "gte", "lt", "lte", "and", "or", "not", "if", "coalesce",
        // Formatting & data access
        "formatNumber", "formatPercent", "get"
    };

    private static readonly string[] ForbiddenTokens =
    [
        "__proto__", "constructor", "prototype",
        "system.", "type.gettype", "assembly.load", "process.start",
        "reflection", "eval(", "function(", "activat"
    ];

    public static bool IsAllowedFunction(string name)
        => !string.IsNullOrWhiteSpace(name) && AllowedFunctions.Contains(name);

    /// <summary>
    /// Evaluates a property value (which may be a literal, a structured call object
    /// <c>{ "call": "...", "args": [...] }</c>, or a <c>{{ ... }}</c> / <c>${ ... }</c> expression).
    /// </summary>
    public static bool TryEvaluate(
        JsonElement value,
        IReadOnlyDictionary<string, JsonElement> data,
        out JsonElement evaluated,
        out string? error)
    {
        try
        {
            var result = EvaluateElement(value, data, depth: 0);
            evaluated = SerializeToElement(result);
            error = null;
            return true;
        }
        catch (A2uiExpressionException ex)
        {
            evaluated = default;
            error = ex.Message;
            return false;
        }
    }

    private static object? EvaluateElement(
        JsonElement element,
        IReadOnlyDictionary<string, JsonElement> data,
        int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new A2uiExpressionException(
                $"A2UI function nesting depth {depth} exceeds maximum allowed depth of {MaxNestingDepth}.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("call", out var callProp) && callProp.ValueKind == JsonValueKind.String)
                {
                    var fnName = callProp.GetString() ?? string.Empty;
                    var nextDepth = depth + 1;
                    if (nextDepth > MaxNestingDepth)
                    {
                        throw new A2uiExpressionException(
                            $"A2UI function nesting depth {nextDepth} exceeds maximum allowed depth of {MaxNestingDepth}.");
                    }

                    EnsureAllowedFunctionName(fnName);

                    var argValues = new List<object?>();
                    if (element.TryGetProperty("args", out var argsProp))
                    {
                        if (argsProp.ValueKind != JsonValueKind.Array)
                        {
                            throw new A2uiExpressionException($"Function '{fnName}' 'args' must be an array.");
                        }

                        foreach (var arg in argsProp.EnumerateArray())
                        {
                            argValues.Add(EvaluateElement(arg, data, nextDepth));
                        }
                    }

                    return InvokeAllowlisted(fnName, argValues, data);
                }

                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    dict[prop.Name] = EvaluateElement(prop.Value, data, depth);
                }
                return dict;

            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(EvaluateElement(item, data, depth));
                }
                return list;

            case JsonValueKind.String:
                var raw = element.GetString() ?? string.Empty;
                return EvaluateStringIfExpression(raw, data, depth);

            case JsonValueKind.Number:
                if (element.TryGetInt64(out var l))
                {
                    return (double)l;
                }
                return element.GetDouble();

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            default:
                return null;
        }
    }

    private static object? EvaluateStringIfExpression(
        string raw,
        IReadOnlyDictionary<string, JsonElement> data,
        int baseDepth)
    {
        var trimmed = raw.Trim();
        string? expr = null;

        if (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal))
        {
            expr = trimmed[2..^2].Trim();
        }
        else if (trimmed.StartsWith("${", StringComparison.Ordinal) && trimmed.EndsWith("}", StringComparison.Ordinal))
        {
            expr = trimmed[2..^1].Trim();
        }

        if (expr is null)
        {
            return raw;
        }

        RejectForbiddenTokens(expr);
        var parser = new ExpressionParser(expr, data, baseDepth);
        var result = parser.ParseExpression(baseDepth);
        parser.EnsureEnd();
        return result;
    }

    private static void RejectForbiddenTokens(string expr)
    {
        var lower = expr.ToLowerInvariant();
        foreach (var token in ForbiddenTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                throw new A2uiExpressionException($"Forbidden expression token '{token}' detected.");
            }
        }
    }

    private static void EnsureAllowedFunctionName(string fnName)
    {
        RejectForbiddenTokens(fnName);
        if (!AllowedFunctions.Contains(fnName))
        {
            throw new A2uiExpressionException(
                $"Function '{fnName}' is not in the A2UI pure allowlist.");
        }
    }

    private static object? InvokeAllowlisted(
        string name,
        IReadOnlyList<object?> args,
        IReadOnlyDictionary<string, JsonElement> data)
    {
        switch (name)
        {
            case "concat":
            {
                var sb = new StringBuilder();
                foreach (var a in args)
                {
                    sb.Append(ToStringValue(a));
                }
                return sb.ToString();
            }
            case "upper":
                return args.Count > 0 ? ToStringValue(args[0]).ToUpperInvariant() : string.Empty;
            case "lower":
                return args.Count > 0 ? ToStringValue(args[0]).ToLowerInvariant() : string.Empty;
            case "trim":
                return args.Count > 0 ? ToStringValue(args[0]).Trim() : string.Empty;
            case "length":
                return args.Count > 0 ? (double)ToStringValue(args[0]).Length : 0d;
            case "substring":
            {
                if (args.Count < 2) throw new A2uiExpressionException("substring requires at least 2 arguments.");
                var s = ToStringValue(args[0]);
                var start = Math.Clamp((int)ToNumber(args[1]), 0, s.Length);
                if (args.Count >= 3)
                {
                    var len = Math.Clamp((int)ToNumber(args[2]), 0, s.Length - start);
                    return s.Substring(start, len);
                }
                return s.Substring(start);
            }
            case "replace":
            {
                if (args.Count < 3) throw new A2uiExpressionException("replace requires 3 arguments.");
                return ToStringValue(args[0]).Replace(ToStringValue(args[1]), ToStringValue(args[2]), StringComparison.Ordinal);
            }
            case "contains":
            {
                if (args.Count < 2) throw new A2uiExpressionException("contains requires 2 arguments.");
                return ToStringValue(args[0]).Contains(ToStringValue(args[1]), StringComparison.Ordinal);
            }
            case "add":
            {
                double sum = 0;
                foreach (var a in args) sum += ToNumber(a);
                return sum;
            }
            case "sub":
            {
                if (args.Count < 2) throw new A2uiExpressionException("sub requires 2 arguments.");
                return ToNumber(args[0]) - ToNumber(args[1]);
            }
            case "mul":
            {
                double prod = 1;
                foreach (var a in args) prod *= ToNumber(a);
                return prod;
            }
            case "div":
            {
                if (args.Count < 2) throw new A2uiExpressionException("div requires 2 arguments.");
                var denom = ToNumber(args[1]);
                if (Math.Abs(denom) < double.Epsilon) throw new A2uiExpressionException("Division by zero in A2UI div().");
                return ToNumber(args[0]) / denom;
            }
            case "min":
                if (args.Count == 0) throw new A2uiExpressionException("min requires at least 1 argument.");
                return args.Select(ToNumber).Min();
            case "max":
                if (args.Count == 0) throw new A2uiExpressionException("max requires at least 1 argument.");
                return args.Select(ToNumber).Max();
            case "round":
            {
                if (args.Count < 1) throw new A2uiExpressionException("round requires at least 1 argument.");
                var digits = args.Count >= 2 ? Math.Clamp((int)ToNumber(args[1]), 0, 10) : 0;
                return Math.Round(ToNumber(args[0]), digits, MidpointRounding.AwayFromZero);
            }
            case "abs":
                return args.Count > 0 ? Math.Abs(ToNumber(args[0])) : 0d;
            case "eq":
                return args.Count >= 2 && AreEqual(args[0], args[1]);
            case "neq":
                return args.Count >= 2 && !AreEqual(args[0], args[1]);
            case "gt":
                return args.Count >= 2 && ToNumber(args[0]) > ToNumber(args[1]);
            case "gte":
                return args.Count >= 2 && ToNumber(args[0]) >= ToNumber(args[1]);
            case "lt":
                return args.Count >= 2 && ToNumber(args[0]) < ToNumber(args[1]);
            case "lte":
                return args.Count >= 2 && ToNumber(args[0]) <= ToNumber(args[1]);
            case "and":
                return args.All(ToBool);
            case "or":
                return args.Any(ToBool);
            case "not":
                return args.Count > 0 && !ToBool(args[0]);
            case "if":
            {
                if (args.Count < 3) throw new A2uiExpressionException("if requires 3 arguments.");
                return ToBool(args[0]) ? args[1] : args[2];
            }
            case "coalesce":
                return args.FirstOrDefault(a => a is not null && (a is not string s || s.Length > 0));
            case "formatNumber":
            {
                if (args.Count < 1) throw new A2uiExpressionException("formatNumber requires at least 1 argument.");
                var digits = args.Count >= 2 ? Math.Clamp((int)ToNumber(args[1]), 0, 6) : 2;
                return ToNumber(args[0]).ToString($"N{digits}", CultureInfo.InvariantCulture);
            }
            case "formatPercent":
            {
                if (args.Count < 1) throw new A2uiExpressionException("formatPercent requires at least 1 argument.");
                var digits = args.Count >= 2 ? Math.Clamp((int)ToNumber(args[1]), 0, 4) : 1;
                return (ToNumber(args[0]) * 100d).ToString($"F{digits}", CultureInfo.InvariantCulture) + "%";
            }
            case "get":
            {
                if (args.Count < 1) throw new A2uiExpressionException("get requires a path argument.");
                var path = ToStringValue(args[0]);
                return ResolveDataPath(path, data);
            }
            default:
                throw new A2uiExpressionException($"Function '{name}' is not in the A2UI pure allowlist.");
        }
    }

    private static object? ResolveDataPath(string path, IReadOnlyDictionary<string, JsonElement> data)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        RejectForbiddenTokens(path);
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !data.TryGetValue(parts[0], out var current))
        {
            return null;
        }

        for (var i = 1; i < parts.Length; i++)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(parts[i], out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => current.Clone()
        };
    }

    private static string ToStringValue(object? v) => v switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "true" : "false",
        double d => d.ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? string.Empty
    };

    private static double ToNumber(object? v) => v switch
    {
        null => 0d,
        double d => d,
        int i => i,
        long l => l,
        bool b => b ? 1d : 0d,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw new A2uiExpressionException($"Cannot convert '{v}' to number.")
    };

    private static bool ToBool(object? v) => v switch
    {
        null => false,
        bool b => b,
        double d => Math.Abs(d) > double.Epsilon,
        string s => !string.IsNullOrEmpty(s) && !string.Equals(s, "false", StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    private static bool AreEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is double da && b is double db) return Math.Abs(da - db) < 1e-9;
        return string.Equals(ToStringValue(a), ToStringValue(b), StringComparison.Ordinal);
    }

    private static JsonElement SerializeToElement(object? value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private sealed class ExpressionParser
    {
        private readonly string _src;
        private readonly IReadOnlyDictionary<string, JsonElement> _data;
        private int _pos;

        public ExpressionParser(string src, IReadOnlyDictionary<string, JsonElement> data, int _)
        {
            _src = src;
            _data = data;
        }

        public void EnsureEnd()
        {
            SkipWhitespace();
            if (_pos < _src.Length)
            {
                throw new A2uiExpressionException($"Unexpected trailing characters in expression at position {_pos}.");
            }
        }

        public object? ParseExpression(int depth)
        {
            SkipWhitespace();
            if (_pos >= _src.Length)
            {
                throw new A2uiExpressionException("Unexpected end of A2UI expression.");
            }

            var ch = _src[_pos];
            if (ch == '\'' || ch == '"')
            {
                return ParseStringLiteral(ch);
            }

            if (char.IsDigit(ch) || (ch == '-' && _pos + 1 < _src.Length && char.IsDigit(_src[_pos + 1])))
            {
                return ParseNumberLiteral();
            }

            var ident = ParseIdentifier();
            SkipWhitespace();

            if (_pos < _src.Length && _src[_pos] == '(')
            {
                var nextDepth = depth + 1;
                if (nextDepth > MaxNestingDepth)
                {
                    throw new A2uiExpressionException(
                        $"A2UI function nesting depth {nextDepth} exceeds maximum allowed depth of {MaxNestingDepth}.");
                }

                EnsureAllowedFunctionName(ident);
                _pos++; // consume '('
                var args = new List<object?>();
                SkipWhitespace();
                if (_pos < _src.Length && _src[_pos] != ')')
                {
                    while (true)
                    {
                        args.Add(ParseExpression(nextDepth));
                        SkipWhitespace();
                        if (_pos < _src.Length && _src[_pos] == ',')
                        {
                            _pos++;
                            continue;
                        }
                        break;
                    }
                }

                if (_pos >= _src.Length || _src[_pos] != ')')
                {
                    throw new A2uiExpressionException($"Missing closing ')' for function '{ident}'.");
                }

                _pos++; // consume ')'
                return InvokeAllowlisted(ident, args, _data);
            }

            if (string.Equals(ident, "true", StringComparison.Ordinal)) return true;
            if (string.Equals(ident, "false", StringComparison.Ordinal)) return false;
            if (string.Equals(ident, "null", StringComparison.Ordinal)) return null;

            return ResolveDataPath(ident, _data);
        }

        private string ParseStringLiteral(char quote)
        {
            _pos++; // opening quote
            var sb = new StringBuilder();
            while (_pos < _src.Length)
            {
                var c = _src[_pos++];
                if (c == '\\' && _pos < _src.Length)
                {
                    sb.Append(_src[_pos++]);
                    continue;
                }
                if (c == quote)
                {
                    return sb.ToString();
                }
                sb.Append(c);
            }
            throw new A2uiExpressionException("Unterminated string literal in A2UI expression.");
        }

        private double ParseNumberLiteral()
        {
            var start = _pos;
            if (_src[_pos] == '-') _pos++;
            while (_pos < _src.Length && (char.IsDigit(_src[_pos]) || _src[_pos] == '.'))
            {
                _pos++;
            }
            var slice = _src[start.._pos];
            if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                throw new A2uiExpressionException($"Invalid number literal '{slice}'.");
            }
            return val;
        }

        private string ParseIdentifier()
        {
            var start = _pos;
            while (_pos < _src.Length && (char.IsLetterOrDigit(_src[_pos]) || _src[_pos] is '_' or '.'))
            {
                _pos++;
            }
            if (_pos == start)
            {
                throw new A2uiExpressionException($"Expected identifier at position {_pos}.");
            }
            return _src[start.._pos];
        }

        private void SkipWhitespace()
        {
            while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
            {
                _pos++;
            }
        }
    }

    private sealed class A2uiExpressionException(string message) : Exception(message);
}
