using System.Globalization;
using GratingRuler.Execution;
using GratingRuler.Infrastructure;
using GratingRuler.Models;

namespace GratingRuler.ViewModels;

// 仅在 UI 线程中追加已完成的点或往返。每个步骤保留自己的曲线，切换行时可以回看。
public sealed class CurveSeries(int cycle, ScanLeg leg)
{
    private readonly List<MeasurementPoint> _points = [];
    public int Cycle => cycle;
    public ScanLeg Leg => leg;
    public IReadOnlyList<MeasurementPoint> Points => _points;
    internal void Append(IReadOnlyList<MeasurementPoint> points) => _points.AddRange(points);
}

public sealed record MeasurementPlot(double StartMm, double EndMm, IReadOnlyList<CurveSeries> Series,
    bool IsStatic, int PointCount, long FrameCount);

public sealed class StepExecutionStatus : ObservableObject
{
    private readonly List<CurveSeries> _series = [];
    private int _received;
    private string _detail = "";
    private MeasurementPlot _plot;

    public StepExecutionStatus(TestItem item, bool simulatesEncoder)
    {
        SimulatesEncoder = simulatesEncoder;
        Name = item.Name;
        Reference = item.Reference;
        Task = item.TaskName;
        UpdateStatus(item.Enabled ? ItemState.Pending : ItemState.Skipped);
        _plot = new(Position("start"), Position("end"), _series, item.TaskId is "T01-S" or "T03", 0, 0);

        double Position(string key) => double.TryParse(item.Fields.GetValueOrDefault(key),
            NumberStyles.Float, CultureInfo.InvariantCulture, out double mm) && double.IsFinite(mm) ? mm : 0;
    }

    public string Name { get; }
    public string Reference { get; }
    public bool SimulatesEncoder { get; }
    public string Task { get; }
    public ItemState State { get; private set; }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public MeasurementPlot Plot { get => _plot; private set => Set(ref _plot, value); }

    // 说明只反映本项状态。动作日志和采集统计不写入表格。
    public void UpdateStatus(ItemState state, string detail = "", ItemVerdict verdict = ItemVerdict.None)
    {
        State = state;
        Detail = state switch
        {
            ItemState.Pending => "待执行",
            ItemState.Skipped => "已跳过",
            ItemState.Stopped => "已停止",
            ItemState.Faulted => string.IsNullOrWhiteSpace(detail) ? "执行出错" : detail,
            _ when verdict is ItemVerdict.Fail or ItemVerdict.Invalid =>
                string.IsNullOrWhiteSpace(detail) ? "测试结果异常" : detail,
            _ => "正常"
        };
    }

    internal void Append(MeasurementCapture capture)
    {
        if (!capture.Complete) return;
        // 静态逐点追加；动态的两条行程都就位后才通知图表刷新。
        foreach (var trace in capture.PlotTraces)
        {
            if (_series.Count == 0 || _series[^1].Cycle != capture.Cycle || _series[^1].Leg != trace.Leg)
                _series.Add(new(capture.Cycle, trace.Leg));
            _series[^1].Append(trace.Points);
        }
        _received++;
        Plot = Plot with
        {
            PointCount = Plot.PointCount + capture.Points.Count,
            FrameCount = Plot.FrameCount + capture.FrameCount
        };
    }

    internal void Finish(IReadOnlyList<MeasurementCapture> captures)
    {
        // 计划可能在 Dispatcher 处理末次进度前结束，按顺序补齐，不重复绘制。
        foreach (var capture in captures.Skip(_received))
            if (capture.Complete) Append(capture);
    }
}
