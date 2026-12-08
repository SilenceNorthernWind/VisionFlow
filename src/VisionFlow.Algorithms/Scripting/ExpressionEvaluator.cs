using System.Globalization;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Scripting;

public sealed class ExpressionException : Exception
{
    public ExpressionException(string message) : base(message)
    {
    }
}

/// <summary>
/// 轻量数学表达式解析器：支持 A~F 变量、点成员（A.x / A.y）、四则运算、取模、乘方、括号，
/// 以及 Math.Abs / Math.Sqrt / Math.Log / Math.Pow / Min / Max / Avg 等函数。
/// 点位还可以直接用 Distance(A,B)、DeltaX(A,B)、AngleDeg(A,B) 参与计算。
/// 不执行任意代码，适合在数据计算节点里安全地处理公式。
/// </summary>
public static class ExpressionEvaluator
{
    public static double Evaluate(
        string expression,
        IReadOnlyDictionary<string, double> variables,
        IReadOnlyDictionary<string, object?>? objects = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new ExpressionException("计算公式为空。");
        }

        var normalized = Normalize(expression);
        var parser = new Parser(
            normalized,
            variables ?? new Dictionary<string, double>(),
            objects);
        var value = parser.ParseExpression();
        parser.EnsureEnd();

        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ExpressionException("计算结果不是有限数值。");
        }

        return value;
    }

    private static string Normalize(string expression)
        => expression
            .Replace('（', '(')
            .Replace('）', ')')
            .Replace('，', ',')
            .Replace('×', '*')
            .Replace('÷', '/')
            .Replace('−', '-')
            .Replace('＋', '+');

    private sealed class Parser
    {
        private readonly string _text;
        private readonly IReadOnlyDictionary<string, double> _variables;
        private readonly IReadOnlyDictionary<string, object?>? _objects;
        private int _position;

        public Parser(
            string text,
            IReadOnlyDictionary<string, double> variables,
            IReadOnlyDictionary<string, object?>? objects = null)
        {
            _text = text;
            _variables = new Dictionary<string, double>(variables, StringComparer.OrdinalIgnoreCase);
            _objects = objects;
        }

        public double ParseExpression() => ParseAdditive();

        public void EnsureEnd()
        {
            SkipWhiteSpace();
            if (_position < _text.Length)
            {
                throw new ExpressionException($"公式在第 {_position + 1} 个字符处有多余内容“{_text[_position]}”。");
            }
        }

        private double ParseAdditive()
        {
            var value = ParseMultiplicative();

            while (true)
            {
                SkipWhiteSpace();
                var op = Peek();
                if (op != '+' && op != '-')
                {
                    return value;
                }

                _position++;
                var right = ParseMultiplicative();
                value = op == '+' ? value + right : value - right;
            }
        }

        private double ParseMultiplicative()
        {
            var value = ParseUnary();

            while (true)
            {
                SkipWhiteSpace();
                var op = Peek();
                if (op != '*' && op != '/' && op != '%')
                {
                    return value;
                }

                _position++;
                var right = ParseUnary();
                value = op switch
                {
                    '*' => value * right,
                    '/' => Math.Abs(right) < 1e-12
                        ? throw new DivideByZeroException("除数为 0，无法计算。")
                        : value / right,
                    _ => Math.Abs(right) < 1e-12
                        ? throw new DivideByZeroException("取模的除数为 0，无法计算。")
                        : value % right
                };
            }
        }

        private double ParseUnary()
        {
            SkipWhiteSpace();
            var op = Peek();
            if (op == '+')
            {
                _position++;
                return ParseUnary();
            }

            if (op == '-')
            {
                _position++;
                return -ParseUnary();
            }

            return ParsePower();
        }

        private double ParsePower()
        {
            var value = ParsePrimary();
            SkipWhiteSpace();
            if (Peek() != '^')
            {
                return value;
            }

            _position++;
            // 乘方右结合：2^3^2 = 2^(3^2)。
            return Math.Pow(value, ParseUnary());
        }

        private double ParsePrimary()
        {
            SkipWhiteSpace();
            if (_position >= _text.Length)
            {
                throw new ExpressionException("公式不完整，缺少数值或右括号。");
            }

            var current = Peek();
            if (current == '(')
            {
                _position++;
                var value = ParseExpression();
                SkipWhiteSpace();
                if (Peek() != ')')
                {
                    throw new ExpressionException("缺少右括号“)”。");
                }

                _position++;
                return value;
            }

            if (char.IsDigit(current) || current == '.')
            {
                return ParseNumber();
            }

            if (char.IsLetter(current) || current == '_')
            {
                return ParseIdentifier();
            }

            throw new ExpressionException($"无法解析字符“{current}”（位置 {_position + 1}）。");
        }

        private double ParseNumber()
        {
            var start = _position;
            var hasExponent = false;

            while (_position < _text.Length)
            {
                var c = _text[_position];
                if (char.IsDigit(c) || c == '.')
                {
                    _position++;
                    continue;
                }

                if ((c == 'e' || c == 'E') && !hasExponent)
                {
                    var next = _position + 1 < _text.Length ? _text[_position + 1] : '\0';
                    if (char.IsDigit(next) || next == '+' || next == '-')
                    {
                        hasExponent = true;
                        _position += 2;
                        continue;
                    }
                }

                break;
            }

            var raw = _text[start.._position];
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                throw new ExpressionException($"无效数值“{raw}”。");
            }

            return number;
        }

        private double ParseIdentifier()
        {
            var start = _position;
            while (_position < _text.Length)
            {
                var c = _text[_position];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '.')
                {
                    _position++;
                    continue;
                }

                break;
            }

            var name = _text[start.._position];
            SkipWhiteSpace();

            if (Peek() == '(')
            {
                _position++;

                if (IsObjectFunction(name))
                {
                    var objectArgs = new List<object?>();
                    SkipWhiteSpace();
                    if (Peek() != ')')
                    {
                        while (true)
                        {
                            objectArgs.Add(ParseRawArgument());
                            SkipWhiteSpace();
                            if (Peek() == ',')
                            {
                                _position++;
                                continue;
                            }

                            break;
                        }
                    }

                    SkipWhiteSpace();
                    if (Peek() != ')')
                    {
                        throw new ExpressionException($"函数“{name}”缺少右括号。");
                    }

                    _position++;
                    return CallObjectFunction(name, objectArgs);
                }

                var args = new List<double>();
                SkipWhiteSpace();
                if (Peek() != ')')
                {
                    while (true)
                    {
                        args.Add(ParseExpression());
                        SkipWhiteSpace();
                        if (Peek() == ',')
                        {
                            _position++;
                            continue;
                        }

                        break;
                    }
                }

                SkipWhiteSpace();
                if (Peek() != ')')
                {
                    throw new ExpressionException($"函数“{name}”缺少右括号。");
                }

                _position++;
                return CallFunction(name, args);
            }

            if (_variables.TryGetValue(name, out var variable))
            {
                return variable;
            }

            if (TryResolveObjectMember(name, out var memberValue))
            {
                return memberValue;
            }

            var constantName = name.StartsWith("Math.", StringComparison.OrdinalIgnoreCase) ? name[5..] : name;
            if (string.Equals(constantName, "pi", StringComparison.OrdinalIgnoreCase))
            {
                return Math.PI;
            }

            if (string.Equals(constantName, "e", StringComparison.OrdinalIgnoreCase))
            {
                return Math.E;
            }

            throw new ExpressionException($"未知变量或函数“{name}”。可用变量：A、B、C、D、E、F。");
        }

        /// <summary>解析对象成员，例如 A.x、B.y、Result.Score、Geometry.Angle。</summary>
        private bool TryResolveObjectMember(string name, out double value)
        {
            value = 0;
            if (_objects is null)
            {
                return false;
            }

            var dot = name.LastIndexOf('.');
            if (dot <= 0 || dot >= name.Length - 1)
            {
                return false;
            }

            var objectName = name[..dot];
            var member = name[(dot + 1)..];
            if (!_objects.TryGetValue(objectName, out var raw) || raw is null)
            {
                return false;
            }

            return TryReadMember(raw, member, out value);
        }

        private static bool TryReadMember(object raw, string member, out double value)
        {
            IReadOnlyDictionary<string, double>? map = raw switch
            {
                PointData point => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X"] = point.X,
                    ["Y"] = point.Y
                },
                PoseData pose => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X"] = pose.X,
                    ["Y"] = pose.Y,
                    ["Angle"] = pose.Angle,
                    ["Scale"] = pose.Scale
                },
                ResultRect rect => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X"] = rect.X,
                    ["Y"] = rect.Y,
                    ["Width"] = rect.Width,
                    ["Height"] = rect.Height,
                    ["Right"] = rect.Right,
                    ["Bottom"] = rect.Bottom,
                    ["CenterX"] = rect.Center.X,
                    ["CenterY"] = rect.Center.Y
                },
                VisionResultItem item => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Score"] = item.Score,
                    ["Angle"] = item.Angle,
                    ["X"] = item.Center?.X ?? item.Roi?.Center.X ?? 0,
                    ["Y"] = item.Center?.Y ?? item.Roi?.Center.Y ?? 0
                },
                NodeData node => node.ToMetrics(),
                _ => null
            };

            value = 0;
            if (map is null)
            {
                return false;
            }

            if (map.TryGetValue(member, out value))
            {
                return true;
            }

            switch (member.ToLowerInvariant())
            {
                case "cx":
                case "centerx":
                    if (map.TryGetValue("X", out value)) return true;
                    break;
                case "cy":
                case "centery":
                    if (map.TryGetValue("Y", out value)) return true;
                    break;
                case "r":
                case "radius":
                    if (map.TryGetValue("Radius", out value)) return true;
                    break;
            }

            value = 0;
            return false;
        }

        private static double CallFunction(string rawName, IReadOnlyList<double> args)
        {
            var name = rawName.StartsWith("Math.", StringComparison.OrdinalIgnoreCase)
                ? rawName[5..]
                : rawName;

            double Require(int count, string display)
            {
                if (args.Count != count)
                {
                    throw new ExpressionException($"函数 {display} 需要 {count} 个参数，实际 {args.Count} 个。");
                }

                return 0;
            }

            switch (name.ToLowerInvariant())
            {
                case "abs":
                    Require(1, "Abs");
                    return Math.Abs(args[0]);
                case "sqrt":
                    Require(1, "Sqrt");
                    return args[0] < 0
                        ? throw new ExpressionException("Sqrt 的参数不能为负数。")
                        : Math.Sqrt(args[0]);
                case "pow":
                    Require(2, "Pow");
                    return Math.Pow(args[0], args[1]);
                case "round":
                    Require(1, "Round");
                    return Math.Round(args[0], MidpointRounding.AwayFromZero);
                case "floor":
                    Require(1, "Floor");
                    return Math.Floor(args[0]);
                case "ceil":
                case "ceiling":
                    Require(1, "Ceiling");
                    return Math.Ceiling(args[0]);
                case "truncate":
                    Require(1, "Truncate");
                    return Math.Truncate(args[0]);
                case "sign":
                    Require(1, "Sign");
                    return Math.Sign(args[0]);
                case "log":
                    if (args.Count == 1)
                    {
                        return args[0] <= 0
                            ? throw new ExpressionException("Log 的参数必须大于 0。")
                            : Math.Log(args[0]);
                    }

                    Require(2, "Log");
                    return args[0] <= 0 || args[1] <= 0 || Math.Abs(args[1] - 1) < 1e-12
                        ? throw new ExpressionException("Log(x, base) 要求 x > 0 且 base > 0、base ≠ 1。")
                        : Math.Log(args[0], args[1]);
                case "log10":
                    Require(1, "Log10");
                    return args[0] <= 0
                        ? throw new ExpressionException("Log10 的参数必须大于 0。")
                        : Math.Log10(args[0]);
                case "exp":
                    Require(1, "Exp");
                    return Math.Exp(args[0]);
                case "sin":
                    Require(1, "Sin");
                    return Math.Sin(args[0]);
                case "cos":
                    Require(1, "Cos");
                    return Math.Cos(args[0]);
                case "tan":
                    Require(1, "Tan");
                    return Math.Tan(args[0]);
                case "asin":
                    Require(1, "Asin");
                    return Math.Asin(args[0]);
                case "acos":
                    Require(1, "Acos");
                    return Math.Acos(args[0]);
                case "atan":
                    Require(1, "Atan");
                    return Math.Atan(args[0]);
                case "atan2":
                    Require(2, "Atan2");
                    return Math.Atan2(args[0], args[1]);
                case "min":
                    return RequireAtLeast(args, 1, "Min").Min();
                case "max":
                    return RequireAtLeast(args, 1, "Max").Max();
                case "avg":
                case "average":
                case "mean":
                    return RequireAtLeast(args, 1, "Avg").Average();
                case "sum":
                    return RequireAtLeast(args, 1, "Sum").Sum();
                default:
                    throw new ExpressionException($"不支持的函数“{rawName}”。");
            }
        }

        private static bool IsObjectFunction(string name)
        {
            var shortName = name.StartsWith("Math.", StringComparison.OrdinalIgnoreCase) ? name[5..] : name;
            return shortName.ToLowerInvariant() is "distance" or "dist" or "deltax" or "deltay"
                or "angledeg" or "anglebetween" or "midx" or "midy";
        }

        private object? ParseRawArgument()
        {
            SkipWhiteSpace();
            var start = _position;
            var depth = 0;

            while (_position < _text.Length)
            {
                var current = _text[_position];
                if (current == '(')
                {
                    depth++;
                }
                else if (current == ')')
                {
                    if (depth == 0)
                    {
                        break;
                    }

                    depth--;
                }
                else if (current == ',' && depth == 0)
                {
                    break;
                }

                _position++;
            }

            var raw = _text[start.._position].Trim();
            if (raw.Length == 0)
            {
                throw new ExpressionException("函数参数为空。");
            }

            if (_objects is not null && _objects.TryGetValue(raw, out var value) && value is not null)
            {
                return value;
            }

            var nested = new Parser(raw, _variables, _objects);
            var number = nested.ParseExpression();
            nested.EnsureEnd();
            return number;
        }

        private static double CallObjectFunction(string rawName, IReadOnlyList<object?> args)
        {
            var name = (rawName.StartsWith("Math.", StringComparison.OrdinalIgnoreCase) ? rawName[5..] : rawName)
                .ToLowerInvariant();

            if (args.Count == 4
                && args.All(a => a is double)
                && name is "distance" or "dist" or "deltax" or "deltay" or "angledeg" or "midx" or "midy")
            {
                var x1 = (double)args[0]!;
                var y1 = (double)args[1]!;
                var x2 = (double)args[2]!;
                var y2 = (double)args[3]!;
                return name switch
                {
                    "distance" or "dist" => Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)),
                    "deltax" => x2 - x1,
                    "deltay" => y2 - y1,
                    "angledeg" => Math.Atan2(y2 - y1, x2 - x1) * 180 / Math.PI,
                    "midx" => (x1 + x2) / 2,
                    _ => (y1 + y2) / 2
                };
            }

            if (args.Count < 2)
            {
                throw new ExpressionException($"函数 {rawName} 需要两个点位参数，例如 {rawName}(A,B)。");
            }

            var a = ToPoint(args[0]);
            var b = ToPoint(args[1]);
            if (a is null || b is null)
            {
                throw new ExpressionException($"函数 {rawName} 的参数不是有效点位，请连接 Result / Geometry / Point 端口。");
            }

            return name switch
            {
                "distance" or "dist" => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)),
                "deltax" => b.X - a.X,
                "deltay" => b.Y - a.Y,
                "angledeg" or "anglebetween" => Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI,
                "midx" => (a.X + b.X) / 2,
                _ => (a.Y + b.Y) / 2
            };
        }

        private static PointData? ToPoint(object? value) => value switch
        {
            PointData point => point,
            PoseData pose => new PointData(pose.X, pose.Y),
            GeometryData geometry => new PointData(geometry.X, geometry.Y),
            VisionResultData result => result.Point,
            _ => PointData.Parse(value)
        };

        private static IReadOnlyList<double> RequireAtLeast(IReadOnlyList<double> args, int count, string display)
        {
            if (args.Count < count)
            {
                throw new ExpressionException($"函数 {display} 至少需要 {count} 个参数。");
            }

            return args;
        }

        private char Peek() => _position < _text.Length ? _text[_position] : '\0';

        private void SkipWhiteSpace()
        {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
            {
                _position++;
            }
        }
    }
}