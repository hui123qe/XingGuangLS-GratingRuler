namespace GratingRuler.Execution;

// 仅由 MachineController 在命令锁内推进。进入复位与解除故障是两个不同的时刻。
internal sealed class MachineStateMachine
{
    public MachineState State { get; private set; } = MachineState.Stopped;
    public string Fault { get; private set; } = "";
    public bool FaultLatched => Fault.Length != 0;
    public bool InitValid { get; private set; }

    public void InvalidateInitialization()
    {
        InitValid = false;
        if (State == MachineState.Idle) State = MachineState.Stopped;
    }

    public void BeginReset()
    {
        if (State is not (MachineState.Stopped or MachineState.Fault))
            throw new InvalidOperationException("只能在已停止或故障状态下复位。");
        InitValid = false;
        State = MachineState.Resetting;
    }

    public void BeginExecution()
    {
        if (State != MachineState.Idle || FaultLatched || !InitValid)
            throw new InvalidOperationException("请先完成整机复位。");
        State = MachineState.Running;
    }

    public void BeginStop()
    {
        InitValid = false;
        if (State != MachineState.Fault) State = MachineState.Stopping;
    }

    public void LatchFault(string reason)
    {
        if (!FaultLatched || State == MachineState.Resetting)
            Fault = string.IsNullOrWhiteSpace(reason) ? "整机运行故障" : reason;
        InitValid = false;
        State = MachineState.Fault;
    }

    // 调用前必须同时确认执行已退出、停止请求成功、设备已停稳。
    public void Complete()
    {
        switch (State)
        {
            case MachineState.Resetting:
                Fault = "";
                InitValid = true;
                State = MachineState.Idle;
                break;
            case MachineState.Running:
                State = MachineState.Idle;
                break;
            case MachineState.Stopping:
                State = FaultLatched ? MachineState.Fault : MachineState.Stopped;
                break;
            // Fault 不接受迟到的正常完成或停止完成。
        }
    }
}

internal sealed class ModeManager
{
    public MachineMode Mode { get; private set; } = MachineMode.Automatic;

    public bool CanChange(MachineState state, bool available) => available &&
        state is MachineState.Stopped or MachineState.Idle or MachineState.Fault;

    public bool CanExecuteManual(MachineState state, MachineCondition condition) =>
        Mode == MachineMode.Manual && state == MachineState.Idle && condition.Initialized
        && condition.SafetyHealthy && condition.FaultClear && condition.StopConfirmed
        && !condition.ManualBusy && condition.TaskExited;

    public void Change(MachineMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
    }
}
