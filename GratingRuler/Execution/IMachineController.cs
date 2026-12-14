namespace GratingRuler.Execution;

// 命令回执只表示受理。执行状态和最终结果由后续快照发布。
public sealed record CommandMeta(Guid CommandId, string Source)
{
    public static CommandMeta Create(string source) => new(Guid.NewGuid(), source);
}

public sealed record CommandResult(Guid CommandId, bool Accepted, string Reason, long OperationId);
public enum ManualAction { Enable, Disable }
public sealed record ManualRequest(CommandMeta Command, ManualAction Action);

public sealed record MachineSnapshot(
    long Revision, long OperationId, CommandMeta? Command, MachineState State, MachineMode Mode,
    MachineCondition Condition, MachineObservation Observation, string Fault, bool FaultLatched,
    bool CanStart, bool CanStop, bool CanAbort, bool CanReset, bool CanSwitchMode, bool CanExecuteManual,
    string ReadinessDetail, string? ResetBlockedReason, PlanRuntime Progress, ResetProgress? ResetProgress)
{
    public bool Ready => Condition.Ready;
    public bool InitValid => Condition.Initialized;
    public bool StopConfirmed => Condition.StopConfirmed;
    public IReadOnlyList<string> Reasons => Array.AsReadOnly(new[] { CanStart ? null : ReadinessDetail, ResetBlockedReason }
        .OfType<string>().Distinct().ToArray());
}

public interface IMachineController
{
    Task<CommandResult> StartAsync(CommandMeta command);
    Task<CommandResult> StopAsync(CommandMeta command);
    Task<CommandResult> AbortAsync(CommandMeta command);
    Task<CommandResult> ResetAsync(CommandMeta command);
    Task<CommandResult> SetModeAsync(MachineMode mode, CommandMeta command);
    Task<CommandResult> ExecuteManualAsync(ManualRequest request);
    MachineSnapshot GetSnapshot();
    IDisposable Subscribe(Action<MachineSnapshot> observer, bool replayLatest = true);
}
