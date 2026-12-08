using System.Globalization;
using System.Text.Json;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>一组标定点：图像坐标 → 工位坐标，可选记录该姿态下的设备旋转角。</summary>
public readonly record struct CalibrationPair(
    double ImageX,
    double ImageY,
    double StationX,
    double StationY,
    double? AngleDegrees = null);

/// <summary>
/// 图像坐标到工位坐标的 3×3 仿射标定矩阵（末行固定为 0,0,1）。
/// 九点/十二点标定共用同一矩阵表示，可序列化为 JSON 随流程保存或单独下发。
/// </summary>
public sealed class CalibrationMatrix
{
    public double M11 { get; init; } = 1;

    public double M12 { get; init; }

    public double M13 { get; init; }

    public double M21 { get; init; }

    public double M22 { get; init; } = 1;

    public double M23 { get; init; }

    public double M31 { get; init; }

    public double M32 { get; init; }

    public double M33 { get; init; } = 1;

    public string Method { get; init; } = "affine";

    public string Unit { get; init; } = "mm";

    public static CalibrationMatrix Identity => new();

    /// <summary>把图像坐标映射到工位坐标。</summary>
    public (double X, double Y) Map(double x, double y)
    {
        var denominator = M31 * x + M32 * y + M33;
        if (Math.Abs(denominator) < 1e-12)
        {
            denominator = 1;
        }

        return (
            (M11 * x + M12 * y + M13) / denominator,
            (M21 * x + M22 * y + M23) / denominator);
    }

    public Point2d Map(Point2d point)
    {
        var (x, y) = Map(point.X, point.Y);
        return new Point2d(x, y);
    }

    /// <summary>仿射矩阵的旋转角（度）与平均尺度，便于核对标定方向。</summary>
    public double AngleDegrees => Math.Atan2(M21, M11) * 180d / Math.PI;

    public double Scale => Math.Sqrt(Math.Abs(M11 * M22 - M12 * M21));

    /// <summary>最小二乘求解仿射矩阵；点数不足 3 时返回 null。</summary>
    public static CalibrationMatrix? SolveAffine(
        IReadOnlyList<CalibrationPair> pairs,
        string method = "affine",
        string unit = "mm")
    {
        if (pairs.Count < 3)
        {
            return null;
        }

        // 未知量 [a,b,c,d,e,f]，每个点提供两行方程。
        var normal = new double[6, 6];
        var rhs = new double[6];

        foreach (var pair in pairs)
        {
            var rows = new[]
            {
                new[] { pair.ImageX, pair.ImageY, 1d, 0d, 0d, 0d },
                new[] { 0d, 0d, 0d, pair.ImageX, pair.ImageY, 1d }
            };
            var values = new[] { pair.StationX, pair.StationY };

            for (var row = 0; row < 2; row++)
            {
                for (var i = 0; i < 6; i++)
                {
                    rhs[i] += rows[row][i] * values[row];
                    for (var j = 0; j < 6; j++)
                    {
                        normal[i, j] += rows[row][i] * rows[row][j];
                    }
                }
            }
        }

        // 轻微正则化，避免点共线时矩阵奇异。
        for (var i = 0; i < 6; i++)
        {
            normal[i, i] += 1e-9;
        }

        var solution = SolveLinear(normal, rhs);
        if (solution is null)
        {
            return null;
        }

        return new CalibrationMatrix
        {
            M11 = solution[0],
            M12 = solution[1],
            M13 = solution[2],
            M21 = solution[3],
            M22 = solution[4],
            M23 = solution[5],
            Method = method,
            Unit = unit
        };
    }

    /// <summary>计算映射后的均方根误差（工位单位）。</summary>
    public double ComputeRmse(IReadOnlyList<CalibrationPair> pairs)
    {
        if (pairs.Count == 0)
        {
            return 0;
        }

        var total = 0d;
        foreach (var pair in pairs)
        {
            var (x, y) = Map(pair.ImageX, pair.ImageY);
            total += (x - pair.StationX) * (x - pair.StationX)
                     + (y - pair.StationY) * (y - pair.StationY);
        }

        return Math.Sqrt(total / pairs.Count);
    }

