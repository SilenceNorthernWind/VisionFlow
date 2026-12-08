using System.Globalization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 变量运算：把输入或表达式的结果保存到本次运行的共享变量中，
/// 后续节点可以用“表达式”模式按变量名引用（例如 count * 1.5 + offset）。
/// </summary>
[AlgorithmNode("logic.variable")]
public sealed class VariableNode : AlgorithmNodeBase
{
    private const string VarPrefix = "var:";

    private static readonly string[] Modes = { "设置", "四则运算", "表达式" };

    private static readonly string[] Operators = { "加", "减", "乘", "除", "取模", "最大值", "最小值" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.variable",
        DisplayName = "变量运算",
        Category = "数据",
        Description = "把数值/文本保存为变量，或用表达式引用已有变量做加减乘除，供后续条件、通信与数据模块使用。",
        Icon = "VariableBox",
        AccentColor = "#7E57C2",
        Inputs = new List<PortDefinition>
        {
            new("A", "输入A", "Any", true),
            new("B", "输入B", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Value", "变量值", "Any"),
            new("Text", "文本", "Text"),
            new("Message", "说明", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Name", "变量名", "result", "后续表达式用它引用；重名会覆盖"),
            ParameterDefinition.Choice("Mode", "运算方式", Modes, "设置"),
            ParameterDefinition.Text("Value", "字面值", "0", "输入A为空时使用"),
            ParameterDefinition.Choice("Operator", "运算符", Operators, "加", "四则运算模式下使用"),
            ParameterDefinition.Text("Expression", "表达式", "a + b", "支持变量名、a/b、pi 及 min/max/abs/round/sqrt/pow")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var name = context.Parameters.GetString("Name", "result").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "result";
        }

        var mode = context.Parameters.GetString("Mode", "设置");
        var inputA = context.GetInput("A");
        var inputB = context.GetInput("B");

        object value;
        string message;

        try
        {
            if (string.Equals(mode, "表达式", StringComparison.OrdinalIgnoreCase))
            {
                var expression = context.Parameters.GetString("Expression", "a + b");
                var evaluator = new NumericExpression(expression, token => Resolve(context, token, inputA, inputB));
                var number = evaluator.Evaluate();
                value = number;
                message = $"{name} = {expression} = {Format(number)}";
            }
            else if (string.Equals(mode, "四则运算", StringComparison.OrdinalIgnoreCase))
            {
                var a = ToNumber(inputA, context.Parameters.GetDouble("Value", 0));
                var b = ToNumber(inputB, 0);
                var number = Apply(context.Parameters.GetString("Operator", "加"), a, b);
                value = number;
                message = $"{name} = {Format(a)} {OperatorSymbol(context.Parameters.GetString("Operator", "加"))} {Format(b)} = {Format(number)}";
            }
            else
            {
                value = inputA ?? context.Parameters.GetString("Value", "0");
                message = $"{name} = {FormatValue(value)}";
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"变量运算失败：{ex.Message}", ex.ToString()));
        }

        context.SharedState[VarPrefix + name] = value;
        context.SharedState[VarPrefix + name + ".text"] = FormatValue(value);

        var text = FormatValue(value);
        var numeric = TryNumber(value, out var numericValue) ? numericValue : 0d;

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Value"] = value,
                ["Text"] = text,
                ["Message"] = message
            },
            null,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Value"] = numeric
            }));
    }

    private static double Resolve(NodeExecutionContext context, string token, object? a, object? b)
    {
        switch (token.ToLowerInvariant())
        {
            case "a":
                return ToNumber(a, 0);
            case "b":
                return ToNumber(b, 0);
            case "pi":
                return Math.PI;
            case "e":
                return Math.E;
        }

        if (context.SharedState.TryGetValue(VarPrefix + token, out var stored) && TryNumber(stored, out var value))
        {
            return value;
        }

        return 0d;
    }

    private static double Apply(string op, double a, double b)
        => op switch
        {
            "减" => a - b,
            "乘" => a * b,
            "除" => Math.Abs(b) < 1e-12 ? 0 : a / b,
            "取模" => Math.Abs(b) < 1e-12 ? 0 : a % b,
            "最大值" => Math.Max(a, b),
            "最小值" => Math.Min(a, b),
            _ => a + b
        };

    private static string OperatorSymbol(string op)
        => op switch
        {
            "减" => "-",
            "乘" => "*",
            "除" => "/",
            "取模" => "%",
            "最大值" => "max",
            "最小值" => "min",
            _ => "+"
        };

    private static double ToNumber(object? value, double fallback)
        => TryNumber(value, out var number) ? number : fallback;

    private static bool TryNumber(object? value, out double number)
    {
        switch (value)
        {
            case null:
                number = 0;
                return false;
            case double d:
                number = d;
                return true;
            case float f:
                number = f;
                return true;
            case int i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            case bool flag:
                number = flag ? 1 : 0;
                return true;
            case string text:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
                       || double.TryParse(text, out number);
            case IConvertible convertible:
                try
                {
                    number = convertible.ToDouble(CultureInfo.InvariantCulture);
                    return true;
                }
                catch
                {
                    number = 0;
                    return false;
                }
            default:
                number = 0;
                return false;
        }
    }

    private static string FormatValue(object? value)
        => value switch
        {
            null => string.Empty,
            double d => Format(d),
            float f => Format(f),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };

    private static string Format(double value)
        => Math.Abs(value - Math.Round(value)) < 1e-9
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>轻量数值表达式解析：+ - * / %、括号、变量名与少量函数。</summary>
    private sealed class NumericExpression
    {
        private readonly string _source;
        private readonly Func<string, double> _resolve;
        private int _index;

        public NumericExpression(string source, Func<string, double> resolve)
        {
            _source = string.IsNullOrWhiteSpace(source) ? "0" : source;
            _resolve = resolve;
        }

        public double Evaluate()
        {
            var value = ParseAdditive();
            SkipWhiteSpace();
            if (_index < _source.Length)
            {
                throw new FormatException($"无法识别“{_source[_index..]}”");
            }

            return value;
        }

        private double ParseAdditive()
        {
            var value = ParseMultiplicative();
            while (true)
            {
                SkipWhiteSpace();
                if (Match('+')) value += ParseMultiplicative();
                else if (Match('-')) value -= ParseMultiplicative();
                else return value;
            }
        }

        private double ParseMultiplicative()
        {
            var value = ParseUnary();
            while (true)
            {
                SkipWhiteSpace();
                if (Match('*')) value *= ParseUnary();
                else if (Match('/'))
                {
                    var divisor = ParseUnary();
                    value = Math.Abs(divisor) < 1e-12 ? 0 : value / divisor;
                }
                else if (Match('%'))
                {
                    var divisor = ParseUnary();
                    value = Math.Abs(divisor) < 1e-12 ? 0 : value % divisor;
                }
                else return value;
            }
        }

        private double ParseUnary()
        {
            SkipWhiteSpace();
            if (Match('+')) return ParseUnary();
            if (Match('-')) return -ParseUnary();
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipWhiteSpace();
            if (Match('('))
            {
                var inner = ParseAdditive();
                SkipWhiteSpace();
                Expect(')');
                return inner;
            }

            if (_index >= _source.Length)
            {
                throw new FormatException("表达式意外结束");
            }

            if (char.IsDigit(_source[_index]) || _source[_index] == '.')
            {
                return ParseNumber();
            }

            if (char.IsLetter(_source[_index]) || _source[_index] == '_')
            {
                var name = ParseIdentifier();
                SkipWhiteSpace();
                if (Match('('))
                {
                    var args = new List<double>();
                    SkipWhiteSpace();
                    if (!Match(')'))
                    {
                        do
                        {
                            args.Add(ParseAdditive());
                            SkipWhiteSpace();
                        }
                        while (Match(','));
                        Expect(')');
                    }

                    return Call(name, args);
                }

                return _resolve(name);
            }

            throw new FormatException($"无法识别“{_source[_index..]}”");
        }

        private double ParseNumber()
        {
            var start = _index;
            var seenDot = false;
            var seenExponent = false;

            while (_index < _source.Length)
            {
                var ch = _source[_index];
                if (char.IsDigit(ch))
                {
                    _index++;
                    continue;
                }

                if (ch == '.' && !seenDot && !seenExponent)
                {
                    seenDot = true;
                    _index++;
                    continue;
                }

                if ((ch == 'e' || ch == 'E') && !seenExponent && _index > start)
                {
                    seenExponent = true;
                    _index++;
                    if (_index < _source.Length && (_source[_index] == '+' || _source[_index] == '-'))
                    {
                        _index++;
                    }

                    continue;
                }

                break;
            }

            var text = _source[start.._index];
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                throw new FormatException($"数字“{text}”格式不正确");
            }

            return value;
        }

        private string ParseIdentifier()
        {
            var start = _index;
            while (_index < _source.Length && (char.IsLetterOrDigit(_source[_index]) || _source[_index] == '_'))
            {
                _index++;
            }

            return _source[start.._index];
        }

        private static double Call(string name, IReadOnlyList<double> args)
            => name.ToLowerInvariant() switch
            {
                "abs" when args.Count >= 1 => Math.Abs(args[0]),
                "round" when args.Count >= 1 => Math.Round(args[0]),
                "floor" when args.Count >= 1 => Math.Floor(args[0]),
                "ceil" when args.Count >= 1 => Math.Ceiling(args[0]),
                "sqrt" when args.Count >= 1 => Math.Sqrt(Math.Max(0, args[0])),
                "pow" when args.Count >= 2 => Math.Pow(args[0], args[1]),
                "min" when args.Count >= 2 => Math.Min(args[0], args[1]),
                "max" when args.Count >= 2 => Math.Max(args[0], args[1]),
                _ => throw new FormatException($"不支持的函数“{name}”")
            };

        private void SkipWhiteSpace()
        {
            while (_index < _source.Length && char.IsWhiteSpace(_source[_index]))
            {
                _index++;
            }
        }

        private bool Match(char expected)
        {
            if (_index < _source.Length && _source[_index] == expected)
            {
                _index++;
                return true;
            }

            return false;
        }

        private void Expect(char expected)
        {
            if (!Match(expected))
            {
                throw new FormatException($"缺少“{expected}”");
            }
        }
    }
}