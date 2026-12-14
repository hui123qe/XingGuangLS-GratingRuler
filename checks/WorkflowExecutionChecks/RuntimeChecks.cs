using System.Collections.Concurrent;
using GratingRuler.Execution;

internal static partial class Program
{
    private static CommandMeta Command() => CommandMeta.Create("离线状态机检查");

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(5, timeout.Token);
    }

    private static async Task RuntimeChecks()
    {
        Check(Enum.GetValues<MachineState>().Length == 6, "整机状态为六态");
        Reject(() => new ResetDefinition([new(ResetAction.VerifyReadyState, "终检")]), "复位必须具有前置检查");
        var registry = new SystemTaskRegistry();
        var entered = Signal();
        var stopEntered = Signal();
        var releaseStop = Signal();
        bool fastStop = false, independentStop = false;
        int lastStep = 0;
        Func<CancellationToken, Task> body = _ => Task.CompletedTask;
        var definition = new ResetDefinition([
            new(ResetAction.CheckPreconditions, "前置检查"),
            new(ResetAction.InitializeDevices, "假设备", token => body(token), async (fast, token) =>
            {
                independentStop = !token.IsCancellationRequested;
                fastStop = fast;
                stopEntered.TrySetResult();
                await releaseStop.Task;
            }),
            new(ResetAction.RestoreOutputs, "内存状态", _ => { lastStep++; return Task.CompletedTask; },
                (_, _) => Task.CompletedTask),
            new(ResetAction.VerifyReadyState, "终检")
        ]);
        registry.Register(SystemTaskKind.Reset, definition);
        registry.SealConfiguration();
        Reject(() => registry.Register(SystemTaskKind.Reset, definition), "装配结束后不可改写复位定义");
        var fake = new FakeActions();
        var settings = Settings();
        var plan = TestPlanSnapshot.Create(Plan([Step("T03")]), settings);
        var machine = new MachineController(new() { IsSimulation = true, Address = "", Port = 0 }, fake, tasks: registry);
        IMachineController api = machine;
        machine.Configure(plan, settings.Axes, "", false);
        var snapshots = new ConcurrentQueue<MachineSnapshot>();
        using var subscription = api.Subscribe(snapshots.Enqueue);
        Check(snapshots.Count == 1 && !api.GetSnapshot().StopConfirmed, "初次订阅重放快照，停稳未知");
        var rejected = await api.StartAsync(Command());
        Check(!rejected.Accepted && rejected.Reason.Length > 0 && !snapshots.Any(s => s.State == MachineState.Running),
            "未复位拒绝启动，不发布运行中");
        await machine.InitializeAsync();
        Check(api.GetSnapshot() is { State: MachineState.Stopped, StopConfirmed: true, InitValid: false },
            "反馈确认停稳与复位初始化独立");

        async Task InterruptReset(bool previousFault, bool abort)
        {
            entered = Signal();
            stopEntered = Signal();
            releaseStop = Signal();
            body = async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
            int before = lastStep;
            var meta = Command();
            var receipt = await api.ResetAsync(meta);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var current = api.GetSnapshot();
            Check(receipt.Accepted && receipt.CommandId == meta.CommandId && current.OperationId == receipt.OperationId
                && current.State == MachineState.Resetting && current.FaultLatched == previousFault && !current.InitValid
                && current.ResetProgress is { Step: 2, Target: "假设备", State: ResetStepState.Running },
                "复位受理先于完成，进度关联本次复位，旧故障尚未解锁");
            Check(!(await api.StartAsync(Command())).Accepted && !(await api.ResetAsync(Command())).Accepted
                && !(await api.SetModeAsync(MachineMode.Manual, Command())).Accepted, "复位期间执行互斥");
            var stop = abort ? await api.AbortAsync(Command()) : await api.StopAsync(Command());
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(stop.Accepted && stop.OperationId == receipt.OperationId && independentStop && fastStop == abort
                && machine.State == (abort ? MachineState.Fault : MachineState.Stopping) && !machine.CanReset,
                "停止复位使用独立令牌，先等待停止回执");
            releaseStop.TrySetResult();
            await UntilAsync(() => !machine.OperationActive);
            var end = api.GetSnapshot();
            Check(lastStep == before && end.StopConfirmed && !end.InitValid && end.CanReset
                && end.FaultLatched == (previousFault || abort)
                && end.State == (previousFault || abort ? MachineState.Fault : MachineState.Stopped),
                "中断后跳过剩余复位步骤，按原故障锁存决定终态");
        }

        await InterruptReset(false, false);
        await InterruptReset(false, true);
        await InterruptReset(true, false);
        body = _ => throw new InvalidOperationException("假设备初始化失败");
        await RejectAsync(machine.ResetAsync, "复位步骤异常上报");
        Check(machine.GetSnapshot() is { State: MachineState.Fault, InitValid: false, FaultLatched: true,
            ResetProgress: { Step: 2, State: ResetStepState.Failed, Error: "假设备初始化失败" } } && lastStep == 0,
            "复位失败锁存故障，记录失败步骤且不执行后续步骤");
        body = _ => Task.CompletedTask;
        await machine.ResetAsync();
        Check(api.GetSnapshot() is { State: MachineState.Idle, InitValid: true, Ready: true,
            FaultLatched: false, CanStart: true, ResetProgress: { Step: 4, State: ResetStepState.Completed } }
            && lastStep == 1, "仅完整复位通过终检后解除故障");
        Check(!(await api.ResetAsync(Command())).Accepted, "Idle 拒绝重复复位");
        machine.Configure(plan with { Items = [] }, settings.Axes, "", false);
        var refused = await api.StartAsync(Command());
        Check(!refused.Accepted && refused.Reason.Contains("没有启用") && machine.State == MachineState.Idle
            && !machine.TaskActive && !snapshots.Any(s => s.State == MachineState.Running),
            "外部执行入口拒绝时不进入运行中，也不占用执行位置");
        machine.Configure(plan, settings.Axes, "", false);
        entered = Signal();
        fake.Action = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new(ActionResult.Success);
        };
        var start = await api.StartAsync(Command());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(start.Accepted && api.GetSnapshot() is { State: MachineState.Running, CanStop: true, CanAbort: true },
            "启动回执与执行完成分离");
        Check((await api.AbortAsync(Command())).Accepted && machine.State == MachineState.Fault, "运行中急停立刻锁存故障");
        await UntilAsync(() => !machine.TaskActive);
        Check(machine.LastResult?.Result == PlanResult.Faulted && !machine.CanStart && machine.CanReset,
            "退出和停稳不自动解锁急停");
        await machine.ResetAsync();
        await machine.AbortAsync();
        Check(machine.GetSnapshot() is { State: MachineState.Fault, StopConfirmed: true, FaultLatched: true },
            "空闲时急停同样锁存故障");
        await machine.ResetAsync();
        var revisions = snapshots.Select(s => s.Revision).ToArray();
        Check(revisions.Zip(revisions.Skip(1), (a, b) => a < b).All(increasing => increasing),
            "快照修订号严格递增");
        subscription.Dispose();
        int oldCount = snapshots.Count;
        await api.SetModeAsync(MachineMode.Manual, Command());
        Check(oldCount == snapshots.Count, "退订不再接收反馈");
        await machine.ShutdownAsync();

        await VerifyStationaryAndManual();
    }

    private static async Task VerifyStationaryAndManual()
    {
        var settings = Settings() with { Axes = Settings().Axes.Select((a, i) => a with { Number = i }).ToArray() };
        var plan = TestPlanSnapshot.Create(Plan([Step("T03")]), settings);
        var fake = new FakeActions { MeasurementConnected = false };
        var machine = new MachineController(new() { IsSimulation = false, Address = "192.0.2.1", Port = 1234,
            MonitorIntervalMs = 50 }, fake, stopTimeout: TimeSpan.FromMilliseconds(400));
        await machine.InitializeAsync();
        await machine.AbortAsync();
        Check(machine.GetSnapshot() is { State: MachineState.Fault, StopConfirmed: false, CanReset: false,
            CanStop: false } && machine.CanConfigure, "无映射轴时急停仍锁存，允许修正配置且不虚报停稳");
        machine.Configure(plan, settings.Axes, "", false);
        await machine.RefreshAsync();
        await machine.ResetAsync();
        Check(machine.GetSnapshot() is { State: MachineState.Idle, Ready: false, CanStart: false },
            "空闲仍需检查必要测量设备许可");
        fake.PlatformX = 8;
        fake.PlatformY = -3;
        await UntilAsync(() => machine.Observation.Platform == new PlatformPosition(8, -3));
        Check(!machine.TaskActive && !machine.CanStart && machine.State == MachineState.Idle,
            "未接入测量设备且计划空闲时仍刷新平台的编码器反馈，不读取指令位置");
        machine.Configure(null, settings.Axes.Where(axis => axis.Name != "X").ToArray(), "缺少 X 轴", false);
        Check(machine.Observation.Platform == new PlatformPosition(null, -3), "移除 X 轴映射时立即清除旧读数并保留 Y 轴");
        machine.Configure(plan, settings.Axes, "", false);
        fake.MeasurementConnected = true;
        await machine.RefreshAsync();
        await machine.ResetAsync();
        var entered = Signal();
        fake.Action = _ => { fake.Moving = true; entered.TrySetResult(); return Task.FromResult(new ActionOutcome(ActionResult.Success)); };
        var run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await UntilAsync(() => machine.Runtime.Result == PlanResult.Completed);
        Check(machine.State == MachineState.Running && !run.IsCompleted && !machine.Condition.StopConfirmed,
            "执行已完成但反馈仍移动时不进入 Idle");
        fake.Moving = false;
        await run;
        Check(machine.State == MachineState.Idle && machine.CanStart, "确认停稳后方可再次启动");

        int stopCalls = 0;
        fake.Stop = () => { stopCalls++; fake.Moving = false; return Task.CompletedTask; };
        run = machine.StartAsync(new InlineProgress(_ => { }));
        await UntilAsync(() => machine.Runtime.Result == PlanResult.Completed && fake.Moving);
        await machine.StopAsync();
        Check((await run).Result == PlanResult.Cancelled && stopCalls == 1 &&
            machine.GetSnapshot() is { State: MachineState.Stopped, StopConfirmed: true, Progress.Result: PlanResult.Cancelled },
            "计划返回后等待停稳期间仍能停止，完成回执不会覆盖停止结果");
        await machine.ResetAsync();
        machine.SetMode(MachineMode.Manual);
        entered = Signal();
        fake.Enable = async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
        var command = await machine.ExecuteManualAsync(new(Command(), ManualAction.Enable));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(command.Accepted && machine.State == MachineState.Running && !machine.CanSwitchMode && !machine.CanReset,
            "手动动作同样占用 Running");
        await machine.StopAsync();
        Check(machine.State == MachineState.Stopped && !machine.Condition.Initialized && machine.CanReset,
            "中断手动动作需再复位");
        machine.SetMode(MachineMode.Automatic);
        await machine.ResetAsync();

        var stalled = Signal();
        entered = Signal();
        fake.Action = async _ => { entered.TrySetResult(); await stalled.Task; return new(ActionResult.Success); };
        run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check((await machine.StopAsync(Command())).Accepted, "阻塞执行不阻塞 Stop 受理");
        await UntilAsync(() => machine.State == MachineState.Fault);
        Check(machine.TaskActive && !machine.CanReset && !machine.Condition.CleanupComplete, "停止超时保留资源占用");
        stalled.TrySetResult();
        await run;
        Check(!machine.CanReset && machine.State == MachineState.Fault, "超时后的迟到完成不清故障");
        await machine.StopAsync();
        Check(machine.CanReset && machine.State == MachineState.Fault, "重新确认停止后只能人工复位");
        await machine.ShutdownAsync();
    }
}
