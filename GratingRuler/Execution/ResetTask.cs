namespace GratingRuler.Execution;

public enum SystemTaskKind { Reset }
public enum ResetAction { CheckPreconditions, ClearAlarms, InitializeDevices, HomeAxis, RestoreOutputs, VerifyReadyState }
public enum ResetStepState { Running, Completed, Cancelled, Failed }
public sealed record ResetProgress(int Step, int Total, ResetAction Action, string Target, ResetStepState State, string? Error = null);

// 可选动作由装配方提供执行、反馈核验和在途停止能力。检查与终检由设备事实驱动。
public sealed record ResetStep(ResetAction Action, string Target,
    Func<CancellationToken, Task>? Execute = null, Func<bool, CancellationToken, Task>? Stop = null);

public sealed class ResetDefinition
{
    public IReadOnlyList<ResetStep> Steps { get; }

    public ResetDefinition(IEnumerable<ResetStep> steps)
    {
        var ordered = steps.ToArray();
        if (ordered.Length < 2 || ordered[0].Action != ResetAction.CheckPreconditions ||
            ordered[^1].Action != ResetAction.VerifyReadyState)
            throw new ArgumentException("复位必须以前置检查开始并以最终核验结束。");
        foreach (var step in ordered[1..^1])
            if (!Enum.IsDefined(step.Action) || step.Action is ResetAction.CheckPreconditions or ResetAction.VerifyReadyState
                || step.Execute is null || step.Stop is null)
                throw new ArgumentException("可选复位动作必须提供执行和停止方法。");
        Steps = Array.AsReadOnly(ordered);
    }
}

public sealed class SystemTaskRegistry
{
    private ResetDefinition? _reset;
    private bool _sealed;

    public void Register(SystemTaskKind kind, ResetDefinition definition)
    {
        if (kind != SystemTaskKind.Reset || _sealed || _reset is not null)
            throw new InvalidOperationException("只能在装配阶段注册一次复位流程。");
        _reset = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    public void SealConfiguration()
    {
        if (_reset is null) throw new InvalidOperationException("未注册复位流程。");
        _sealed = true;
    }

    internal ResetTask Get(SystemTaskKind kind) => kind == SystemTaskKind.Reset && _sealed
        ? new ResetTask(_reset!) : throw new InvalidOperationException("复位流程未配置完成。");

    public static SystemTaskRegistry CreateDefault()
    {
        var tasks = new SystemTaskRegistry();
        tasks.Register(SystemTaskKind.Reset, new ResetDefinition([
            new(ResetAction.CheckPreconditions, "设备连接、安全许可及停稳"),
            new(ResetAction.VerifyReadyState, "最终核验")
        ]));
        tasks.SealConfiguration();
        return tasks;
    }
}

// 每次复位使用独立句柄，Stop 直接控制该次复位，不能复用上一次的取消状态。
internal sealed class ResetTask(ResetDefinition definition)
{
    private ResetStep? _current;

    public async Task ExecuteAsync(Func<CancellationToken, Task> verify, Action<ResetProgress> report, CancellationToken token)
    {
        for (int i = 0; i < definition.Steps.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            ResetStep step = definition.Steps[i];
            var progress = new ResetProgress(i + 1, definition.Steps.Count, step.Action, step.Target, ResetStepState.Running);
            Volatile.Write(ref _current, step);
            try
            {
                report(progress);
                token.ThrowIfCancellationRequested();
                if (step.Action is ResetAction.CheckPreconditions or ResetAction.VerifyReadyState)
                    await verify(token).ConfigureAwait(false);
                else
                    await step.Execute!(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                report(progress with { State = ResetStepState.Completed });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                report(progress with { State = ResetStepState.Cancelled });
                throw;
            }
            catch (Exception error)
            {
                report(progress with { State = ResetStepState.Failed, Error = error.Message });
                throw;
            }
            finally { Volatile.Write(ref _current, null); }
        }
    }

    public Task RequestStopAsync(bool fast)
    {
        var stop = Volatile.Read(ref _current)?.Stop;
        return stop is null ? Task.CompletedTask : Task.Run(() => stop(fast, CancellationToken.None));
    }
}
