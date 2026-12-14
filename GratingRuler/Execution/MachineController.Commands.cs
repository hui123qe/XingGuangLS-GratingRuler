namespace GratingRuler.Execution;

public sealed partial class MachineController
{
    // 面向控制适配器的接口只等待受理，不把设备完成时间算入命令回执。
    public Task<CommandResult> StartAsync(CommandMeta command) =>
        Accept(command, () => BeginPlan(command, null).Id);
    public Task<CommandResult> ResetAsync(CommandMeta command) =>
        Accept(command, () => BeginReset(command).Id);
    public Task<CommandResult> StopAsync(CommandMeta command) =>
        Accept(command, () => BeginPriorityStop(command, false).Id);
    public Task<CommandResult> AbortAsync(CommandMeta command) =>
        Accept(command, () => BeginPriorityStop(command, true).Id);
    public Task<CommandResult> SetModeAsync(MachineMode mode, CommandMeta command) =>
        Accept(command, () => ChangeMode(mode, command));
    public Task<CommandResult> ExecuteManualAsync(ManualRequest request) =>
        Accept(request.Command, () => BeginManual(request.Action, request.Command).Id);

    private static Task<CommandResult> Accept(CommandMeta command, Func<long> begin)
    {
        try
        {
            if (command.CommandId == Guid.Empty || string.IsNullOrWhiteSpace(command.Source))
                throw new ArgumentException("请提供命令编号和来源。");
            return Task.FromResult(new CommandResult(command.CommandId, true, "", begin()));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return Task.FromResult(new CommandResult(command.CommandId, false, error.Message, 0));
        }
    }

    // 工作台还需消费执行端返回的曲线和各项结果。这些入口共用上面的受理与状态转换路径。
    public Task<TestPlanResult> StartAsync(IProgress<ExecutionUpdate> progress)
    {
        var op = BeginPlan(CommandMeta.Create("测试工作台"), progress);
        return AwaitResultAsync(op);

        static async Task<TestPlanResult> AwaitResultAsync(Operation op)
        {
            var result = await op.End.Task.ConfigureAwait(false);
            return result ?? throw op.Error ?? new InvalidOperationException("执行端未返回测试计划结果。");
        }
    }

    public Task ResetAsync() => AwaitOperationAsync(BeginReset(CommandMeta.Create("整机复位")));
    public Task StopAsync(bool fast = false) => AwaitStopAsync(BeginPriorityStop(CommandMeta.Create(fast ? "急停" : "停止"), fast));
    public Task AbortAsync() => StopAsync(true);
    public Task ChangeEnableAsync(bool enable) => AwaitOperationAsync(BeginManual(
        enable ? ManualAction.Enable : ManualAction.Disable, CommandMeta.Create("维护界面")));
    public void SetMode(MachineMode mode) => ChangeMode(mode, CommandMeta.Create("设备状态栏"));
    public Task InitializeAsync() => RefreshAsync();
    public Task RefreshAsync() => AwaitOperationAsync(BeginRefresh());

    private static async Task AwaitOperationAsync(Operation op)
    {
        await op.End.Task.ConfigureAwait(false);
        if (op.Error is not null) throw op.Error;
        if (op.StopRequested) throw new OperationCanceledException("操作已停止。");
    }

    private async Task AwaitStopAsync(Operation op)
    {
        await op.End.Task.WaitAsync(_stopTimeout).ConfigureAwait(false);
        if (op.Kind == OperationKind.Stop && op.Error is not null) throw op.Error;
    }

    private long ChangeMode(MachineMode mode, CommandMeta command)
    {
        lock (_gate)
        {
            if (!_mode.CanChange(_state.State, Available))
                throw new InvalidOperationException("运行、复位或停止清理期间不能切换模式。");
            _mode.Change(mode);
            _command = command;
        }
        PublishSnapshot();
        return 0;
    }

    private Operation BeginPlan(CommandMeta command, IProgress<ExecutionUpdate>? progress)
    {
        Operation op;
        Task<TestPlanResult> execution;
        lock (_gate)
        {
            if (StartBlock(Conditions()) is { } reason) throw new InvalidOperationException(reason);
            op = new(_operationId + 1, OperationKind.Plan);
            // 先登记本次执行，再让外部入口同步校验。拒绝受理时不发布 Running。
            _active = op;
            try
            {
                execution = _runner.StartConfigured(DeviceMode,
                    new CurrentProgress(this, op, progress), op.Cancellation.Token, error => ReportFault(error.Message, op.Id));
            }
            catch
            {
                _active = null;
                op.Cancellation.Dispose();
                throw;
            }
            _state.BeginExecution();
            _lastResult = null;
            Register(op, command);
        }
        PublishSnapshot();
        _ = RunOperationAsync(op, execution);
        return op;
    }

    private sealed class CurrentProgress(MachineController owner, Operation op, IProgress<ExecutionUpdate>? target)
        : IProgress<ExecutionUpdate>
    {
        public void Report(ExecutionUpdate value)
        {
            lock (owner._gate)
                if (owner._active != op || owner._state.State != MachineState.Running) return;
            target?.Report(value);
            owner.PublishSnapshot();
        }
    }

