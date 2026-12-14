using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using GratingRuler.Devices;
using GratingRuler.Execution;
using GratingRuler.Infrastructure;

namespace GratingRuler.ViewModels;

public sealed class ExecutionViewModel : ObservableObject
{
    private readonly TestPlanEditor _parameters;
    private readonly MachineController _machine;
    private readonly IDisposable _subscription;
    private MachineSnapshot _snapshot;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private OperationNotice? _notice;
    private readonly string? _configurationError;
    private bool _closing, _awaitingRun, _updating;
    private int _generation;
    private string _scanAxis = "X", _timeout = "60";
    private string _feedback = "配置测试计划并执行整机复位后可启动。", _currentAction = "尚未开始";
    private string _xPosition = "--", _yPosition = "--", _activeStep = "--";
    private double _progress;
    private StepExecutionStatus? _selectedResult;

    public ExecutionViewModel(TestPlanEditor parameters, DeviceConnectionSettings? connectionSettings = null)
    {
        _parameters = parameters;
        try { connectionSettings ??= DeviceConnectionSettings.Load(); connectionSettings.Validate(); }
        catch (Exception error) { _configurationError = error.Message; connectionSettings = null; _feedback = error.Message; }
        _machine = new(connectionSettings, tasks: SystemTaskRegistry.CreateDefault());
        _snapshot = _machine.GetSnapshot();
        Axes = new([new("X"), new("Y"), new("Z", true), new("Rx", true), new("Ry", true), new("Rz", true)]);
        foreach (AxisConfiguration axis in Axes) axis.PropertyChanged += AxisChanged;
        _noticeTimer.Tick += (_, _) => DismissNotice();
        DismissNoticeCommand = new(_ => DismissNotice());
        StartCommand = new(async _ => await StartAsync(), _ => !_closing);
        StopCommand = new(async _ => await StopAsync(), _ => !_closing);
        FastStopCommand = new(async _ =>
        {
            DismissNotice();
            await RequestAsync(_machine.AbortAsync, "急停处理完成", "急停处理异常");
        }, _ => !_closing && _snapshot.CanAbort);
        ResetCommand = new(async _ => await ResetAsync(), _ => !_closing);
        RefreshCommand = new(async _ => await RequestAsync(_machine.RefreshAsync, "设备条件已刷新"),
            _ => !_closing && !_awaitingRun && _machine.CanRefresh);
        EnableCommand = new(async _ => await RequestAsync(() => _machine.ChangeEnableAsync(true), "已发送使能指令"),
            _ => CanConfigure && _snapshot.CanExecuteManual);
        DisableCommand = new(async _ => await RequestAsync(() => _machine.ChangeEnableAsync(false), "已发送去使能指令"),
            _ => CanConfigure && _snapshot.CanExecuteManual);
        ToggleModeCommand = new(_ =>
        {
            try
            {
                _machine.SetMode(IsManualMode ? MachineMode.Automatic : MachineMode.Manual);
                Feedback = $"已切换至{ModeText}";
                Log("模式切换", Feedback);
            }
            catch (Exception error) { Feedback = error.Message; }
        }, _ => CanSwitchMode);
        _parameters.Steps.CollectionChanged += StepsChanged;
        _parameters.PropertyChanged += ParametersChanged;
        _subscription = _machine.Subscribe(MachineChanged);
        ConfigureMachine();
        SyncPendingRows();
    }

