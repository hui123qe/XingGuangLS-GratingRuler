using EncoderDaq;
using GratingRuler.Models;

namespace GratingRuler.Execution;

public readonly record struct MeasurementPoint(double ReferencePositionMm, double DutMm)
{
    public double DeviationUm => (DutMm - ReferencePositionMm) * 1000;
}

// 一次静态停顿或一次完整动态往返。仅采集线程写，结束后再交给界面。
public sealed class MeasurementCapture(AcquisitionConfig config, int cycle, string reference)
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
    public long FrameCount { get; private set; }
    public bool Complete { get; private set; }
    public IReadOnlyList<MeasurementPoint> Points => _points;
    public IReadOnlyList<MeasurementPoint> PlotPoints { get; private set; } = [];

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

    internal void Finish()
    {
        if (config.Mode == TriggerMode.Time) _points.Add(new(_meanReference, _meanDut));
        PlotPoints = _points.Count <= 4096 ? _points : ReduceRoundTrip();
        Complete = true;
    }

    // 在后台按每段行程抽取极值。首尾和换向处始终保留，原始测量点不改变。
    private List<MeasurementPoint> ReduceRoundTrip()
    {
        List<MeasurementPoint> reduced = [];
        int length = _points.Count / 2;
        int width = (int)Math.Ceiling((length - 2) / 1023d);
        AddLeg(0);
        AddLeg(length);
        return reduced;

        void AddLeg(int start)
        {
            int last = start + length - 1;
            reduced.Add(_points[start]);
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
        }
    }
}
