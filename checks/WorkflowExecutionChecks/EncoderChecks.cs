using EncoderDaq;
using GratingRuler.Execution;
using GratingRuler.Models;

internal static partial class Program
{
    private static void EncoderCardChecks()
    {
        var mock = new MockAcquisitionCard();
        IAcquisitionCard card = mock;
        Check(card.State == DaqState.Disconnected, "初始状态");
        card.Open();
        Reject(card.Start, "未布防不能直接启动");
        Reject(() => card.Configure(new(TriggerMode.Time, SampleHz: 0)), "无效采样频率");
        Reject(() => card.Configure(new(TriggerMode.Position, 10, 0, 0.01)), "位置方向与行程冲突");
        Check(new AcquisitionConfig(TriggerMode.Position, 100, 100.3, 0.1).ExpectedCount() == 4, "非零起点的浮点网格保留终点");
        mock.AdvanceTo(1_000_000, -0.1);
        Start(new(TriggerMode.Position, 0, 10, 0.01));
        Check(card.ReadBatch(1024).Length == 0 && card.State == DaqState.Running, "读空不表示结束");
        mock.AdvanceTo(103_000_000, 10.1);
        VerifyLeg(0, 1);
        Start(new(TriggerMode.Position, 10, 0, 0.01, ScanDirection.Reverse));
        mock.AdvanceTo(205_000_000, -0.1);
        VerifyLeg(10, -1);
        Start(new(TriggerMode.Position, 0, 10, 3));
        mock.AdvanceTo(210_000_000, 3.1);
        mock.AdvanceTo(215_000_000, -0.2);
        mock.AdvanceTo(220_000_000, 10.1);
        Equal(card.ReadBatch(10).Select(f => f.TriggerPositionMm!.Value), [0, 3, 6, 9], "反复跨点不重采，非网格终点不补采");

        Start(new(TriggerMode.Time, SampleHz: 10000, SampleCount: 5000));
        mock.AdvanceTo(720_000_000, 10.1);
        Check(card.State == DaqState.Completed && card.PendingCount == 5000, "10 kHz 自动结束");
        Reject(() => card.Configure(new(TriggerMode.Time, SampleHz: 1)), "禁止覆盖未读数据");
        var frames = card.ReadBatch(6000);
        Check(frames.Select((f, i) => f.TimestampNs == i * 100000L && f.Sequence == i && f.TriggerPositionMm == null
            && f.LaserMm == 10.1 && f.ReferenceMm == 10.1 * 1.000001 && f.DutMm == 10.1 * 1.000005).All(ok => ok),
            "时间戳相对本轮 Start，静止时三路读数固定");
        Start(new(TriggerMode.Time, SampleHz: 1000));
        mock.AdvanceTo(722_000_000, 12.1);
        card.Stop();
        mock.AdvanceTo(723_000_000, 13.1);
        Equal(card.ReadBatch(10).Select(f => f.LaserMm), [10.1, 11.1, 12.1], "定时运动插值，停止保留缓存且不再产帧");
        card.Close();

        mock = new MockAcquisitionCard(capacity: 2);
        card = mock;
        card.Open();
        Start(new(TriggerMode.Time, SampleHz: 1000));
        mock.AdvanceTo(3_000_000, 3);
        card.Stop();
        Check(card.State == DaqState.Fault && card.LastError != null && card.PendingCount == 2, "FIFO 溢出进入故障");
        Equal(card.ReadBatch(10).Select(f => f.LaserMm), [0, 1], "溢出保留旧帧");
        Reject(() => card.Configure(new(TriggerMode.Time, SampleHz: 1)), "故障后不能直接重配");
        card.Close();
        card.Open();
        Start(new(TriggerMode.Time, SampleHz: 1, SampleCount: 1));
        Check(card.State == DaqState.Completed && card.LastError == null && card.ReadBatch(1)[0].Sequence == 0, "故障恢复后可重用");
        card.Close();

        void Start(AcquisitionConfig config)
        {
            card.Configure(config);
            card.Arm();
            card.Start();
        }

        void VerifyLeg(int start, int sign)
        {
            var leg = card.ReadBatch(2000);
            Check(card.State == DaqState.Completed && leg.Length == 1001, $"PEG {sign} 单段跨越 1001 点");
            Check(leg.Select((f, i) => f.Sequence == i && f.TriggerPositionMm == start + sign * i * 0.01
                && Math.Abs(f.DutMm - f.TriggerPositionMm.Value) < 1e-10
                && (i == 0 || f.TimestampNs > leg[i - 1].TimestampNs)).All(ok => ok), $"PEG {sign} 序号、比较坐标和插值时间");
        }
    }