    public ObservableCollection<AxisConfiguration> Axes { get; }
    public ObservableCollection<StepExecutionStatus> Steps { get; } = [];
    public StepExecutionStatus? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (!Set(ref _selectedResult, value)) return;
            OnPropertyChanged(nameof(DutSummary));
            OnPropertyChanged(nameof(ReferenceSummary));
            OnPropertyChanged(nameof(AcquisitionSummary));
        }
    }
    public string DutSummary => SelectedResult?.SimulatesEncoder == true ? "被测设备：光栅尺" : "被测设备：未连接";
    public string ReferenceSummary => $"测量基准：{SelectedResult?.Reference ?? "未选择"}";
    public string AcquisitionSummary => SelectedResult?.SimulatesEncoder == true ? "采集设备：三路采集卡" : "采集设备：未连接";
    public ObservableCollection<ExecutionEvent> Events { get; } = [];
    public string[] ScanAxes { get; } = ["X", "Y"];
    public string StartText => "启动测试计划";
    public string ScanAxis
    {
        get => _scanAxis;
        set { if (CanConfigure && Set(ref _scanAxis, value)) ConfigureMachine(); }
    }
    public string MotionTimeout { get => _timeout; set { if (CanConfigure && Set(ref _timeout, value)) ConfigureMachine(); } }
    public bool Connected => _machine.IsConnected;
    public bool CanConfigure => !_closing && !_awaitingRun && _machine.CanConfigure;
    public bool CanStart => !_closing && !_awaitingRun && !_parameters.IsBusy && _snapshot.CanStart;
    public bool CanStop => !_closing && _snapshot.CanStop;
    public bool CanReset => !_closing && _snapshot.CanReset;
    public MachineState MachineStatus => _snapshot.State;
    public bool IsManualMode => _snapshot.Mode == MachineMode.Manual;
    public bool CanSwitchMode => !_closing && !_awaitingRun && _snapshot.CanSwitchMode;
    public string ModeText => IsManualMode ? "手动模式" : "自动模式";
    public string ModeSwitchToolTip => !CanSwitchMode ? "运行、复位或停止清理期间不能切换模式"
        : IsManualMode ? "点击切换至自动模式，执行测试计划" : "点击切换至手动模式，进行设备维护";
    public RelayCommand ToggleModeCommand { get; }
    public string State => MachineStatus switch
    {
        MachineState.Idle => "空闲",
        MachineState.Resetting => "复位中",
        MachineState.Running => "运行中",
        MachineState.Stopping => "停止中",
        MachineState.Fault => "故障",
        _ => "已停止"
    };
    public string ReadinessDetail => _configurationError ??
        (_snapshot.State == MachineState.Resetting ? ResetStatus : _snapshot.ReadinessDetail);
    private string ResetStatus => _snapshot.ResetProgress is { } step
        ? $"复位 {step.Step}/{step.Total} · {step.Target}" : "正在准备复位";
    public string Feedback { get => _feedback; private set => Set(ref _feedback, value); }
    public string CurrentAction { get => _currentAction; private set => Set(ref _currentAction, value); }
    public string ActiveStep { get => _activeStep; private set => Set(ref _activeStep, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string XPosition { get => _xPosition; private set => Set(ref _xPosition, value); }
    public string YPosition { get => _yPosition; private set => Set(ref _yPosition, value); }
    public string ConnectionState => _configurationError is not null ? "配置未就绪" : Connected ? "已连接" : "未连接";
    public string ControllerSummary => $"运动控制器：{ConnectionState}";
    public string SafetySummary => Connected && _snapshot.Condition.SafetyHealthy ? "安全联锁：正常" : "安全联锁：未确认";
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand FastStopCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand EnableCommand { get; }
    public RelayCommand DisableCommand { get; }
    public RelayCommand DismissNoticeCommand { get; }
    public OperationNotice? Notice { get => _notice; private set => Set(ref _notice, value); }

    public Task InitializeAsync() => RequestAsync(_machine.InitializeAsync, "设备条件已读取，请执行整机复位");

    private void Explain(string title, string reason)
    {
        if (_closing) return;
        Feedback = reason;
        _noticeTimer.Stop();
        Notice = new(title, reason);
        _noticeTimer.Start();
    }

    private void DismissNotice()
    {
        _noticeTimer.Stop();
        Notice = null;
    }

    private async Task StopAsync()
    {
        if (!CanStop)
        {
            string reason = _machine.OperationActive ? "当前设备操作无法通过停止测试计划中断。"
                : _machine.IsSimulation ? "当前没有正在执行的测试计划。"
                : Connected ? "当前没有可停止的任务或已配置的轴。" : "运动控制器未连接，当前没有可停止的任务。";
            Explain("无法停止", reason);
            return;
        }
        DismissNotice();
        await RequestAsync(() => _machine.StopAsync(), "停止处理完成", "停止失败");
    }

    private async Task ResetAsync()
    {
        if ((_configurationError ?? _machine.ResetBlockedReason) is { } reason)
        {
            Explain("无法整机复位", reason);
            return;
        }
        DismissNotice();
        await RequestAsync(_machine.ResetAsync, "整机复位完成", "复位失败");
        if (_machine.State == MachineState.Idle) CurrentAction = "复位完成";
    }

    private async Task StartAsync()
    {
        ConfigureMachine();
        if (!CanStart)
        {
            string reason = _machine.State switch
            {
                MachineState.Running => "测试计划正在执行，请勿重复启动。",
                MachineState.Stopping => "正在停止并清理，请等待完成后再启动。",
                MachineState.Resetting => "整机正在复位，请等待完成后再启动。",
                _ when _awaitingRun => "上一次测试尚未结束，请稍后再启动。",
                _ when _parameters.IsBusy => "正在保存或加载测试计划，请稍后再启动。",
                _ => ReadinessDetail
            };
            Explain("无法启动测试计划", reason);
            return;
        }
        DismissNotice();
        int generation = ++_generation;
        try
        {
            _awaitingRun = true;
            _parameters.ExecutionActive = true;
            SyncPendingRows();
            Events.Clear();
            Progress = 0;
            ActiveStep = "--";
            CurrentAction = "准备执行";
            Feedback = "正在执行测试计划";
            var updates = new Progress<ExecutionUpdate>(update =>
            {
                if (generation != _generation || !_awaitingRun || _closing) return;
                if (update.StepIndex < 0 || update.StepIndex >= Steps.Count) return;
                StepExecutionStatus row = Steps[update.StepIndex];
                if (update.Capture is { } capture) row.Append(capture);
                if (_machine.State is MachineState.Stopping or MachineState.Fault) return;
                SelectedResult = row;
                _parameters.SelectedStep = _parameters.Steps[update.StepIndex];
                row.UpdateStatus(update.ItemState ?? ItemState.Running, update.Detail, update.Verdict);
                ActiveStep = $"{update.StepIndex + 1}/{Steps.Count} · {row.Name}";
                CurrentAction = update.ItemState.HasValue ? ItemText(update.ItemState.Value) : update.DisplayPhase ?? update.Phase;
                Progress = 100d * Steps.Count(step => step.State is ItemState.Completed or ItemState.Skipped) / Steps.Count;
                Log(update.ItemState.HasValue ? ItemText(update.ItemState.Value) : update.Phase, update.Detail);
            });
            TestPlanResult result = await _machine.StartAsync(updates);
            foreach (TestItemResult item in result.Items)
            {
                Steps[item.Index].UpdateStatus(item.State, item.Detail, item.Verdict);
                Steps[item.Index].Finish(item.Captures);
            }
            if (result.Items.LastOrDefault(item => item.State is ItemState.Completed or ItemState.Stopped or ItemState.Faulted) is { } last)
                SelectedResult = Steps[last.Index];
            Progress = 100d * result.Items.Count(item => item.State is ItemState.Completed or ItemState.Skipped) / result.Items.Count;
            Feedback = result.Result switch
            {
                PlanResult.Completed => $"测试计划执行完成，{result.Detail}。",
                PlanResult.Cancelled => "测试计划已停止，后续测试项未执行。",
                _ => $"测试计划故障：{result.Detail}"
            };
            CurrentAction = result.Result == PlanResult.Faulted ? result.Detail : result.Result == PlanResult.Cancelled ? "已停止" : "执行完成，未判定";
            Log(State, Feedback);
        }
        catch (Exception error)
        {
            Explain("启动测试计划失败", error.Message);
            CurrentAction = error.Message;
            Log("启动失败", Feedback);
        }
        finally
        {
            _awaitingRun = false;
            _parameters.ExecutionActive = _machine.OperationActive || !_machine.Condition.CleanupComplete;
            ConfigureMachine();
            UpdateCommands();
        }
    }

    private async Task RequestAsync(Func<Task> request, string completed, string? failureTitle = null)
    {
        try { await request(); Feedback = _machine.State == MachineState.Fault ? _machine.Fault : completed; Log(State, Feedback); }
        catch (OperationCanceledException)
        {
            CurrentAction = _machine.State == MachineState.Fault ? _machine.Fault : "已停止";
            Feedback = _machine.State == MachineState.Fault ? _machine.Fault : "当前操作已停止，请重新执行整机复位。";
        }
        catch (Exception error)
        {
            Feedback = error.Message;
            if (failureTitle is not null) Explain(failureTitle, error.Message);
            Log("操作失败", Feedback);
        }
        finally { ConfigureMachine(); ApplyMachineStatus(_machine.GetSnapshot()); }
    }

    private void ConfigureMachine()
    {
        if (_updating || _closing || _awaitingRun || _machine.OperationActive || _machine.TaskActive) return;
        _updating = true;
        try
        {
            AxisSetup[] axes = [];
            TestPlanSnapshot? plan = null;
            string error = "";
            try
            {
                ExecutionSettings settings = CreateSettings(!_machine.IsSimulation);
                axes = settings.Axes.ToArray();
                if (axes.Where(axis => axis.Number >= 0).GroupBy(axis => axis.Number).Any(group => group.Count() > 1))
                    throw new InvalidOperationException("配置的 ACS 轴号不能重复。");
                plan = TestPlanSnapshot.Create(_parameters.CreatePlan(), settings);
                if (!_machine.IsSimulation) plan.ValidateAxes();
            }
            catch (Exception failure) { plan = null; error = failure.Message; }
            _machine.Configure(plan, axes, error, _parameters.IsBusy);
        }
        finally { _updating = false; }
    }

    private ExecutionSettings CreateSettings(bool real)
    {
        double timeout = ParsePositive(MotionTimeout, "运动超时");
        if (timeout > 86400) throw new InvalidOperationException("单次运动超时不能超过 24 小时。");
        return new(ScanAxis, TimeSpan.FromSeconds(timeout), Axes.Select(axis => axis.Snapshot(real)).ToArray());
    }

    private void MachineChanged(MachineSnapshot snapshot)
    {
        if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(() => ApplyMachineStatus(snapshot)); return; }
        ApplyMachineStatus(snapshot);
    }
    private void ApplyMachineStatus(MachineSnapshot snapshot)
    {
        if (_closing || snapshot.Revision < _snapshot.Revision) return;
        _snapshot = snapshot;
        _parameters.ExecutionActive = _awaitingRun || !snapshot.Condition.TaskExited || !snapshot.Condition.CleanupComplete;
        if (snapshot.State == MachineState.Fault)
        {
            if (_awaitingRun)
                Steps.FirstOrDefault(row => row.State == ItemState.Running)?.UpdateStatus(ItemState.Faulted, snapshot.Fault);
            if (Feedback != snapshot.Fault) { Feedback = snapshot.Fault; Log("整机故障", Feedback); }
            CurrentAction = snapshot.Fault;
        }
        else if (snapshot.State == MachineState.Stopping) CurrentAction = "正在停止并清理";
        else if (snapshot.State == MachineState.Resetting) CurrentAction = ResetStatus;
        foreach (AxisConfiguration axis in Axes)
        {
            if (snapshot.Observation.Axes.TryGetValue(axis.Name, out var state))
            {
                axis.Status = $"{state.FeedbackPosition:0.######} · {(state.IsEnabled ? "使能" : "未使能")} · {(state.HasError ? "故障" : state.IsMoving ? "运动中" : "静止")}";
            }
            else axis.Status = "--";
        }
        var platform = snapshot.Observation.Platform;
        XPosition = FormatPosition(platform.XMm);
        YPosition = FormatPosition(platform.YMm);
        UpdateCommands();
    }

    public async Task ShutdownAsync()
    {
        _closing = true;
        DismissNotice();
        UpdateCommands();
        try
        {
            await _machine.ShutdownAsync();
            _subscription.Dispose();
            foreach (AxisConfiguration axis in Axes) axis.PropertyChanged -= AxisChanged;
            _parameters.Steps.CollectionChanged -= StepsChanged;
            _parameters.PropertyChanged -= ParametersChanged;
        }
        catch { _closing = false; UpdateCommands(); throw; }
    }

    private void SyncPendingRows()
    {
        Steps.Clear();
        foreach (var item in _parameters.Steps)
        {
            bool simulated = _machine.IsSimulation && item.Enabled
                && Models.TestItem.SupportsEncoderSimulation(_parameters.DutType, item.Reference, item.TaskId);
            Steps.Add(new(item, simulated));
        }
        SelectedResult = Steps.FirstOrDefault(row => row.State == ItemState.Pending);
    }
    private static string FormatPosition(double? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "--";
    private void Log(string phase, string detail)
    {
        Events.Insert(0, new(DateTime.Now.ToString("HH:mm:ss.fff"), phase, detail));
        while (Events.Count > 200) Events.RemoveAt(Events.Count - 1);
    }
    private void AxisChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AxisConfiguration.Status)) return;
        ConfigureMachine();
    }
    private void StepsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!_awaitingRun) SyncPendingRows();
        ConfigureMachine();
    }
    private void ParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TestPlanEditor.PlanName) or nameof(TestPlanEditor.DeviceId)
            or nameof(TestPlanEditor.Batch) or nameof(TestPlanEditor.DutType) or nameof(TestPlanEditor.IsBusy)) ConfigureMachine();
    }
    private void UpdateCommands()
    {
        foreach (string name in new[] { nameof(Connected), nameof(CanConfigure), nameof(CanStart), nameof(CanStop), nameof(CanReset), nameof(State), nameof(ReadinessDetail), nameof(ConnectionState), nameof(ControllerSummary), nameof(SafetySummary), nameof(MachineStatus), nameof(IsManualMode), nameof(CanSwitchMode), nameof(ModeText), nameof(ModeSwitchToolTip) })
            OnPropertyChanged(name);
        foreach (RelayCommand command in new[] { StartCommand, StopCommand, FastStopCommand, ResetCommand, RefreshCommand, EnableCommand, DisableCommand, ToggleModeCommand })
            command.RaiseCanExecuteChanged();
    }
    private static string ItemText(ItemState state) => state switch
    {
        ItemState.Running => "执行中", ItemState.Completed => "已完成", ItemState.Stopped => "已停止",
        ItemState.Faulted => "故障", ItemState.Skipped => "已跳过", _ => "待执行"
    };
    internal static double ParsePositive(string text, string label)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value <= 0)
            throw new InvalidOperationException($"{label} 必须为正数。");
        return value;
    }
}

