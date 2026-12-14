namespace GratingRuler.Execution;

public enum ItemPhase { Preparing, Moving, Settling, Acquiring, NextPoint, Calculating, Stopping, Finished }

public interface ITestItemExecution
{
    ItemState State { get; }
    Task<TestItemResult> RunAsync(ItemExecutionContext context, CancellationToken token);
}

public sealed record ItemExecutionContext(ITestActionExecutor Actions, ExecutionSettings Settings, ExecutionMode Mode,
    IProgress<ExecutionUpdate> Progress, Func<Exception?> Fault, Func<bool> FastStop, Action<Exception> ReportFault,
    Action CleanupFailed);

// 每个执行对象只运行一次。await 是动作完成事件；取消后不提前下发下一动作。
public sealed class TestItemExecution(TestItemSnapshot item, int index) : ITestItemExecution
{
    private int _started;
    public ItemState State { get; private set; } = ItemState.Pending;
    public ItemPhase Phase { get; private set; } = ItemPhase.Preparing;
    public ItemVerdict Verdict { get; private set; } = ItemVerdict.None;

    public async Task<TestItemResult> RunAsync(ItemExecutionContext context, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("测试项执行对象不能重复使用。");
        var encoder = context.Mode == ExecutionMode.Simulation ? item.EncoderConfig : null;
        List<MeasurementCapture> captures = [];
        State = ItemState.Running;
        try
        {
            token.ThrowIfCancellationRequested();
            await ActionAsync(ItemPhase.Preparing, new ReportAction("准备姿态", item.Name));
            foreach (AxisSetup axis in context.Settings.Axes.Where(axis => axis.PreparePose))
                await ActionAsync(ItemPhase.Preparing, new MoveToAction(axis.Name, item.Pose[axis.Name], axis.Profile));
            await ActionAsync(ItemPhase.Settling, new WaitStableAction(item.PoseSettle, "姿态稳定"));
            for (long cycle = 1; cycle <= item.Cycles; cycle++)
            {
                token.ThrowIfCancellationRequested();
                string cycleText = $"循环 {cycle}/{item.Cycles}";
                if (item.IsStatic)
                {
                    bool roundTrip = item.TaskId == "T01-S";
                    await ScanAsync(roundTrip ? ScanLeg.Outbound : ScanLeg.Single, (int)cycle, cycleText);
                    if (roundTrip) await ScanAsync(ScanLeg.Return, (int)cycle, cycleText);
                }
                else if (encoder is not null)
                {
                    await AcquireAsync((int)cycle, ScanLeg.Outbound, $"{cycleText} · 往返完成");
                }
                else if (item.TaskId == "T04")
                {
                    await MoveAsync(item.Start);
                    await ActionAsync(ItemPhase.Settling, new WaitStableAction(item.Settle, $"{cycleText} · 稳定"));
                    await OtherAcquisitionAsync("未切换供断电，未采集测量值");
                    await ActionAsync(ItemPhase.Acquiring, new WaitStableAction(item.Duration, $"{cycleText} · 采集时间段（未采集）"));
                }
                else
                {
                    await MoveAsync(item.Start);
                    await OtherAcquisitionAsync($"{cycleText} · 未启用触发/锁存/同步采集，仅执行往返运动");
                    await MoveAsync(item.End);
                    await MoveAsync(item.Start);
                }
                Phase = ItemPhase.NextPoint;
            }
            string summary = encoder is null ? "未采集，未判定" : $"采集 {captures.Sum(c => c.FrameCount)} 帧，未判定";
            await ActionAsync(ItemPhase.Calculating, new ReportAction("未判定", summary));
            token.ThrowIfCancellationRequested();
            if (context.Fault() is Exception fault) throw fault;
            State = ItemState.Completed;
            Phase = ItemPhase.Finished;
            return Result(summary);
        }
        catch (Exception error)
        {
            bool cancelled = error is OperationCanceledException && token.IsCancellationRequested && context.Fault() is null;
            if (!cancelled) context.ReportFault(context.Fault() ?? error);
            Phase = ItemPhase.Stopping;
            // 对外保持 Running，直到接管轴停止确认。清理不使用已取消的令牌。
            Exception? cleanupError = null;
            if (context.Mode == ExecutionMode.AcsMotion)
            {
                int[] axes = context.Settings.Axes.Where(axis => axis.Name == item.ScanAxis || axis.PreparePose)
                    .Select(axis => axis.Number).Distinct().ToArray();
                try { await context.Actions.StopAxesAsync(axes, context.FastStop()).ConfigureAwait(false); }
                catch (Exception failure)
                {
                    cleanupError = failure;
                    context.CleanupFailed();
                    context.ReportFault(failure);
                }
            }
            Exception? cause = context.Fault();
            State = cancelled && cause is null && cleanupError is null ? ItemState.Stopped : ItemState.Faulted;
            Verdict = State == ItemState.Faulted ? ItemVerdict.Invalid : ItemVerdict.None;
            Phase = ItemPhase.Finished;
            string reason = State == ItemState.Stopped ? "测试项已停止" : cause?.Message ?? error.Message;
            if (cleanupError is not null) reason += $"；停止确认失败：{cleanupError.Message}";
            return Result(reason);
        }

        TestItemResult Result(string detail) => new(index, item.Name, State, Verdict, detail)
        {
            Captures = captures.AsReadOnly()
        };

        async Task ActionAsync(ItemPhase phase, TestAction action)
        {
            token.ThrowIfCancellationRequested();
            Phase = phase;
            ActionOutcome result = await context.Actions.ExecuteAsync(action, context.Settings, context.Mode, index, context.Progress, token).ConfigureAwait(false);
            if (result.Result == ActionResult.Cancelled && token.IsCancellationRequested) token.ThrowIfCancellationRequested();
            if (result.Result != ActionResult.Success)
                throw result.Error ?? new InvalidOperationException($"动作失败：{result.Result}");
            token.ThrowIfCancellationRequested();
        }

        Task MoveAsync(double target) => ActionAsync(ItemPhase.Moving, new MoveToAction(item.ScanAxis, target, item.Profile));

        // 其他设备预留采集入口，仅报告状态，不生成测量值。
        Task OtherAcquisitionAsync(string detail) =>
            ActionAsync(ItemPhase.Acquiring, new ReportAction("采集未接入", detail));

        async Task AcquireAsync(int cycle, ScanLeg firstLeg, string detail)
        {
            var capture = new MeasurementCapture(encoder!, cycle, item.Reference, firstLeg);
            captures.Add(capture);
            await ActionAsync(ItemPhase.Acquiring, new AcquireAction(capture, item.Profile));
            if (!capture.Complete) throw new InvalidOperationException("采集动作未返回完整数据。");
            context.Progress.Report(new(index, "采集", $"{detail} · {capture.FrameCount} 帧", Capture: capture));
        }

        async Task ScanAsync(ScanLeg leg, int cycle, string cycleText)
        {
            int point = 0;
            foreach (double target in item.Points(leg == ScanLeg.Return))
            {
                token.ThrowIfCancellationRequested();
                string detail = $"{cycleText} · {leg.Label()} · 点 {++point}";
                await ActionAsync(ItemPhase.Moving, new ReportAction("逐点运动", detail));
                await MoveAsync(target);
                await ActionAsync(ItemPhase.Settling, new WaitStableAction(item.Settle, $"{detail} · 稳定"));
                if (encoder is not null) await AcquireAsync(cycle, leg, detail);
                else await OtherAcquisitionAsync($"{detail} · 未读取 DUT/基准，不生成点位测量记录");
                Phase = ItemPhase.NextPoint;
            }
        }
    }
}
