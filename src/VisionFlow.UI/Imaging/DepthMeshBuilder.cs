using System.Windows.Media;
using System.Windows.Media.Media3D;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.Imaging;

/// <summary>
/// 深度图转点云/网格的几何计算。算法对齐 via-visual3dtool 的 PointCloudHelper：
/// 像素值扣基准后乘 Z 分辨率得到高度，X/Y 按分辨率展开并居中。
/// </summary>
public static class DepthMeshBuilder
{
    /// <summary>
    /// 默认点云上限，超过时先按比例降采样，避免 Viewport3D 卡死。
    /// 共享顶点网格每点约 24 字节，配合索引仍能控制在几百 MB 以内。
    /// </summary>
    public const int DefaultMaxPointCount = 2_000_000;

    /// <summary>点云顶点（已按像素分辨率展开并水平居中）。</summary>
    public static Point3D[] BuildPoints(IDepthPayload depth, int step, out int columns, out int rows)
        => BuildSampledPoints(depth, step, out columns, out rows).Points;

    /// <summary>
    /// 同时生成点云与有效标记（灰度 0 视为无效采样），供建网格时剔除空洞。
    /// </summary>
    public static (Point3D[] Points, bool[] Valid, int Columns, int Rows) BuildSampledPoints(
        IDepthPayload depth,
        int step)
    {
        var (points, valid) = BuildSampledPoints(depth, step, out var columns, out var rows);
        return (points, valid, columns, rows);
    }

    private static (Point3D[] Points, bool[] Valid) BuildSampledPoints(
        IDepthPayload depth,
        int step,
        out int columns,
        out int rows)
    {
        ArgumentNullException.ThrowIfNull(depth);

        step = Math.Max(1, step);

        var width = depth.Width;
        var height = depth.Height;
        var columnCount = Math.Max(1, (width + step - 1) / step);
        var rowCount = Math.Max(1, (height + step - 1) / step);
        columns = columnCount;
        rows = rowCount;
        var points = new Point3D[columnCount * rowCount];
        var valid = new bool[points.Length];

        var centerX = width * depth.XResolution / 2.0;
        var centerY = height * depth.YResolution / 2.0;
        var data = depth.Data;
        var datum = depth.Datum;
        var zResolution = depth.ZResolution;

        Parallel.For(0, rowCount, row =>
        {
            var y = Math.Min(row * step, height - 1);
            var offset = row * columnCount;
            for (var column = 0; column < columnCount; column++)
            {
                var x = Math.Min(column * step, width - 1);
                var gray = data[y * width + x];
                var index = offset + column;

                // 灰度 0 在深度图里通常表示无回波/空洞，不参与建网格。
                valid[index] = gray != 0;
                points[index] = new Point3D(
                    x * depth.XResolution - centerX,
                    y * depth.YResolution - centerY,
                    (gray - datum) * zResolution);
            }
        });

        return (points, valid);
    }

    /// <summary>
    /// 由点云生成三角网格（顶点、法向、索引）。低于 <paramref name="lowest"/> 或高于
    /// <paramref name="highest"/> 的顶点会被丢弃，用于切掉背景平面。
    /// 采用共享顶点 + 索引结构，法向按相邻三角面累加后平滑。
    /// </summary>
    public static (Point3DCollection Positions, Vector3DCollection Normals, Int32Collection Indices) BuildMesh(
        Point3D[] points,
        int columns,
        int rows,
        double? lowest = null,
        double? highest = null)
        => BuildMesh(points, null, columns, rows, lowest, highest);

    /// <summary>带有效标记的网格构建：无效采样（空洞）不会生成三角面。</summary>
    public static (Point3DCollection Positions, Vector3DCollection Normals, Int32Collection Indices) BuildMesh(
        Point3D[] points,
        bool[]? valid,
        int columns,
        int rows,
        double? lowest = null,
        double? highest = null)
    {
        ArgumentNullException.ThrowIfNull(points);

        var positions = new Point3DCollection();
        var normals = new Vector3DCollection();
        var indices = new Int32Collection();

        if (columns < 2 || rows < 2 || points.Length < columns * rows)
        {
            return (positions, normals, indices);
        }

        // 只把有效且在高度范围内的采样放入顶点表，并记录网格索引 → 顶点索引。
        var vertexIndex = new int[points.Length];
        Array.Fill(vertexIndex, -1);

        for (var i = 0; i < points.Length; i++)
        {
            if (valid is not null && !valid[i])
            {
                continue;
            }

            var z = points[i].Z;
            if ((lowest.HasValue && z < lowest.Value) || (highest.HasValue && z > highest.Value))
            {
                continue;
            }

            vertexIndex[i] = positions.Count;
            positions.Add(points[i]);
        }

        if (positions.Count == 0)
        {
            return (positions, normals, indices);
        }

        var accumulated = new Vector3D[positions.Count];

        void AddTriangle(int i0, int i1, int i2)
        {
            var v0 = vertexIndex[i0];
            var v1 = vertexIndex[i1];
            var v2 = vertexIndex[i2];
            if (v0 < 0 || v1 < 0 || v2 < 0)
            {
                return;
            }

            var a = points[i0];
            var b = points[i1];
            var c = points[i2];
            var normal = Vector3D.CrossProduct(b - a, c - b);
            if (normal.LengthSquared < 1e-12)
            {
                return;
            }

            // 深度图从上方观察，统一让法向朝 +Z，避免光照忽明忽暗。
            if (normal.Z < 0)
            {
                normal = -normal;
            }

            accumulated[v0] += normal;
            accumulated[v1] += normal;
            accumulated[v2] += normal;

            indices.Add(v0);
            indices.Add(v1);
            indices.Add(v2);
        }

        for (var row = 0; row < rows - 1; row++)
        {
            for (var column = 0; column < columns - 1; column++)
            {
                var i0 = row * columns + column;
                var i1 = i0 + 1;
                var i2 = i0 + columns;
                var i3 = i2 + 1;

                AddTriangle(i0, i1, i2);
                AddTriangle(i1, i3, i2);
            }
        }

        for (var i = 0; i < accumulated.Length; i++)
        {
            var normal = accumulated[i];
            if (normal.LengthSquared < 1e-12)
            {
                normals.Add(new Vector3D(0, 0, 1));
                continue;
            }

            normal.Normalize();
            normals.Add(normal);
        }

        return (positions, normals, indices);
    }

    /// <summary>自动降采样步长：让点云点数不超过 <paramref name="maxPoints"/>。</summary>
    public static int SuggestStep(int width, int height, int step, int maxPoints = DefaultMaxPointCount)
    {
        step = Math.Max(1, step);
        while ((long)((width + step - 1) / step) * ((height + step - 1) / step) > maxPoints && step < 64)
        {
            step++;
        }

        return step;
    }
}