public sealed class AxisConfiguration(string name, bool preparePose = false) : ObservableObject
{
    private string _number = "", _velocity = "1", _acceleration = "10", _deceleration = "10", _tolerance = "0.01", _status = "--";
    private bool _preparePose = preparePose;
    public string Name { get; } = name;
    public bool IsPoseAxis => Name is "Z" or "Rx" or "Ry" or "Rz";
    public string Number { get => _number; set => Set(ref _number, value); }
    public bool PreparePose { get => _preparePose; set => Set(ref _preparePose, value); }
    public string Velocity { get => _velocity; set => Set(ref _velocity, value); }
    public string Acceleration { get => _acceleration; set => Set(ref _acceleration, value); }
    public string Deceleration { get => _deceleration; set => Set(ref _deceleration, value); }
    public string Tolerance { get => _tolerance; set => Set(ref _tolerance, value); }
    public string Status { get => _status; set => Set(ref _status, value); }

    public AxisSetup Snapshot(bool real)
    {
        int number = -1;
        if (real && !string.IsNullOrWhiteSpace(Number) && (!int.TryParse(Number, out number) || number < 0))
            throw new InvalidOperationException($"{Name} 轴号必须为非负整数。");
        MotionProfile profile = new(ExecutionViewModel.ParsePositive(Velocity, $"{Name} 姿态速度"),
            ExecutionViewModel.ParsePositive(Acceleration, $"{Name} 姿态加速度"), ExecutionViewModel.ParsePositive(Deceleration, $"{Name} 姿态减速度"));
        return new(Name, number, IsPoseAxis && PreparePose, profile, ExecutionViewModel.ParsePositive(Tolerance, $"{Name} 到位容差"));
    }
}

public sealed record ExecutionEvent(string Time, string Phase, string Detail);
public sealed record OperationNotice(string Title, string Reason);