    private static async Task EncoderWorkflowChecks()
    {
        var settings = Settings() with { Axes = Settings().Axes.Select(a => a with { PreparePose = false }).ToArray() };
        var step = Step("T01-D");
        step.Fields["triggerSpacing"] = "0.001";
        step.Fields["cycles"] = "2";
        using var actions = new TestActionExecutor();
        var runner = new TestPlanRunner(actions);
        var updates = new List<ExecutionUpdate>();
        var result = await runner.RunAsync(Plan([step]), settings, ExecutionMode.Simulation, new InlineProgress(updates.Add));
        var cycles = updates.Where(u => u.Capture != null).Select(u => u.Capture!).ToArray();
        Check(result.Result == PlanResult.Completed && cycles.Length == 2
            && cycles.All(c => c.Complete && c.FrameCount == 20002 && c.Points.Count == 20002),
            "每个往返仅推送一次，分批读取超过 FIFO 容量的总帧数");
        Check(cycles[0].Points[0].ReferencePositionMm == 0 && cycles[0].Points[^1].ReferencePositionMm == 0
            && cycles[0].Points[10000].ReferencePositionMm == cycles[0].Points[10001].ReferencePositionMm
            && cycles[0].Points[10000].ReferencePositionMm > 9.99, "原始数据保留转向两侧的首末触发点");
        foreach (var cycle in cycles)
        {
            Check(cycle.PlotTraces.Select(t => t.Leg).SequenceEqual([ScanLeg.Outbound, ScanLeg.Return]),
                "一次动态刷新包含去程和回程两条线");
            for (int i = 0; i < 2; i++)
            {
                var raw = cycle.Points.Skip(i * 10001).Take(10001).ToArray();
                var line = cycle.PlotTraces[i].Points;
                Check(line.Count <= 2048 && line[0] == raw[0] && line[^1] == raw[^1]
                    && line.Max(p => p.DeviationUm) == raw.Max(p => p.DeviationUm)
                    && line.Min(p => p.DeviationUm) == raw.Min(p => p.DeviationUm),
                    "每条线独立抽稀并保留端点、换向点和极值");
            }
            var errors = cycle.Points.Select(p => p.DeviationUm - p.ReferencePositionMm * 0.005).ToArray();
            Check(errors.All(error => Math.Abs(error) <= 0.13701)
                && errors.Take(10001).Max() - errors.Take(10001).Min() > 0.04,
                "干涉仪基准下，被测尺的附加波动可见且在设定范围内");
            Check(Enumerable.Range(0, 10001).All(i => errors[i] - errors[^(i + 1)] is > 0.043 and < 0.085),
                "同一位置的去回程存在方向差，不改变触发网格");
        }
        Check(cycles[0].Points[0].DutMm != cycles[1].Points[0].DutMm, "重复往返的读数有轻微差异");
        updates.Clear();
        result = await runner.RunAsync(Plan([step]), settings, ExecutionMode.Simulation, new InlineProgress(u =>
        {
            updates.Add(u);
            if (u.Phase.Contains("回程 PEG")) runner.RequestCancel();
        }));
        Check(result.Result == PlanResult.Cancelled && updates.All(u => u.Capture == null)
            && result.Items[0].Captures.Single() is { Complete: false, FrameCount: 10001, PlotTraces.Count: 0 },
            "回程取消不发布未完成往返的曲线，保留已读帧");
        var single = Step("T03");
        single.Fields["samples"] = "5000";
        single.Fields["spacing"] = "10";
        updates.Clear();
        result = await runner.RunAsync(Plan([single, single with { Reference = "基准尺" }]), settings,
            ExecutionMode.Simulation, new InlineProgress(updates.Add));
        Check(result.Result == PlanResult.Completed && result.Items[0].Captures.Count == 2
            && result.Items[0].Captures.All(c => c.FrameCount == 5000 && c.Points.Count == 1
                && c.PlotTraces.Single().Leg == ScanLeg.Single),
            "停止后可重新启动，单向静态每个停顿只发布一个均值");
        var laserMean = result.Items[0].Captures[^1].Points.Single();
        var rulerMean = result.Items[1].Captures[^1].Points.Single();
        Check(laserMean.ReferencePositionMm == 10 && rulerMean.ReferencePositionMm == 10 * 1.000001
            && Math.Abs(laserMean.DeviationUm - 0.05) > 0.04
            && Math.Abs(laserMean.DeviationUm - rulerMean.DeviationUm - 0.01) < 0.001,
            "停顿取均值后仍保留位置波动，切换基准只改变基准读数");
        var descending = Step("T01-D") with { Reference = "基准尺" };
        descending.Fields["start"] = "10";
        descending.Fields["end"] = "0";
        descending.Fields["triggerSpacing"] = "3";
        updates.Clear();
        result = await runner.RunAsync(Plan([descending]), settings with { ScanAxis = "Y" },
            ExecutionMode.Simulation, new InlineProgress(updates.Add));
        var position = await actions.ObserveAsync(ExecutionMode.Simulation, settings.Axes, [], default);
        Check(result.Result == PlanResult.Completed && updates.Count(u => u.Capture != null) == 1
            && position.Platform == new PlatformPosition(10, 10),
            "Y 轴反向起步，完整往返后回到起点");
        var points = result.Items[0].Captures.Single().Points;
        Equal(points.Select(p => Math.Round(p.ReferencePositionMm / 1.000001 * MockAcquisitionCard.DutScale, 6)),
            [10, 7, 4, 1, 0, 3, 6, 9], "非整除的去回程各自以首个触发点为锚点");
        var traces = result.Items[0].Captures.Single().PlotTraces;
        Check(traces[0].Leg == ScanLeg.Outbound && traces[0].Points.SequenceEqual(points.Take(4))
            && traces[1].Leg == ScanLeg.Return && traces[1].Points.SequenceEqual(points.Skip(4)),
            "下降去程与上升回程分别成线，非整除时不补点或连接两端");
        Check(points.All(p => Math.Abs(p.DeviationUm - p.ReferencePositionMm / 1.000001 * 0.004) <= 0.13701),
            "基准尺模式保留比例差及受限的读数波动");
        Check(TestPlanSnapshot.Create(Plan([step]) with { DutType = "模拟量传感器" }, settings).Items[0].EncoderConfig == null,
            "其他被测类型不使用光栅尺数据");
        Reject(() => TestPlanSnapshot.Create(Plan([step with { Reference = "轴反馈" }]), settings),
            "轴反馈不能用作测量基准");
        var incomplete = Step("T03");
        incomplete.Fields.Remove("sampleRate");
        Reject(() => TestPlanSnapshot.Create(Plan([incomplete]), settings), "采样频率缺失时拒绝执行");
        step.Fields["triggerSpacing"] = "0";
        Reject(() => TestPlanSnapshot.Create(Plan([step]), settings), "无效触发间隔");
        single.Fields["samples"] = "1.5";
        Reject(() => TestPlanSnapshot.Create(Plan([single]), settings), "无效静态样本数");
    }
}
