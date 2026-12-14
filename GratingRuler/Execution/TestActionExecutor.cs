using System.Diagnostics;
using EncoderDaq;
using GratingRuler.Devices;
using GratingRuler.Devices.Acs;

namespace GratingRuler.Execution;

// Action 层集中调用驱动；Runner 只负责调度、取消及结果。
public sealed class TestActionExecutor : ITestActionExecutor
{
    private readonly AcsController _controller = new();
    private readonly MockMotionSource _x = new(), _y = new();
    private readonly MockAcquisitionCard _card = new(noiseAmplitudeMm: 0.00001, seed: 17);
    public bool IsConnected => _controller.IsConnected;

    public Task ConnectAsync(string address, int port) => Task.Run(() => _controller.ConnectTcp(address, port));
    public Task DisconnectAsync() => Task.Run(_controller.Disconnect);

    public Task EnableAsync(IEnumerable<int> axes, bool enable, CancellationToken token = default) => Task.Run(() =>
    {
        foreach (int axis in axes.Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (enable) _controller.Enable(axis); else _controller.Disable(axis);
        }
    });

    public Task<IReadOnlyDictionary<string, AcsAxisStatus>> ReadAxesAsync(IEnumerable<AxisSetup> axes) => Task.Run<IReadOnlyDictionary<string, AcsAxisStatus>>(() =>
        axes.Where(axis => axis.Number >= 0).ToDictionary(axis => axis.Name, axis => _controller.GetAxisStatus(axis.Number)));

    public void EnsureReady(IEnumerable<int> axes, CancellationToken token)
    {
        if (!IsConnected) throw new InvalidOperationException("ACS 尚未连接。");
        foreach (int axis in axes)
        {
            token.ThrowIfCancellationRequested();
            AcsAxisStatus state = _controller.GetAxisStatus(axis);
            if (!state.IsEnabled || state.HasError || state.IsMoving)
                throw new InvalidOperationException($"轴 {axis} 未就绪：需已使能、无故障且静止。{state}");
        }
    }