    /// <summary>求逆矩阵；奇异时返回 false。</summary>
    public bool TryInvert(out CalibrationMatrix inverse)
    {
        var a = new double[3, 3]
        {
            { M11, M12, M13 },
            { M21, M22, M23 },
            { M31, M32, M33 }
        };

        var determinant = a[0, 0] * (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1])
                          - a[0, 1] * (a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0])
                          + a[0, 2] * (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]);

        if (Math.Abs(determinant) < 1e-12)
        {
            inverse = Identity;
            return false;
        }

        var inv = new double[3, 3];
        inv[0, 0] = (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1]) / determinant;
        inv[0, 1] = (a[0, 2] * a[2, 1] - a[0, 1] * a[2, 2]) / determinant;
        inv[0, 2] = (a[0, 1] * a[1, 2] - a[0, 2] * a[1, 1]) / determinant;
        inv[1, 0] = (a[1, 2] * a[2, 0] - a[1, 0] * a[2, 2]) / determinant;
        inv[1, 1] = (a[0, 0] * a[2, 2] - a[0, 2] * a[2, 0]) / determinant;
        inv[1, 2] = (a[0, 2] * a[1, 0] - a[0, 0] * a[1, 2]) / determinant;
        inv[2, 0] = (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]) / determinant;
        inv[2, 1] = (a[0, 1] * a[2, 0] - a[0, 0] * a[2, 1]) / determinant;
        inv[2, 2] = (a[0, 0] * a[1, 1] - a[0, 1] * a[1, 0]) / determinant;

        inverse = new CalibrationMatrix
        {
            M11 = inv[0, 0],
            M12 = inv[0, 1],
            M13 = inv[0, 2],
            M21 = inv[1, 0],
            M22 = inv[1, 1],
            M23 = inv[1, 2],
            M31 = inv[2, 0],
            M32 = inv[2, 1],
            M33 = inv[2, 2],
            Method = Method,
            Unit = Unit
        };

        return true;
    }

    public string ToJson()
        => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["method"] = Method,
            ["unit"] = Unit,
            ["matrix"] = new[]
            {
                new[] { M11, M12, M13 },
                new[] { M21, M22, M23 },
                new[] { M31, M32, M33 }
            }
        });

    public static CalibrationMatrix? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            // 兼容两种格式：完整对象 {matrix:[[...]]} 或直接 [[...],[...],[...]]。
            if (root.ValueKind == JsonValueKind.Array)
            {
                return FromArray(root);
            }

            if (!root.TryGetProperty("matrix", out var matrix) || matrix.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = FromArray(matrix);
            if (result is null)
            {
                return null;
            }

            return new CalibrationMatrix
            {
                M11 = result.M11,
                M12 = result.M12,
                M13 = result.M13,
                M21 = result.M21,
                M22 = result.M22,
                M23 = result.M23,
                M31 = result.M31,
                M32 = result.M32,
                M33 = result.M33,
                Method = ReadText(root, "method") ?? result.Method,
                Unit = ReadText(root, "unit") ?? result.Unit
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CalibrationMatrix? FromArray(JsonElement matrix)
    {
        var values = new double[3, 3];
        var rowIndex = 0;
        foreach (var row in matrix.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || rowIndex >= 3)
            {
                return null;
            }

            var columnIndex = 0;
            foreach (var value in row.EnumerateArray())
            {
                if (columnIndex >= 3 || value.ValueKind != JsonValueKind.Number)
                {
                    return null;
                }

                values[rowIndex, columnIndex] = value.GetDouble();
                columnIndex++;
            }

            if (columnIndex < 3)
            {
                return null;
            }

            rowIndex++;
        }

        if (rowIndex < 3)
        {
            return null;
        }

        return new CalibrationMatrix
        {
            M11 = values[0, 0],
            M12 = values[0, 1],
            M13 = values[0, 2],
            M21 = values[1, 0],
            M22 = values[1, 1],
            M23 = values[1, 2],
            M31 = values[2, 0],
            M32 = values[2, 1],
            M33 = values[2, 2]
        };
    }

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, ToJson());
    }

    public static CalibrationMatrix? Load(string path)
        => File.Exists(path) ? FromJson(File.ReadAllText(path)) : null;

    /// <summary>解析“图像X,图像Y,工位X,工位Y[,角度]”多行文本，空行与 # 注释会被忽略。</summary>
    public static List<CalibrationPair> ParsePairs(string? text)
    {
        var pairs = new List<CalibrationPair>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return pairs;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }

            if (TryParse(parts[0], out var ix)
                && TryParse(parts[1], out var iy)
                && TryParse(parts[2], out var sx)
                && TryParse(parts[3], out var sy))
            {
                double? angle = parts.Length >= 5 && TryParse(parts[4], out var a) ? a : null;
                pairs.Add(new CalibrationPair(ix, iy, sx, sy, angle));
            }
        }

        return pairs;
    }

    public static string FormatPairs(IEnumerable<CalibrationPair> pairs)
        => string.Join(Environment.NewLine, pairs.Select(p =>
            string.Create(CultureInfo.InvariantCulture,
                $"{p.ImageX:0.###},{p.ImageY:0.###},{p.StationX:0.###},{p.StationY:0.###}")));

    private static bool TryParse(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string? ReadText(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double[]? SolveLinear(double[,] matrix, double[] vector)
    {
        const int size = 6;
        var a = new double[size, size + 1];
        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++)
            {
                a[i, j] = matrix[i, j];
            }

            a[i, size] = vector[i];
        }

        for (var column = 0; column < size; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < size; row++)
            {
                if (Math.Abs(a[row, column]) > Math.Abs(a[pivot, column]))
                {
                    pivot = row;
                }
            }

            if (Math.Abs(a[pivot, column]) < 1e-12)
            {
                return null;
            }

            if (pivot != column)
            {
                for (var k = column; k <= size; k++)
                {
                    (a[column, k], a[pivot, k]) = (a[pivot, k], a[column, k]);
                }
            }

            var divisor = a[column, column];
            for (var k = column; k <= size; k++)
            {
                a[column, k] /= divisor;
            }

            for (var row = 0; row < size; row++)
            {
                if (row == column)
                {
                    continue;
                }

                var factor = a[row, column];
                if (Math.Abs(factor) < 1e-15)
                {
                    continue;
                }

                for (var k = column; k <= size; k++)
                {
                    a[row, k] -= factor * a[column, k];
                }
            }
        }

        var result = new double[size];
        for (var i = 0; i < size; i++)
        {
            result[i] = a[i, size];
        }

        return result;
    }
}
