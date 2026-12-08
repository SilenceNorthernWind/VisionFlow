using System.Globalization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Models;

namespace VisionFlow.Sdk;

/// <summary>把内部模型转换为 SDK 公开契约。所有 Core 类型都只在此文件内出现。</summary>
internal static class VisionDataConverter
{
    public static VisionRunState ConvertState(RunStatus status)
        => status switch
        {
            RunStatus.Running => VisionRunState.Running,
            RunStatus.Paused => VisionRunState.Paused,
            RunStatus.Completed => VisionRunState.Completed,
            RunStatus.Failed => VisionRunState.Failed,
            RunStatus.Cancelled => VisionRunState.Cancelled,
            _ => VisionRunState.Idle
        };

    public static VisionNodeState ConvertState(NodeRunStatus status)
        => status switch
        {
            NodeRunStatus.Waiting => VisionNodeState.Waiting,
            NodeRunStatus.Running => VisionNodeState.Running,
            NodeRunStatus.Succeeded => VisionNodeState.Succeeded,
            NodeRunStatus.Failed => VisionNodeState.Failed,
            NodeRunStatus.Skipped => VisionNodeState.Skipped,
            NodeRunStatus.Paused => VisionNodeState.Paused,
            NodeRunStatus.Cancelled => VisionNodeState.Cancelled,
            _ => VisionNodeState.Idle
        };

    public static VisionData? Convert(object? value, string portName, string nodeId, string nodeName)
    {
        switch (value)
        {
            case null:
                return null;
            case PointData point:
                return CopyBase(new VisionPointData { X = point.X, Y = point.Y }, portName, nodeId, nodeName);
            case PoseData pose:
                return CopyBase(new VisionPoseData
                {
                    X = pose.X,
                    Y = pose.Y,
                    Angle = pose.Angle,
                    Scale = pose.Scale
                }, portName, nodeId, nodeName);
            case GeometryData geometry:
                return CopyBase(ConvertGeometry(geometry), portName, nodeId, nodeName);
            case MeasurementData measurement:
                return CopyBase(ConvertMeasurement(measurement), portName, nodeId, nodeName);
            case ColorData color:
                return CopyBase(new VisionColorData
                {
                    Hex = color.Hex,
                    B = color.B,
                    G = color.G,
                    R = color.R,
                    Brightness = color.Brightness,
                    Region = color.Region,
                    Area = color.Area
                }, portName, nodeId, nodeName);
            case BlobData blob:
                return CopyBase(ConvertBlob(blob), portName, nodeId, nodeName);
            case TextData text:
                return CopyBase(ConvertText(text), portName, nodeId, nodeName);
            case AggregateData aggregate:
                return CopyBase(ConvertAggregate(aggregate), portName, nodeId, nodeName);
            case VisionResultData visionResult:
                return null;
            case IImagePayload image:
                return CopyBase(new VisionImageData(image, image.Width, image.Height, image.Channels),
                    portName, nodeId, nodeName);
            default:
                return null;
        }
    }

    public static VisionResult ConvertVisionResult(VisionResultData source, string nodeId, string nodeName)
        => new()
        {
            TypeKey = source.Kind,
            Label = source.Label,
            Score = source.Score,
            Angle = source.Angle,
            Scale = source.Scale,
            Passed = source.Passed,
            Count = source.Count,
            Center = source.Center is null ? null : new VisionPoint(source.Center.X, source.Center.Y),
            Roi = source.Roi is null
                ? null
                : new VisionRectangle(source.Roi.X, source.Roi.Y, source.Roi.Width, source.Roi.Height),
            Text = source.Text,
            Metrics = EmptyMetrics.Copy(source.Metrics),
            Items = source.Items.Select(item => new VisionResultItem
            {
                Label = item.Label,
                Score = item.Score,
                Angle = item.Angle,
                Center = item.Center is null ? null : new VisionPoint(item.Center.X, item.Center.Y),
                Roi = item.Roi is null
                    ? null
                    : new VisionRectangle(item.Roi.X, item.Roi.Y, item.Roi.Width, item.Roi.Height),
                Text = item.Text,
                Metrics = EmptyMetrics.Copy(item.Metrics)
            }).ToList()
        };

    public static VisionResult AttachData(VisionResult result, IReadOnlyList<VisionData> data)
        => new()
        {
            TypeKey = result.TypeKey,
            Label = result.Label,
            Score = result.Score,
            Angle = result.Angle,
            Scale = result.Scale,
            Passed = result.Passed,
            Count = result.Count,
            Center = result.Center,
            Roi = result.Roi,
            Text = result.Text,
            Metrics = result.Metrics,
            Items = result.Items,
            Data = data.Where(d => d is not VisionImageData).ToList()
        };

    private static VisionGeometryData ConvertGeometry(GeometryData source)
        => new()
        {
            GeometryKind = source.GeometryKind,
            Count = source.Count,
            X = source.X,
            Y = source.Y,
            X1 = source.X1,
            Y1 = source.Y1,
            X2 = source.X2,
            Y2 = source.Y2,
            Radius = source.Radius,
            Width = source.Width,
            Height = source.Height,
            Angle = source.Angle,
            Length = source.Length,
            Area = source.Area,
            Points = source.Points.Select(p => new VisionPoint(p.X, p.Y)).ToList(),
            Details = source.Details
        };

    private static VisionMeasurementData ConvertMeasurement(MeasurementData source)
        => new()
        {
            MeasureType = source.MeasureType,
            Value = source.Value,
            Min = source.Min,
            Max = source.Max,
            Unit = source.Unit,
            Passed = source.Passed,
            A = source.A is null ? null : CopyBase(ConvertGeometry(source.A), string.Empty, string.Empty, string.Empty),
            B = source.B is null ? null : CopyBase(ConvertGeometry(source.B), string.Empty, string.Empty, string.Empty),
            Details = source.Details
        };

    private static VisionBlobData ConvertBlob(BlobData source)
        => new()
        {
            Count = source.Count,
            TotalArea = source.TotalArea,
            MaxArea = source.MaxArea,
            Passed = source.Passed,
            Items = source.Items.Select(item => new VisionBlobItem
            {
                X = item.X,
                Y = item.Y,
                Width = item.Width,
                Height = item.Height,
                Area = item.Area,
                Circularity = item.Circularity
            }).ToList()
        };

    private static VisionTextData ConvertText(TextData source)
        => new()
        {
            Text = source.Text,
            Score = source.Score,
            RegionCount = source.RegionCount,
            Passed = source.Passed,
            Regions = source.Regions.Select(region => new VisionTextRegion
            {
                X = region.X,
                Y = region.Y,
                Width = region.Width,
                Height = region.Height,
                Text = region.Text,
                Score = region.Score
            }).ToList()
        };

    private static VisionAggregateData ConvertAggregate(AggregateData source)
        => new()
        {
            Values = new Dictionary<string, object?>(source.Values, StringComparer.OrdinalIgnoreCase),
            Format = source.Format
        };

    private static T CopyBase<T>(T target, string portName, string nodeId, string nodeName) where T : VisionData
    {
        target.PortName = portName;
        target.SourceNodeId = nodeId;
        target.SourceNodeName = nodeName;
        target.Timestamp = DateTimeOffset.Now;
        return target;
    }

    internal static string ToInvariant(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);
}
