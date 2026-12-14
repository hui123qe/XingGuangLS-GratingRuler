using GratingRuler.Devices;

namespace GratingRuler.Execution;

// 命令受理和状态转换共用一把锁。设备调用、执行退出、停稳检查和订阅通知在锁外等待。
public sealed partial class MachineController : IMachineController
{
    private enum OperationKind { Plan, Reset, Manual, Refresh, Stop }

    private sealed class Operation(long id, OperationKind kind)
    {
        public long Id => id;
        public OperationKind Kind => kind;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<TestPlanResult?> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ResetTask? Reset { get; init; }
        public Task StopWork { get; set; } = Task.CompletedTask;
        public bool StopRequested { get; set; }
        public bool VerifyStop { get; set; } = kind is OperationKind.Plan or OperationKind.Reset or OperationKind.Manual;
        public bool Fast { get; set; }
        public bool StopTimedOut { get; set; }
        public Exception? Error { get; set; }
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private readonly MachineStateMachine _state = new();
    private readonly ModeManager _mode = new();
    private readonly ConditionManager _conditions;
    private readonly ITestActionExecutor _actions;
    private readonly bool _ownsActions;
    private readonly TestPlanRunner _runner;
    private readonly DeviceConnectionSettings? _settings;
    private readonly SystemTaskRegistry _tasks;
    private readonly SafetyMonitor _monitor;
    private readonly TimeSpan _stopTimeout;
    private readonly List<Subscription> _subscriptions = [];
    private Operation? _active;
    private bool _closing, _disposed, _editorBusy;
    private bool _cleanupComplete = true;
    private long _operationId, _revision, _sampleId;
    private CommandMeta? _command;
    private ResetProgress? _resetProgress;
    private TestPlanResult? _lastResult;

    public MachineController(DeviceConnectionSettings? settings, ITestActionExecutor? actions = null,
        Func<TestItemSnapshot, int, ITestItemExecution>? itemFactory = null, SystemTaskRegistry? tasks = null,
        TimeSpan? stopTimeout = null)
    {
        settings?.Validate();
        _settings = settings is null ? null : settings with { SafetyInputs = settings.SafetyInputs.ToArray() };
        _ownsActions = actions is null;
        _actions = actions ?? new TestActionExecutor();
        _runner = new(_actions, itemFactory);
        _tasks = tasks ?? SystemTaskRegistry.CreateDefault();
        _stopTimeout = stopTimeout ?? TimeSpan.FromSeconds(15);
        if (_stopTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(stopTimeout));
        _conditions = new(IsSimulation);
        // 缩时运行时更频繁地读取内存中的平台位置。实机仍按配置轮询，UI 不额外访问 ACS。
        int intervalMs = IsSimulation ? 33 : settings?.MonitorIntervalMs ?? 200;
        _monitor = new(SampleAsync, Observe, TimeSpan.FromMilliseconds(intervalMs));
    }

    public bool IsSimulation => _settings?.IsSimulation == true;
    private ExecutionMode DeviceMode => IsSimulation ? ExecutionMode.Simulation : ExecutionMode.AcsMotion;
    // 命令锁内只读最近反馈，避免状态查询等待正在执行的 SDK 调用。
    public bool IsConnected { get { lock (_gate) return !_disposed && !IsSimulation && _conditions.Observation.ControllerConnected; } }
    public MachineState State { get { lock (_gate) return _state.State; } }
    public MachineMode Mode { get { lock (_gate) return _mode.Mode; } }
    public bool TaskActive { get { lock (_gate) return _active?.Kind == OperationKind.Plan; } }
    public bool OperationActive { get { lock (_gate) return _active is { Kind: not OperationKind.Plan }; } }
    public long TaskId { get { lock (_gate) return _operationId; } }
    public string Fault { get { lock (_gate) return _state.Fault; } }
    public TestPlanResult? LastResult { get { lock (_gate) return _lastResult; } }
    public PlanRuntime Runtime
    {
        get
        {
            lock (_gate)
            {
                var progress = _runner.Runtime;
                return _lastResult is null ? progress : progress with { Result = _lastResult.Result };
            }
        }
    }
    public MachineObservation Observation { get { lock (_gate) return _conditions.Observation; } }
    public MachineCondition Condition { get { lock (_gate) return Conditions(); } }
    public bool CanConfigure { get { lock (_gate) return Available; } }
    public bool CanRefresh { get { lock (_gate) return !_closing && !_disposed && _active is null; } }
    public bool CanStart { get { lock (_gate) return StartBlock(Conditions()) is null; } }
    public bool CanReset => ResetBlockedReason is null;
    public string? ResetBlockedReason { get { lock (_gate) return ResetBlock(); } }
    public bool CanSwitchMode { get { lock (_gate) return _mode.CanChange(_state.State, Available); } }
    public bool CanStop { get { lock (_gate) return StopAllowed; } }
    public bool CanAbort { get { lock (_gate) return !_closing && !_disposed; } }
    public string ReadinessDetail { get { lock (_gate) return StartBlock(Conditions()) ?? "启动条件已满足"; } }

