using EncoderDaq;
using GratingRuler.Models;

namespace GratingRuler.Execution;

public readonly record struct MeasurementPoint(double ReferencePositionMm, double DutMm)
{
    public double DeviationUm => (DutMm - ReferencePositionMm) * 1000;
}

// 去程始终从计划起点出发，即使起点坐标高于终点。
public enum ScanLeg { Single, Outbound, Return }

public static class ScanLegExtensions
{
    public static string Label(this ScanLeg leg) => leg switch
    {
        ScanLeg.Outbound => "去程",
        ScanLeg.Return => "回程",
        _ => "单程"
    };
}

public sealed record MeasurementTrace(ScanLeg Leg, IReadOnlyList<MeasurementPoint> Points);

// 一次静态停顿或一次完整动态往返。仅采集线程写，结束后再交给界面。
public sealed class MeasurementCapture(AcquisitionConfig config, int cycle, string reference, ScanLeg firstLeg)
{
    // 按测试项选定基准通道。静态均值和动态逐帧偏差共用同一选择。
    private readonly bool _useRuler = reference switch
    {
        MeasurementReference.Ruler => true,
        MeasurementReference.Interferometer => false,
        _ => throw new ArgumentException($"未接入测量基准“{reference}”。", nameof(reference))
    };
    private readonly List<MeasurementPoint> _points = [];
    private double _meanReference, _meanDut;

    public AcquisitionConfig Config => config;
    public int Cycle => cycle;
    public ScanLeg FirstLeg => firstLeg;
    public long FrameCount { get; private set; }
    public bool Complete { get; private set; }
    public IReadOnlyList<MeasurementPoint> Points => _points;
    public IReadOnlyList<MeasurementTrace> PlotTraces { get; private set; } = [];

    internal void AddBatch(MeasurementFrame[] batch)
    {
        foreach (MeasurementFrame frame in batch)
        {
            FrameCount++;
            double referenceMm = _useRuler ? frame.ReferenceMm : frame.LaserMm;
            if (config.Mode == TriggerMode.Time)
            {
                _meanReference += (referenceMm - _meanReference) / FrameCount;
                _meanDut += (frame.DutMm - _meanDut) / FrameCount;
            }
            else _points.Add(new(referenceMm, frame.DutMm));
        }
    }

    internal void FinishPoint()
    {
        _points.Add(new(_meanReference, _meanDut));
        PlotTraces = [new(FirstLeg, _points)];
        Complete = true;
    }

    internal void FinishRoundTrip(int returnStart)
    {
        PlotTraces =
        [
            new(ScanLeg.Outbound, ReduceLeg(0, returnStart)),
            new(ScanLeg.Return, ReduceLeg(returnStart, _points.Count - returnStart))
        ];
        Complete = true;
    }

    // 每个方向最多绘制 2048 点，各自保留首尾和分段极值。原始点仍按采集顺序保存。
    private List<MeasurementPoint> ReduceLeg(int start, int length)
    {
        const int limit = 2048;
        if (length <= limit) return _points.GetRange(start, length);

        int last = start + length - 1;
        int width = (int)Math.Ceiling((length - 2) / (double)(limit / 2 - 1));
        List<MeasurementPoint> reduced = [_points[start]];
        for (int i = start + 1; i < last; i += width)
        {
            int low = i, high = i;
            int end = Math.Min(last, i + width);
            for (int j = i + 1; j < end; j++)
            {
                if (_points[j].DeviationUm < _points[low].DeviationUm) low = j;
                if (_points[j].DeviationUm > _points[high].DeviationUm) high = j;
            }
            reduced.Add(_points[Math.Min(low, high)]);
            if (low != high) reduced.Add(_points[Math.Max(low, high)]);
        }
        reduced.Add(_points[last]);
        return reduced;
    }
}