    private Operation BeginReset(CommandMeta command)
    {
        Operation op;
        lock (_gate)
        {
            if (ResetBlock() is { } reason) throw new InvalidOperationException(reason);
            op = new(_operationId + 1, OperationKind.Reset) { Reset = _tasks.Get(SystemTaskKind.Reset) };
            _state.BeginReset();
            Register(op, command);
        }
        PublishSnapshot();
        _ = RunOperationAsync(op, Task.Run(() => op.Reset.ExecuteAsync(VerifyResetAsync,
            progress => OnResetProgress(op, progress), op.Cancellation.Token)));
        return op;
    }

    private Operation BeginManual(ManualAction action, CommandMeta command)
    {
        Operation op;
        int[] axes;
        lock (_gate)
        {
            if (!Enum.IsDefined(action)) throw new ArgumentException("不支持的手动操作。");
            if (!Available || !_mode.CanExecuteManual(_state.State, Conditions()) || !IsConnected)
                throw new InvalidOperationException("手动操作要求手动模式、整机空闲、控制器已连接且设备条件正常。");
            axes = ConfiguredAxes();
            if (axes.Length == 0) throw new InvalidOperationException("请先配置 ACS 轴号。");
            op = new(_operationId + 1, OperationKind.Manual);
            _state.BeginExecution();
            Register(op, command);
        }
        PublishSnapshot();
        _ = RunOperationAsync(op, Task.Run(() => _actions.EnableAsync(axes, action == ManualAction.Enable, op.Cancellation.Token)));
        return op;
    }

    private Operation BeginRefresh()
    {
        Operation op;
        lock (_gate)
        {
            if (!CanRefresh) throw new InvalidOperationException("设备被任务或清理占用。");
            op = new(_operationId + 1, OperationKind.Refresh);
            Register(op, CommandMeta.Create("设备状态读取"));
        }
        PublishSnapshot();
        _ = RunOperationAsync(op, Task.Run(async () =>
        {
            if (_settings is null) throw new InvalidOperationException("设备连接配置未就绪。");
            if (!IsSimulation && !_actions.IsConnected) await _actions.ConnectAsync(_settings.Address, _settings.Port).ConfigureAwait(false);
            Observe(await SampleAsync(op.Cancellation.Token).ConfigureAwait(false));
            _monitor.Start();
        }));
        return op;
    }

    private void Register(Operation op, CommandMeta command)
    {
        _operationId = op.Id;
        _active = op;
        _command = command;
        _resetProgress = null;
    }

    private int[] ConfiguredAxes() => _conditions.Axes.Where(axis => axis.Number >= 0)
        .Select(axis => axis.Number).Distinct().ToArray();

    private Operation BeginPriorityStop(CommandMeta command, bool fast)
    {
        Operation op;
        bool standalone;
        lock (_gate)
        {
            if (_closing || _disposed) throw new InvalidOperationException("程序正在关闭。");
            if (!fast && !StopAllowed) throw new InvalidOperationException("当前没有正在执行的操作。");
            standalone = _active is null;
            if (standalone) Register(new Operation(_operationId + 1, OperationKind.Stop), command);
            _command = command;
            op = _active!;
            if (fast) _state.LatchFault("已触发急停，请确认设备停稳并解除故障后执行整机复位。");
            else _state.BeginStop();
            RequestStopLocked(op, fast);
        }
        PublishSnapshot();
        if (standalone) _ = RunOperationAsync(op, Task.CompletedTask);
        return op;
    }

    public void ReportFault(string detail, long? taskId = null)
    {
        lock (_gate)
        {
            if (_disposed || (taskId.HasValue && _active?.Id != taskId)) return;
            FaultLocked(detail);
        }
        PublishSnapshot();
    }

    private void FaultLocked(string detail)
    {
        _state.LatchFault(detail);
        if (_active is { Kind: not OperationKind.Refresh } op) RequestStopLocked(op, true);
    }

    private void RequestStopLocked(Operation op, bool fast)
    {
        if (op.StopRequested && (!fast || op.Fast)) return;
        if (!op.StopRequested) _ = WatchStopAsync(op);
        op.StopRequested = true;
        op.Fast |= fast;
        Task stop = Task.CompletedTask;
        switch (op.Kind)
        {
            case OperationKind.Plan:
                // Runner 在测试项中停止已接管的轴，退出结果包含停止确认。
                stop = _runner.RequestStopAsync(DeviceMode, fast, fast ? new InvalidOperationException(_state.Fault) : null);
                break;
            case OperationKind.Reset:
                stop = op.Reset!.RequestStopAsync(fast);
                break;
            case OperationKind.Stop:
            case OperationKind.Refresh when fast:
            case OperationKind.Manual:
                int[] axes = ConfiguredAxes();
                // 未配置轴时仍锁存急停，但不能把空轴集合当作停稳反馈或未完成的运动。
                op.VerifyStop = IsSimulation || axes.Length > 0 || !_cleanupComplete;
                if (!IsSimulation && axes.Length > 0)
                    stop = Task.Run(() => _actions.IsConnected
                        ? _actions.StopAxesAsync(axes, fast)
                        : throw new InvalidOperationException("运动控制器未连接，无法发送停止指令。"));
                break;
        }
        op.StopWork = Task.WhenAll(op.StopWork, stop, op.Cancellation.CancelAsync());
    }

    private async Task WatchStopAsync(Operation op)
    {
        try { await op.End.Task.WaitAsync(_stopTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            lock (_gate)
            {
                if (_active != op) return;
                op.StopTimedOut = true;
                _cleanupComplete = false;
                _state.LatchFault("停止超时，尚未确认执行退出与设备停稳。");
            }
            PublishSnapshot();
        }
    }
}
