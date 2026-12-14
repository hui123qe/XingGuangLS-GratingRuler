namespace GratingRuler.Execution;

public enum MachineMode { Automatic, Manual }
public enum MachineState { Stopped, Resetting, Idle, Running, Stopping, Fault }
public enum PlanResult { None, Completed, Cancelled, Faulted }
public enum ItemState { Pending, Running, Completed, Stopped, Faulted, Skipped }
public enum ItemVerdict { None, Pass, Fail, Invalid }
public enum ActionResult { Success, Cancelled, Timeout, Fault }

public sealed record ActionOutcome(ActionResult Result, Exception? Error = null);
public sealed record PlanRuntime(int CurrentItemIndex = -1, int CompletedCount = 0,
    int TotalCount = 0, PlanResult Result = PlanResult.None);
public sealed record TestItemResult(int Index, string Name, ItemState State, ItemVerdict Verdict, string Detail)
{
    public IReadOnlyList<MeasurementCapture> Captures { get; init; } = [];
}
public sealed record TestPlanResult(string PlanName, string DeviceId, string Batch, PlanResult Result,
    IReadOnlyList<TestItemResult> Items, string Detail, bool CleanupComplete = true);
// 测试进度只传递测试项与测量结果，平台位置由设备监控独立提供。
public sealed record ExecutionUpdate(int StepIndex, string Phase, string Detail, bool StepCompleted = false,
    string? DisplayPhase = null, ItemState? ItemState = null, ItemVerdict Verdict = ItemVerdict.None,
    MeasurementCapture? Capture = null);

public sealed record MachineCondition(bool SafetyHealthy, bool DevicesConnected, bool Initialized,
    bool PlanValid, bool AxesReady, bool ManualBusy, bool TaskExited, bool CleanupComplete, bool FaultClear)
{
    // 公共许可与计划入口校验分开。计划无效不改变整机状态。
    public bool StopConfirmed { get; init; }
    public bool Ready => SafetyHealthy && DevicesConnected && Initialized && AxesReady
        && !ManualBusy && TaskExited && CleanupComplete && StopConfirmed && FaultClear;
}
