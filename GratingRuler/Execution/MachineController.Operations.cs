namespace GratingRuler.Execution;

public sealed partial class MachineController
{
    private async Task RunOperationAsync(Operation op, Task work)
    {
        TestPlanResult? result = null;
        try
        {
            await work.ConfigureAwait(false);
            if (work is Task<TestPlanResult> plan) result = await plan.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (op.Cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            op.Error = error;
            ReportFault(error.Message, op.Id);
        }

        lock (_gate)
        {
            if (result is { Result: PlanResult.Faulted } && _state.State != MachineState.Fault)
                FaultLocked(result.Detail);
            if (result is { Result: PlanResult.Cancelled } && _state.State == MachineState.Running)
                _state.BeginStop();
        }

        // 执行退出、停止动作回执、停稳反馈分别核实。终检期间若有新的停止请求，必须等待该请求。
        while (true)
        {
            Task stop;
            bool verifyStop;
            lock (_gate)
            {
                stop = op.StopWork;
                verifyStop = op.VerifyStop;
            }
            Exception? failure = null;
            try
            {
                await stop.ConfigureAwait(false);
                if (verifyStop)
                    await ConfirmStationaryAsync().ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }

            lock (_gate)
            {
                if (_active != op) return;
                if (stop != op.StopWork) continue;
                if (verifyStop)
                {
                    if (result is { CleanupComplete: false }) failure ??= new InvalidOperationException(result.Detail);
                    if (op.StopTimedOut) failure ??= new TimeoutException("停止超时。");
                    if (!_conditions.Stopped) failure ??= new InvalidOperationException("未确认设备停稳。");
                    _cleanupComplete = failure is null;
                    if (failure is not null)
                    {
                        op.Error = failure;
                        _state.LatchFault("停止确认失败：" + failure.Message);
                    }
                    else if (_state.State == MachineState.Resetting && _conditions.ResetBlock() is { } reason)
                    {
                        op.Error = new InvalidOperationException(reason);
                        _state.LatchFault(reason);
                    }
                    else _state.Complete();
                }
                // 停止本身可以成功，同时保留先前锁存的故障。
                if (_state.State == MachineState.Fault && (!op.StopRequested || op.Fast)
                    && op.Kind is OperationKind.Reset or OperationKind.Manual)
                    op.Error ??= new InvalidOperationException(_state.Fault);
                if (result is not null)
                {
                    if (_state.FaultLatched)
                        result = result with { Result = PlanResult.Faulted, Detail = _state.Fault, CleanupComplete = _cleanupComplete };
                    else if (op.StopRequested && result.Result == PlanResult.Completed)
                        result = result with { Result = PlanResult.Cancelled, Detail = "测试计划已停止" };
                    _lastResult = result;
                }
                _active = null;
                op.End.TrySetResult(result);
            }
            op.Cancellation.Dispose();
            PublishSnapshot();
            return;
        }
    }

    private async Task<MachineObservation> SampleAsync(CancellationToken token)
    {
        await _sampleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            AxisSetup[] axes;
            long revision, sampleId;
            lock (_gate)
            {
                axes = _conditions.Axes;
                revision = _conditions.Revision;
                sampleId = ++_sampleId;
            }
            var observation = await _actions.ObserveAsync(DeviceMode, axes, _settings?.SafetyInputs ?? [], token)
                .ConfigureAwait(false);
            return observation with { ConfigurationRevision = revision, SampleId = sampleId };
        }
        finally { _sampleGate.Release(); }
    }

    private void Observe(MachineObservation observation)
    {
        lock (_gate)
        {
            if (_disposed || !_conditions.Observe(observation)) return;
            bool executing = _active?.Kind is OperationKind.Plan or OperationKind.Reset or OperationKind.Manual;
            string? fault = _conditions.RuntimeFault(_runner.RequiredAxes, executing, _active?.Kind == OperationKind.Plan);
            if (fault is not null) FaultLocked(fault);
            else if (!observation.ControllerConnected) _state.InvalidateInitialization();
        }
        PublishSnapshot();
    }

    private async Task VerifyResetAsync(CancellationToken token)
    {
        var sample = await SampleAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        Observe(sample);
        lock (_gate)
        {
            if (_conditions.ResetBlock() is { } reason) throw new InvalidOperationException(reason);
            token.ThrowIfCancellationRequested();
        }
    }

    private void OnResetProgress(Operation op, ResetProgress progress)
    {
        lock (_gate)
        {
            if (_active != op) return;
            _resetProgress = progress;
        }
        PublishSnapshot();
    }

    private async Task ConfirmStationaryAsync()
    {
        // 不能沿用已取消的命令令牌。终检只能使用本次执行退出后的设备反馈。
        using var deadline = new CancellationTokenSource(_stopTimeout);
        try
        {
            do
            {
                var sample = await SampleAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                Observe(sample);
                lock (_gate)
                {
                    if (_conditions.Stopped) return;
                    if (!sample.ControllerConnected || !sample.Axes.Values.Any(axis => axis.IsMoving))
                        throw new InvalidOperationException("缺少有效的停稳反馈。");
                }
                await Task.Delay(30, deadline.Token).ConfigureAwait(false);
            } while (true);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("等待设备停稳超时。");
        }
    }

    public async Task ShutdownAsync()
    {
        Operation? op;
        lock (_gate)
        {
            if (_disposed) return;
            _closing = true;
            op = _active;
            if (op is not null)
            {
                if (op.Kind != OperationKind.Refresh) _state.BeginStop();
                RequestStopLocked(op, false);
            }
        }
        PublishSnapshot();
        try
        {
            if (op is not null) await op.End.Task.WaitAsync(_stopTimeout).ConfigureAwait(false);
            lock (_gate)
                if (!_cleanupComplete) throw new InvalidOperationException("停止未确认，请检查设备并执行停止后再关闭。");
            await _monitor.StopAsync().ConfigureAwait(false);
            // 等待已进入设备层的状态读取退出后才断开连接。
            await _sampleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _actions.DisconnectAsync().ConfigureAwait(false);
                if (_ownsActions) _actions.Dispose();
            }
            finally { _sampleGate.Release(); }
            lock (_gate)
            {
                _disposed = true;
                _subscriptions.Clear();
            }
        }
        catch
        {
            lock (_gate) _closing = false;
            _monitor.Start();
            PublishSnapshot();
            throw;
        }
    }
}
