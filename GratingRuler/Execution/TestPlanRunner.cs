using GratingRuler.Models;

namespace GratingRuler.Execution;

// 仅调度 Item 和保存结果，没有第二套整机控制状态。
public sealed class TestPlanRunner(ITestActionExecutor actions,
    Func<TestItemSnapshot, int, ITestItemExecution>? itemFactory = null)
{
    private readonly object _gate = new();
    private RunControl? _active;
    private PlanRuntime _runtime = new();
    private TestPlanResult? _lastResult;
    private TestPlanSnapshot? _configured;
    internal IReadOnlyList<string> RequiredAxes { get; private set; } = [];
    internal string? Rejection { get; private set; } = "请配置测试计划。";
    public bool TaskActive { get { lock (_gate) return _active is not null; } }
    public PlanRuntime Runtime { get { lock (_gate) return _runtime; } }
    public TestPlanResult? LastResult { get { lock (_gate) return _lastResult; } }

    // 配方归执行端。控制器只查询入口许可和需要监控的轴名。
    internal void Configure(TestPlanSnapshot? plan, string error)
    {
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException("测试计划执行中。");
            _configured = plan?.Copy();
            RequiredAxes = _configured?.RequiredAxisNames.ToArray() ?? [];
            Rejection = plan is not null ? null : string.IsNullOrWhiteSpace(error) ? "请配置测试计划。" : error;
        }
    }

    internal Task<TestPlanResult> StartConfigured(ExecutionMode mode, IProgress<ExecutionUpdate> progress,
        CancellationToken token, Action<Exception> fault)
    {
        lock (_gate)
            return RunAsync(_configured ?? throw new InvalidOperationException(Rejection), mode, progress, token, fault);
    }

    public void RequestCancel(bool fast = false, Exception? fault = null)
    {
        lock (_gate) _active?.Cancel(fast, fault);
    }

    internal Task RequestStopAsync(ExecutionMode mode, bool fast, Exception? fault)
    {
        lock (_gate)
        {
            if (_active is not null) return _active.CancelAsync(fast, fault);
            // 计划已返回但整机仍在等待停稳时，仍可停止本次计划接管的轴。
            if (mode != ExecutionMode.AcsMotion || _runtime.Result != PlanResult.Completed || _configured is null)
                return Task.CompletedTask;
            int[] axes = _configured.Settings.Axes.Where(axis => RequiredAxes.Contains(axis.Name))
                .Select(axis => axis.Number).Distinct().ToArray();
            return Task.Run(() => actions.StopAxesAsync(axes, fast));
        }
    }

    public Task<TestPlanResult> RunAsync(TestPlan plan, ExecutionSettings settings, ExecutionMode mode,
        IProgress<ExecutionUpdate> progress, CancellationToken token = default, Action<Exception>? fault = null)
        => RunAsync(TestPlanSnapshot.Create(plan, settings), mode, progress, token, fault);

    public Task<TestPlanResult> RunAsync(TestPlanSnapshot plan, ExecutionMode mode,
        IProgress<ExecutionUpdate> progress, CancellationToken token = default, Action<Exception>? fault = null)
    {
        if (mode is not (ExecutionMode.Simulation or ExecutionMode.AcsMotion)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (plan.Items.Count == 0 || !plan.Items.Any(item => item.Enabled)) throw new InvalidOperationException("测试计划没有启用的测试项。");
        plan = plan.Copy();
        if (mode == ExecutionMode.AcsMotion) plan.ValidateAxes();
        RunControl control;
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException("已有测试计划正在执行。");
            control = new(token);
            _active = control;
            _runtime = new(TotalCount: plan.Items.Count);
            _lastResult = null;
        }
        return Task.Run(async () =>
        {
            bool cleanupComplete = true;
            TestItemResult[] results = plan.Items.Select((item, index) => new TestItemResult(index, item.Name,
                item.Enabled ? ItemState.Pending : ItemState.Skipped, ItemVerdict.None, item.Enabled ? "" : "已禁用")).ToArray();
            string detail = "未采集，未判定";
            TestPlanResult final;
            try
            {
                for (int index = 0; index < plan.Items.Count; index++)
                {
                    control.Token.ThrowIfCancellationRequested();
                    if (!plan.Items[index].Enabled) continue;
                    lock (_gate) _runtime = _runtime with { CurrentItemIndex = index };
                    ITestItemExecution item = itemFactory?.Invoke(plan.Items[index], index) ?? new TestItemExecution(plan.Items[index], index);
                    var context = new ItemExecutionContext(actions, plan.Settings, mode, progress,
                        () => control.Fault, () => control.FastStop, ReportFault, () => cleanupComplete = false);
                    TestItemResult result = await item.RunAsync(context, control.Token).ConfigureAwait(false);
                    results[index] = result;
                    if (result.Captures.Count != 0) detail = "采集完成，未判定";
                    bool completed = result.State == ItemState.Completed;
                    lock (_gate) if (completed) _runtime = _runtime with { CompletedCount = _runtime.CompletedCount + 1 };
                    progress.Report(new(index, result.State.ToString(), result.Detail, completed,
                        ItemState: result.State, Verdict: result.Verdict));
                    if (result.State == ItemState.Faulted) { ReportFault(new InvalidOperationException(result.Detail)); break; }
                    if (result.State == ItemState.Stopped) { control.Cancel(false); break; }
                    if (!completed) throw new InvalidOperationException("测试项没有返回有效终态。");
                    // Completed + Fail 是测试判定，不是设备故障，继续下一项。
                }
            }
            catch (OperationCanceledException) when (control.Token.IsCancellationRequested) { detail = "测试计划已取消"; }
            catch (Exception error) { ReportFault(error); detail = error.Message; }
            finally
            {
                lock (_gate)
                {
                    PlanResult result = control.Fault is not null ? PlanResult.Faulted
                        : control.Token.IsCancellationRequested ? PlanResult.Cancelled : PlanResult.Completed;
                    _runtime = _runtime with { Result = result };
                    final = new(plan.Name, plan.DeviceId, plan.Batch, result, Array.AsReadOnly(results),
                        control.Fault?.Message ?? (result == PlanResult.Cancelled ? "测试计划已取消" : detail), cleanupComplete);
                    _lastResult = final;
                    _active = null;
                    control.Dispose();
                }
            }
            return final;

            void ReportFault(Exception error)
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(_active, control)) return;
                    control.Cancel(true, error);
                }
                fault?.Invoke(error); // 立即通知整机，不等 Item 清理完成。
            }
        });
    }

    private sealed class RunControl(CancellationToken token) : IDisposable
    {
        private readonly CancellationTokenSource _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        private Exception? _fault;
        private int _fast;
        public CancellationToken Token => _cancel.Token;
        public Exception? Fault => Volatile.Read(ref _fault);
        public bool FastStop => Volatile.Read(ref _fast) != 0;
        private void RecordStop(bool fast, Exception? fault)
        {
            if (fault is not null) Interlocked.CompareExchange(ref _fault, fault, null);
            if (fast || fault is not null) Interlocked.Exchange(ref _fast, 1);
        }
        public void Cancel(bool fast, Exception? fault = null)
        {
            RecordStop(fast, fault);
            _cancel.Cancel();
        }
        public Task CancelAsync(bool fast, Exception? fault)
        {
            RecordStop(fast, fault);
            return _cancel.CancelAsync();
        }
        public void Dispose() => _cancel.Dispose();
    }
}
