using System.Collections.Concurrent;
using System.Text.Json;
using GratingRuler.Execution;
using GratingRuler.Devices;
using GratingRuler.Devices.Acs;
using ACS.SPiiPlusNET;
using GratingRuler.Models;
using GratingRuler.ViewModels;

// 仅离线验证：仿真 Action 或内存假设备，不创建窗口、不连接硬件。真实模式分支只注入 FakeActions。
internal static partial class Program
{
    private static int _checks;

    private static async Task<int> Main()
    {
        try { await RunChecksAsync(); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task RunChecksAsync()
    {
        await RuntimeChecks();
        EncoderCardChecks();
        await EncoderWorkflowChecks();
        await WorkbenchChecks();
        ExecutionSettings settings = Settings();
        TestItem source = Step("T01-S");
        TestPlanSnapshot plan = TestPlanSnapshot.Create(Plan([source]), settings);
        Equal(plan.Items[0].Points(false), [0, 3, 6, 9, 10], "非整除间隔保留末端点");
        Equal(plan.Items[0].Points(true), [10, 9, 6, 3, 0], "反向使用同一组测量点");
        source.Fields["start"] = "8";
        Check(plan.Items[0].Start == 0, "编辑原始步骤不改变执行快照");
        Check(plan.Items[0].Fields["start"] == "0", "完整项目参数也保存独立快照");
        var configuredAxes = (AxisSetup[])settings.Axes;
        AxisSetup originalAxis = configuredAxes[0];
        configuredAxes[0] = originalAxis with { Number = 99 };
        Check(plan.Settings.Axes[0].Number == -1, "编辑轴配置不改变运行快照");
        configuredAxes[0] = originalAxis;

        TestPlan data = Plan([Step("T03") with { Reference = "基准尺" }, Step("T01-D")]);
        string saved = TestPlanSerializer.Serialize(data);
        TestPlan restored = TestPlanSerializer.Deserialize(saved);
        Check(restored.DeviceId == data.DeviceId && restored.Batch == data.Batch && restored.Items.Select(item => item.TaskId).SequenceEqual(["T03", "T01-D"]),
            "计划保存加载保留公共信息和项目顺序");
        Check(restored.Items.Select(item => item.Reference).SequenceEqual(["基准尺", "激光干涉仪"]),
            "计划保存加载保留各测试项的测量基准");
        using (JsonDocument document = JsonDocument.Parse(saved))
            Check(!document.RootElement.GetProperty("Plan").GetProperty("Items")[0].TryGetProperty("DeviceId", out _),
                "设备编号只存于 TestPlan，不重复保存到 TestItem");
        Reject(() => TestPlanSerializer.Deserialize(JsonSerializer.Serialize(new { Version = 3, Plan = data })),
            "仅接受当前版本的测试计划");
        var invalidReference = Plan([Step("T03") with { Reference = "轴反馈（需确认独立性）" }]);
        Reject(() => TestPlanSerializer.Deserialize(JsonSerializer.Serialize(new { Version = 4, Plan = invalidReference })),
            "加载计划时拒绝轴反馈基准");
        Reject(() => TestPlanSerializer.Serialize(invalidReference), "保存计划时拒绝轴反馈基准");

        TestItem descending = Step("T03");
        descending.Fields["start"] = "10";
        descending.Fields["end"] = "0";
        Equal(TestPlanSnapshot.Create(Plan([descending]), settings).Items[0].Points(false), [10, 7, 4, 1, 0], "下降行程点位顺序");
        TestItem invalid = Step("T01-S");
        invalid.Fields["cycles"] = "1.5";
        Reject(() => TestPlanSnapshot.Create(Plan([invalid]), settings), "拒绝非整数循环次数");
        invalid.Fields["cycles"] = "1";
        invalid.Fields["start"] = "NaN";
        Reject(() => TestPlanSnapshot.Create(Plan([invalid]), settings), "拒绝非有限运动参数");
        Reject(() => TestPlanSnapshot.Create(Plan([Step("T06")]), settings), "T06 在执行前拒绝");
        Reject(() => TestPlanSnapshot.Create(Plan([Step("T03"), Step("T05")]), settings), "禁止混用常规台和高速台");
        Reject(plan.ValidateAxes, "真实运动要求实际轴号");
        AxisSetup[] duplicate = settings.Axes.Select(axis => axis with { Number = 0 }).ToArray();
        Reject(() => TestPlanSnapshot.Create(Plan([Step("T03")]), settings with { Axes = duplicate }).ValidateAxes(), "拒绝参与轴号重复");

        TestPlanEditor editor = new();
        editor.DeviceId = "offline-check";
        Check(editor.TryAcceptStep(editor, false), "现有编辑器可提交执行步骤");
        editor.DeviceId = "updated-device";
        editor.Batch = "updated-batch";
        var itemEditor = editor.CreateStepEditor(true);
        Check(itemEditor.References.Count == 2 && itemEditor.References.Contains("基准尺")
            && itemEditor.References.Contains("激光干涉仪"), "测试项仅可选基准尺和激光干涉仪");
        itemEditor.Reference = "轴反馈";
        Check(!editor.TryAcceptStep(itemEditor, true), "编辑器禁止提交其他测量基准");
        itemEditor.Reference = "基准尺";
        Check(editor.TryAcceptStep(itemEditor, true) && editor.CreatePlan().DeviceId == "updated-device"
            && editor.CreatePlan().Batch == "updated-batch", "编辑 TestItem 不覆盖计划层公共信息");
        Check(editor.CreateStepEditor(true).Reference == "基准尺", "重开测试项保留选择的基准尺");
        Check(!editor.CanEditPlanType, "已有项目时固定计划的被测类型");
        ExecutionViewModel execution = new(editor, new() { IsSimulation = true, Address = "", Port = 0 });
        Check(!execution.CanStart && !execution.Connected, "初始未复位时不允许启动");
        ExecutionViewModel realExecution = new(editor, new() { IsSimulation = false, Address = "192.0.2.1", Port = 1234 });
        Check(!realExecution.CanStart, "未连接时不能启动真实运动");
        await realExecution.ShutdownAsync();
        await execution.ShutdownAsync();

        Reject(() => new DeviceConnectionSettings { IsSimulation = false, Address = "", Port = 0 }.Validate(),
            "真实连接必须提供配置文件中的地址和端口");
        Reject(() => JsonSerializer.Deserialize<DeviceConnectionSettings>("{\"Address\":\"\",\"Port\":0}"),
            "缺少仿真标志时拒绝隐式选择真实连接");
        ExecutionViewModel invalidExecution = new(editor, new() { IsSimulation = false, Address = "bad-ip", Port = 1 });
        Check(!invalidExecution.CanStart && invalidExecution.State == "已停止", "连接配置无效时阻止启动");
        await invalidExecution.ShutdownAsync();

        using TestActionExecutor actions = new();
        TestPlanRunner runner = new(actions);
        ConcurrentQueue<ExecutionUpdate> updates = new();
        TestItem[] steps = [Step("T03"), Step("T01-D"), Step("T02"), Step("T04"), Step("T07")];
        TestPlanResult result = await runner.RunAsync(Plan(steps), settings, ExecutionMode.Simulation, new InlineProgress(updates.Enqueue));
        Check(result.Result == PlanResult.Completed && result.Items.All(item => item.State == ItemState.Completed && item.Verdict == ItemVerdict.None),
            "项目完成与测量合格判定分离");
        Check(updates.Where(update => update.StepCompleted).Select(update => update.StepIndex).SequenceEqual([0, 1, 2, 3, 4]), "多种任务按顺序完成");
        var observation = await actions.ObserveAsync(ExecutionMode.Simulation, settings.Axes, [], default);
        Check(!actions.IsConnected && observation.Axes.Count == 0 && observation.Platform == new PlatformPosition(0, 0),
            "独立的平台读数不创建实际 ACS 连接或伪造 ACS 状态");
        Check(updates.Any(update => update.Phase == "采集未接入"), "未接入采集必须明确报告");
        using CancellationTokenSource cancellation = new();
        result = await runner.RunAsync(Plan([Step("T01-S"), Step("T03")]), settings, ExecutionMode.Simulation,
            new InlineProgress(update => { if (update.Phase == "运动中") cancellation.Cancel(); }), cancellation.Token);
        Check(result.Result == PlanResult.Cancelled && result.Items[0].State == ItemState.Stopped && result.Items[1].State == ItemState.Pending,
            "取消当前动作，未执行的测试项保持 Pending");
        result = await runner.RunAsync(Plan([Step("T05")]), settings, ExecutionMode.Simulation, new InlineProgress(_ => { }));
        Check(result.Result == PlanResult.Completed && !runner.TaskActive && runner.Runtime.CompletedCount == 1, "取消后 Runner 可再次调度且只有结果信息");
        bool duplicateRejected = false;
        result = await runner.RunAsync(Plan([Step("T04")]), settings, ExecutionMode.Simulation, new InlineProgress(update =>
        {
            if (update.Phase != "准备姿态") return;
            try { _ = runner.RunAsync(data, settings, ExecutionMode.Simulation, new InlineProgress(_ => { })); }
            catch (InvalidOperationException) { duplicateRejected = true; }
        }));
        Check(duplicateRejected, "Runner 拒绝并发调度");
        result = await runner.RunAsync(Plan([Step("T03"), Step("T03")]), settings, ExecutionMode.Simulation,
            new InlineProgress(update => { if (update.Phase == "姿态稳定") runner.RequestCancel(); }));
        Check(result.Result == PlanResult.Cancelled && result.Items[0].State == ItemState.Stopped && result.Items[1].State == ItemState.Pending,
            "Runner 取消传到等待中的 Action");
        result = await runner.RunAsync(data, settings, ExecutionMode.Simulation,
            new InlineProgress(_ => throw new InvalidOperationException("offline injected failure")));
        Check(result.Result == PlanResult.Faulted && result.Items[0].State == ItemState.Faulted && result.Items[0].Verdict == ItemVerdict.Invalid,
            "执行异常与测试不合格区分");

        var disabled = Step("T03") with { Enabled = false };
        Check(!TestPlanSerializer.Deserialize(TestPlanSerializer.Serialize(Plan([disabled]))).Items[0].Enabled, "禁用配置保存加载");
        Check(restored.Items.All(item => item.Enabled), "保存加载保留启用状态");
        List<int> created = [];
        TestPlanRunner verdictRunner = new(actions, (item, index) => { created.Add(index); return new VerdictItem(index, item.Name); });
        result = await verdictRunner.RunAsync(Plan([Step("T03"), disabled, Step("T03")]), settings, ExecutionMode.Simulation, new InlineProgress(_ => { }));
        Check(result.Result == PlanResult.Completed && result.Items[0].Verdict == ItemVerdict.Fail
            && result.Items[1].State == ItemState.Skipped && created.SequenceEqual([0, 2]), "不合格继续调度，禁用项不创建执行对象");
        await MachineChecks();
        Console.WriteLine($"PASS: {_checks} offline workflow checks. No device connection or motion commands.");
    }

    private static async Task MachineChecks()
    {
        var settings = Settings() with { Axes = Settings().Axes.Select((axis, index) => axis with { Number = index }).ToArray() };
        var plan = TestPlanSnapshot.Create(Plan([Step("T03"), Step("T03")]), settings);
        var fake = new FakeActions();
        var machine = new MachineController(new() { IsSimulation = false, Address = "192.0.2.1", Port = 1234, MonitorIntervalMs = 50 }, fake);
        machine.Configure(plan, settings.Axes, "", false);
        Check(machine.State == MachineState.Stopped && !machine.CanStart && !machine.GetSnapshot().StopConfirmed,
            "软件启动为 Stopped，未读取设备时停稳未知");
        await machine.InitializeAsync();
        Check(!machine.CanStart, "连接不等于初始化完成");
        await machine.ResetAsync();
        Check(machine.State == MachineState.Idle && machine.CanStart && machine.Condition.Ready && !machine.CanReset,
            "复位完成进入 Idle，许可通过才允许启动");
        Check(machine.Mode == MachineMode.Automatic && machine.CanSwitchMode, "默认自动模式，空闲时可切换");
        Reject(() => machine.ChangeEnableAsync(true), "自动模式拒绝手动使能");
        machine.SetMode(MachineMode.Manual);
        Check(!machine.CanStart && machine.State == MachineState.Idle, "手动模式禁用计划启动，不改写整机状态");
        Reject(() => machine.StartAsync(new InlineProgress(_ => { })), "手动模式不能绕过界面启动计划");
        await machine.ChangeEnableAsync(true);
        machine.SetMode(MachineMode.Automatic);
        Check(machine.CanStart, "切回自动模式恢复计划启动条件");


        fake.Safe = false;
        await machine.RefreshAsync();
        Check(machine.State == MachineState.Idle && !machine.CanStart && !machine.Condition.Ready, "空闲开门只撤销启动许可");
        fake.Safe = true;
        await machine.RefreshAsync();
        Check(machine.CanStart, "空闲关门恢复许可，不虚构 NotReady 控制状态");
        machine.Configure(null, settings.Axes, "无效计划", false);
        Check(!machine.CanStart && machine.Condition.Ready && machine.State == MachineState.Idle, "计划无效由执行入口拒绝，不改变公共许可");
        machine.Configure(plan, settings.Axes, "", false);

        var entered = Signal();
        var cleanupEntered = Signal();
        var releaseCleanup = Signal();
        fake.Action = async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return new(ActionResult.Success); };
        fake.Stop = async () => { cleanupEntered.TrySetResult(); await releaseCleanup.Task; };
        Task<TestPlanResult> run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Reject(() => machine.StartAsync(new InlineProgress(_ => { })), "整机拒绝重复启动");
        Reject(() => machine.ChangeEnableAsync(true), "运行时拒绝手动操作");
        Check(!machine.CanSwitchMode, "运行期间模式切换禁用");
        Reject(() => machine.SetMode(MachineMode.Manual), "运行期间控制器拒绝切换");
        Task stop = machine.StopAsync();
        await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(machine.State == MachineState.Stopping && machine.TaskActive && !machine.CanReset, "停止等待清理，期间禁止复位和再启动");
        Reject(() => machine.SetMode(MachineMode.Manual), "停止清理期间拒绝切换");
        machine.ReportFault("清理期间安全故障");
        Reject(() => machine.SetMode(MachineMode.Manual), "故障清理期间拒绝切换");
        Check(machine.State == MachineState.Fault && machine.TaskActive, "故障立即锁存，不等待停止清理");
        releaseCleanup.TrySetResult();
        TestPlanResult result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        await stop;
        Check(result.Result == PlanResult.Faulted && result.Items[0].State == ItemState.Faulted
            && result.Items[1].State == ItemState.Pending && machine.State == MachineState.Fault, "故障优先于普通停止，迟到完成不清故障");
        machine.SetMode(MachineMode.Manual);
        Check(machine.State == MachineState.Fault && !machine.CanStart, "模式切换不解除故障");
        machine.SetMode(MachineMode.Automatic);
        var previous = machine.LastResult;
        machine.ReportFault("空闲故障");
        Check(ReferenceEquals(previous, machine.LastResult), "空闲故障不覆盖历史计划结果");
        await machine.ResetAsync();
        Check(machine.State == MachineState.Idle && ReferenceEquals(previous, machine.LastResult), "复位不清历史结果、不恢复任务");

        long oldId = machine.TaskId;
        entered = Signal();
        fake.Stop = () => Task.CompletedTask;
        run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        machine.ReportFault("旧任务迟到故障", oldId);
        Check(machine.State == MachineState.Running, "忽略旧任务故障回调");
        // 通过独立监控读到开门，不调用测试流程内的检查。
        fake.Safe = false;
        result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Check(machine.State == MachineState.Fault && result.Result == PlanResult.Faulted, "独立监控可取消阻塞动作");
        await RejectAsync(machine.ResetAsync, "安全条件未解除时复位失败");
        Check(machine.State == MachineState.Fault, "复位失败仍锁存 Fault");
        fake.Safe = true;
        await machine.RefreshAsync();
        await machine.ResetAsync();

        entered = Signal();
        fake.Stop = () => throw new InvalidOperationException("offline stop failure");
        run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await machine.StopAsync();
        result = await run;
        Check(!result.CleanupComplete && !machine.CanReset && !machine.CanStart && machine.State == MachineState.Fault,
            "停止失败保留资源占用，禁止复位和启动");
        Reject(() => machine.SetMode(MachineMode.Manual), "停止未确认时禁止模式切换");
        await RejectAsync(machine.ShutdownAsync, "停止未确认时不能断开设备");
        fake.Stop = () => Task.CompletedTask;
        await machine.StopAsync();
        Check(machine.State == MachineState.Fault && machine.CanReset, "再次确认停止只解除清理占用，不自动清除故障");
        await machine.ResetAsync();
        fake.Action = _ => Task.FromResult(new ActionOutcome(ActionResult.Timeout, new TimeoutException("offline timeout")));
        result = await machine.StartAsync(new InlineProgress(_ => { }));
        Check(result.Result == PlanResult.Faulted && result.Items[0].Verdict == ItemVerdict.Invalid, "动作超时进入故障而非不合格");
        await machine.ResetAsync();
        fake.Action = _ => Task.FromResult(new ActionOutcome(ActionResult.Success));
        result = await machine.StartAsync(new InlineProgress(_ => { }));
        Check(result.Result == PlanResult.Completed && machine.State == MachineState.Idle && !machine.TaskActive && machine.CanStart,
            "全部项目完成并停稳后回到 Idle，可再次启动");
        entered = Signal();
        fake.Action = async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return new(ActionResult.Success); };
        run = machine.StartAsync(new InlineProgress(_ => { }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await machine.StopAsync();
        result = await run;
        Check(result.Result == PlanResult.Cancelled && machine.State == MachineState.Stopped && !machine.CanStart
            && !machine.GetSnapshot().InitValid && machine.GetSnapshot().StopConfirmed && machine.CanReset
            && result.Items[0].State == ItemState.Stopped && result.Items[1].State == ItemState.Pending, "普通停止完成清理后回到 Stopped");
        await machine.ShutdownAsync();

        var readEntered = Signal();
        var readExited = new TaskCompletionSource<MachineObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new SafetyMonitor(_ => { readEntered.TrySetResult(); return readExited.Task; }, _ => { }, TimeSpan.FromMilliseconds(50));
        monitor.Start();
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task shutdown = monitor.StopAsync();
        Check(!shutdown.IsCompleted, "监控退出等待在途读取，不遗留访问已释放连接的任务");
        readExited.TrySetResult(MachineObservation.Simulated);
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task RejectAsync(Func<Task> action, string name)
    {
        try { await action(); }
        catch (InvalidOperationException) { Check(true, name); return; }
        throw new Exception($"FAIL: {name}");
    }

    private sealed class VerdictItem(int index, string name) : ITestItemExecution
    {
        public ItemState State { get; private set; } = ItemState.Pending;
        public Task<TestItemResult> RunAsync(ItemExecutionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            State = ItemState.Completed;
            return Task.FromResult(new TestItemResult(index, name, State, ItemVerdict.Fail, "离线注入不合格"));
        }
    }

    private sealed class FakeActions : ITestActionExecutor
    {
        public volatile bool Safe = true;
        public volatile bool Moving;
        public volatile bool MeasurementConnected = true;
        public volatile int PlatformX;
        public volatile int PlatformY;
        public bool IsConnected { get; private set; }
        public Func<CancellationToken, Task> Enable = _ => Task.CompletedTask;
        public Func<CancellationToken, Task<ActionOutcome>> Action = _ => Task.FromResult(new ActionOutcome(ActionResult.Success));
        public Func<Task> Stop = () => Task.CompletedTask;
        public Task ConnectAsync(string address, int port) { IsConnected = true; return Task.CompletedTask; }
        public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
        public Task EnableAsync(IEnumerable<int> axes, bool enable, CancellationToken token = default) => Enable(token);
        public Task StopAxesAsync(IEnumerable<int> axes, bool fast) => Stop();
        public Task<IReadOnlyDictionary<string, AcsAxisStatus>> ReadAxesAsync(IEnumerable<AxisSetup> axes)
            => Task.FromResult<IReadOnlyDictionary<string, AcsAxisStatus>>(axes.ToDictionary(axis => axis.Name, axis =>
                new AcsAxisStatus(axis.Number, axis.Name switch { "X" => PlatformX, "Y" => PlatformY, _ => 0 },
                    99, MotorStates.ACSC_MST_ENABLE |
                    (Moving ? MotorStates.ACSC_MST_MOVE : MotorStates.ACSC_MST_INPOS), 0, 0, 0, 0)));
        public async Task<MachineObservation> ObserveAsync(ExecutionMode mode, IReadOnlyList<AxisSetup> axes,
            SafetyInputSettings[] inputs, CancellationToken token)
            => mode == ExecutionMode.Simulation ? MachineObservation.Simulated
                : new(Safe, IsConnected, MeasurementConnected, false, "离线假设备条件", await ReadAxesAsync(axes));
        public async Task<ActionOutcome> ExecuteAsync(TestAction action, ExecutionSettings settings, ExecutionMode mode,
            int stepIndex, IProgress<ExecutionUpdate> progress, CancellationToken token)
        {
            try { return await Action(token); }
            catch (OperationCanceledException error) when (token.IsCancellationRequested) { return new(ActionResult.Cancelled, error); }
        }
        public void Dispose() { }
    }

    private static TestPlan Plan(IReadOnlyList<TestItem> items) => new("离线计划", "一维增量式光栅尺", "offline-check", "batch", items);

    private static ExecutionSettings Settings() => new("X", TimeSpan.FromSeconds(5),
        new[] { "X", "Y", "Z", "Rx", "Ry", "Rz" }.Select(name => new AxisSetup(name, -1,
            name is not ("X" or "Y"), new(1, 10, 10), 0.01)).ToArray());

    private static TestItem Step(string task) => new(task, "激光干涉仪", task,
        new()
        {
            ["start"] = "0", ["end"] = "10", ["spacing"] = "3", ["velocity"] = "1", ["acceleration"] = "10",
            ["samples"] = "10", ["sampleRate"] = "10000", ["triggerSpacing"] = "1",
            ["deceleration"] = "10", ["cycles"] = "1", ["settle"] = "0", ["duration"] = "0.01",
            ["poseZ"] = "0", ["poseRx"] = "0", ["poseRy"] = "0", ["poseRz"] = "0", ["poseSettle"] = "0",
            ["measurementAxis"] = "X"
        });

    private static void Equal(IEnumerable<double> actual, double[] expected, string name) => Check(actual.SequenceEqual(expected), name);
    private static void Reject(Action action, string name)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
        { Check(true, name); return; }
        throw new Exception($"FAIL: {name}");
    }
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception($"FAIL: {name}");
        _checks++;
    }
    private sealed class InlineProgress(Action<ExecutionUpdate> report) : IProgress<ExecutionUpdate>
    {
        public void Report(ExecutionUpdate value) => report(value);
    }
}