    private bool Available => !_closing && !_disposed && _active is null && _cleanupComplete;
    private bool HasMappedAxes => _conditions.Axes.Any(axis => axis.Number >= 0);
    private bool StopAllowed => !_closing && !_disposed && (_active is { Kind: not OperationKind.Refresh }
        || (_active is null && (!_cleanupComplete || (!IsSimulation && IsConnected && HasMappedAxes))));
    private MachineCondition Conditions() => _conditions.Evaluate(_runner.RequiredAxes, _state.InitValid,
        _runner.Rejection is null, _editorBusy || _active is not null || _closing || _disposed,
        _active is null, _cleanupComplete, _state.FaultLatched);

    private string? StartBlock(MachineCondition condition)
    {
        if (_closing || _disposed) return "程序正在关闭。";
        if (_settings is null) return "设备连接配置无效。";
        if (_state.State == MachineState.Resetting) return "整机正在复位。";
        if (_state.State == MachineState.Stopping) return "正在停止并清理。";
        if (!_cleanupComplete) return "停止尚未确认，请先执行停止。";
        if (_state.FaultLatched) return _state.Fault;
        if (_state.State == MachineState.Running) return "正在执行，请勿重复启动。";
        if (_state.State != MachineState.Idle || !condition.Initialized) return "请执行整机复位。";
        if (_mode.Mode != MachineMode.Automatic) return "当前为手动模式，请切换至自动模式后再启动。";
        if (condition.ManualBusy) return "操作占用中。";
        if (!condition.SafetyHealthy) return "安全条件或设备反馈尚未确认正常。";
        if (!condition.DevicesConnected) return _conditions.Observation.Detail;
        if (!condition.StopConfirmed) return "设备尚未确认停稳。";
        if (!condition.AxesReady) return "参与轴尚未使能、静止或状态未读取。";
        if (!condition.Ready) return "公共运行条件未满足。";
        return _runner.Rejection;
    }

    private string? ResetBlock()
    {
        if (_closing || _disposed) return "程序正在关闭。";
        if (_settings is null) return "设备连接配置无效，请检查配置文件。";
        if (_state.State == MachineState.Idle) return "整机已空闲，无需重复复位。";
        if (_state.State == MachineState.Resetting) return "整机正在复位，请等待完成。";
        if (_state.State == MachineState.Stopping) return "正在停止并清理，请等待完成后再复位。";
        if (_state.State == MachineState.Running) return "请先停止当前操作，等待执行结束后再复位。";
        if (_active is not null || _editorBusy) return "当前操作尚未结束，请稍后再复位。";
        if (!_cleanupComplete) return "停止尚未确认，请先执行停止。";
        return _conditions.ResetBlock();
    }

    public void Configure(TestPlanSnapshot? plan, IReadOnlyList<AxisSetup> axes, string error, bool editorBusy)
    {
        lock (_gate)
        {
            if (!Available) return;
            _runner.Configure(plan, error);
            _editorBusy = editorBusy;
            if (_conditions.SetAxes(axes)) _state.InvalidateInitialization();
        }
        PublishSnapshot();
    }

    public MachineSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var condition = Conditions();
            string? start = StartBlock(condition);
            string? reset = ResetBlock();
            return new(_revision, _operationId, _command, _state.State, _mode.Mode, condition, _conditions.Observation,
                _state.Fault, _state.FaultLatched, start is null, StopAllowed, !_closing && !_disposed,
                reset is null, _mode.CanChange(_state.State, Available),
                Available && IsConnected && _mode.CanExecuteManual(_state.State, condition),
                start ?? "启动条件已满足", reset, Runtime, _resetProgress);
        }
    }

    public IDisposable Subscribe(Action<MachineSnapshot> observer, bool replayLatest = true)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = new Subscription(this, observer);
        lock (_gate) _subscriptions.Add(subscription);
        if (replayLatest) subscription.Deliver(GetSnapshot());
        return subscription;
    }

    private void PublishSnapshot()
    {
        Subscription[] observers;
        MachineSnapshot snapshot;
        lock (_gate)
        {
            _revision++;
            if (_subscriptions.Count == 0) return;
            snapshot = GetSnapshot();
            observers = _subscriptions.ToArray();
        }
        foreach (var observer in observers) observer.Deliver(snapshot);
    }

    private sealed class Subscription(MachineController owner, Action<MachineSnapshot> observer) : IDisposable
    {
        private long _revision = -1;
        public void Deliver(MachineSnapshot snapshot)
        {
            lock (this)
            {
                if (snapshot.Revision <= _revision) return;
                _revision = snapshot.Revision;
                try { observer(snapshot); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
            }
        }
        public void Dispose()
        {
            lock (this) _revision = long.MaxValue;
            lock (owner._gate) owner._subscriptions.Remove(this);
        }
    }
}