    public Task<MachineObservation> ObserveAsync(ExecutionMode mode, IReadOnlyList<AxisSetup> axes,
        SafetyInputSettings[] inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode == ExecutionMode.Simulation)
            return Task.FromResult(MachineObservation.Simulated with { Platform = new(_x.PositionMm, _y.PositionMm) });
        if (mode != ExecutionMode.AcsMotion) throw new ArgumentOutOfRangeException(nameof(mode));

        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsConnected) return MachineObservation.Unknown;
            bool safe = inputs.Length == 3;
            foreach (SafetyInputSettings input in inputs)
            {
                token.ThrowIfCancellationRequested();
                safe &= _controller.ReadInput(input.Port, input.Bit) == input.HealthyLevel;
            }
            Dictionary<string, AcsAxisStatus> states = [];
            foreach (AxisSetup axis in axes.Where(axis => axis.Number >= 0))
            {
                token.ThrowIfCancellationRequested();
                states[axis.Name] = _controller.GetAxisStatus(axis.Number);
            }
            var failed = states.Where(pair => pair.Value.HasError).Select(pair => pair.Key).ToArray();
            string detail = failed.Length > 0 ? $"轴故障：{string.Join("、", failed)}"
                : !safe ? "安全回路、门锁或光幕未确认正常" : "必要测量设备尚未接入";
            return new MachineObservation(safe, true, false, failed.Length > 0, detail, states);
        }, token);
    }

    public async Task<ActionOutcome> ExecuteAsync(TestAction action, ExecutionSettings settings, ExecutionMode mode,
        int stepIndex, IProgress<ExecutionUpdate> progress, CancellationToken token)
    {
        try
        {
            await ExecuteCoreAsync(action, settings, mode, stepIndex, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(ActionResult.Success);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested) { return new(ActionResult.Cancelled, error); }
        catch (TimeoutException error) { return new(ActionResult.Timeout, error); }
        catch (Exception error) { return new(ActionResult.Fault, error); }
    }

    private async Task ExecuteCoreAsync(TestAction action, ExecutionSettings settings, ExecutionMode mode,
        int stepIndex, IProgress<ExecutionUpdate> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool real = mode == ExecutionMode.AcsMotion;
        switch (action)
        {
            case MoveToAction move:
                await MoveAsync(move.Axis, move.Target, move.Profile).ConfigureAwait(false);
                break;
            case WaitStableAction wait:
                Report(wait.Description, $"配置等待 {wait.Duration.TotalSeconds:0.###} s", displayPhase: "等待中");
                await Task.Delay(real ? wait.Duration : TimeSpan.FromMilliseconds(Math.Min(wait.Duration.TotalMilliseconds, 250)), token).ConfigureAwait(false);
                break;
            case AcquireAction acquire when !real:
                var acquisition = new SimulatedEncoderAcquisition(SimulatedAxis(settings.ScanAxis), _card, acquire,
                    phase => Report(phase, settings.ScanAxis));
                await acquisition.ExecuteAsync(token).ConfigureAwait(false);
                break;
            case ReportAction report:
                Report(report.Phase, report.Detail);
                break;
            default:
                throw new NotSupportedException($"不支持动作 {action.GetType().Name}。");
        }
        token.ThrowIfCancellationRequested();

        void Report(string phase, string detail, string? displayPhase = null) =>
            progress.Report(new(stepIndex, phase, detail, DisplayPhase: displayPhase));

        async Task MoveAsync(string name, double target, MotionProfile profile)
        {
            token.ThrowIfCancellationRequested();
            Report("运动中", $"{name} → {target:0.######}");
            token.ThrowIfCancellationRequested();
            if (!real)
            {
                if (name is "X" or "Y")
                    await SimulatedAxis(name).MoveToAsync(target, profile.Velocity, token).ConfigureAwait(false);
                else
                    await Task.Delay(150, token).ConfigureAwait(false);
                Report("已到位", name);
                return;
            }
            AxisSetup axis = settings.Axes.Single(axis => axis.Name == name);
            _controller.SetVelocity(axis.Number, profile.Velocity);
            token.ThrowIfCancellationRequested();
            _controller.SetAcceleration(axis.Number, profile.Acceleration);
            token.ThrowIfCancellationRequested();
            _controller.SetDeceleration(axis.Number, profile.Deceleration);
            token.ThrowIfCancellationRequested();
            _controller.MoveAbsolute(axis.Number, target);
            Stopwatch elapsed = Stopwatch.StartNew();
            AcsAxisStatus status = await _controller.WaitMotionEndAsync(axis.Number, settings.MotionTimeout, token).ConfigureAwait(false);
            // MOVE 清除不等于到位；在同一个运动超时内等待 INPOS 和目标容差。
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (status.HasError || !status.IsEnabled)
                    throw new InvalidOperationException($"轴 {name}/{axis.Number} 运动异常：{status}");
                if (elapsed.Elapsed >= settings.MotionTimeout)
                    throw new TimeoutException($"轴 {name} 未在时限内到位，目标 {target}，反馈 {status.FeedbackPosition}。");
                if (!status.IsMoving && status.IsInPosition && Math.Abs(status.FeedbackPosition - target) <= axis.Tolerance) break;
                await Task.Delay(20, token).ConfigureAwait(false);
                status = _controller.GetAxisStatus(axis.Number);
            }
            Report("已到位", $"{name} = {status.FeedbackPosition:0.######} mm");
        }
    }

    public Task StopAxesAsync(IEnumerable<int> axes, bool fast) => Task.Run(async () =>
    {
        List<Exception> failures = [];
        int[] numbers = axes.Distinct().ToArray();
        // 先向所有轴发送停止，再分别确认，单轴失败不阻止其余轴的停止请求。
        foreach (int axis in numbers)
        {
            try { if (fast) _controller.Kill(axis); else _controller.Halt(axis); }
            catch (Exception error) { failures.Add(new InvalidOperationException($"轴 {axis} 停止指令失败。", error)); }
        }
        foreach (int axis in numbers)
        {
            try { await _controller.WaitMotionEndAsync(axis, TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception error) { failures.Add(new InvalidOperationException($"轴 {axis} 停止未确认。", error)); }
        }
        if (failures.Count > 0) throw new AggregateException("部分轴停止失败，请检查设备。", failures);
    });

    private MockMotionSource SimulatedAxis(string axis) => axis switch
    {
        "X" => _x,
        "Y" => _y,
        _ => throw new ArgumentException($"无效的平台轴 {axis}。")
    };

    public void Dispose()
    {
        _card.Close();
        _controller.Dispose();
    }
}
