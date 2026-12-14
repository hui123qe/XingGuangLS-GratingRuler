using System.Collections.ObjectModel;
using GratingRuler.Devices.Acs;

namespace GratingRuler.Execution;

// 设备事实只在控制器的锁内更新。连接、停稳、初始化和业务入口许可分别核对。
internal sealed class ConditionManager(bool simulated)
{
    private DateTime _observedAt;
    private long _lastSample;
    public AxisSetup[] Axes { get; private set; } = [];
    public long Revision { get; private set; }
    public MachineObservation Observation { get; private set; } = MachineObservation.Unknown;
    private bool Fresh => Observation.ConfigurationRevision == Revision &&
        (simulated || DateTime.UtcNow - _observedAt < TimeSpan.FromSeconds(5));

    public bool SetAxes(IReadOnlyList<AxisSetup> axes)
    {
        if (Axes.SequenceEqual(axes)) return false;
        if (!simulated)
        {
            // 轴号改变后，上一映射的编码器值不能继续显示在新轴名下。
            var platform = Observation.Platform;
            Observation = Observation with
            {
                Platform = new(StillMapped("X") ? platform.XMm : null, StillMapped("Y") ? platform.YMm : null)
            };
        }
        Axes = axes.ToArray();
        Revision++;
        return true;

        bool StillMapped(string name) => Observation.Axes.TryGetValue(name, out var status)
            && axes.Any(axis => axis.Name == name && axis.Number >= 0 && axis.Number == status.Axis);
    }

    public bool Observe(MachineObservation value)
    {
        // 监控超时等读取失败没有采样编号。带编号的旧反馈不能覆盖当前配置或较新的样本。
        if (value.SampleId != 0 && (value.ConfigurationRevision != Revision || value.SampleId < _lastSample)) return false;
        _lastSample = Math.Max(_lastSample, value.SampleId);
        Observation = value with
        {
            Axes = new ReadOnlyDictionary<string, AcsAxisStatus>(new Dictionary<string, AcsAxisStatus>(value.Axes))
        };
        _observedAt = DateTime.UtcNow;
        return true;
    }

    public bool Stopped
    {
        get
        {
            if (!Fresh || !Observation.ControllerConnected) return false;
            if (simulated) return true;
            // 没有有效映射或缺少反馈时，空集合不能作为停稳证明。
            return Axes.Any(axis => axis.Number >= 0) && Axes.Where(axis => axis.Number >= 0).All(axis =>
                Observation.Axes.TryGetValue(axis.Name, out var status) && status.Axis == axis.Number && !status.IsMoving
                && double.IsFinite(status.FeedbackPosition));
        }
    }

    public string? ResetBlock()
    {
        if (Observation.DeviceFault) return Observation.Detail;
        if (!Observation.ControllerConnected) return "运动控制器未连接，请在维护界面刷新轴状态。";
        if (!Fresh) return "设备反馈尚未更新，请刷新轴状态。";
        if (!Observation.SafetyHealthy) return "安全条件尚未确认正常，请检查设备状态。";
        if (!Stopped) return "尚未确认全部配置轴停稳，请检查轴映射和反馈。";
        if (Observation.Axes.Values.Any(axis => axis.HasError)) return "参与轴仍有故障。";
        return null;
    }

    public MachineCondition Evaluate(IReadOnlyList<string> required, bool initialized, bool planValid,
        bool busy, bool exited, bool cleanupComplete, bool faultLatched)
    {
        bool axesReady = simulated || required.All(name => Observation.Axes.TryGetValue(name, out var axis)
            && axis.IsEnabled && !axis.IsMoving && !axis.HasError);
        return new(Fresh && Observation.SafetyHealthy,
            Fresh && Observation.ControllerConnected && Observation.MeasurementDevicesConnected,
            initialized, planValid, axesReady, busy, exited, cleanupComplete, !faultLatched && !Observation.DeviceFault)
        {
            StopConfirmed = exited && cleanupComplete && Stopped
        };
    }

    public string? RuntimeFault(IReadOnlyList<string> required, bool executing, bool planRunning)
    {
        if (Observation.DeviceFault) return Observation.Detail;
        if (executing && (!Observation.SafetyHealthy || !Observation.ControllerConnected))
            return "运行联锁失效：" + Observation.Detail;
        if (planRunning && !simulated && required.Any(name =>
            !Observation.Axes.TryGetValue(name, out var axis) || !axis.IsEnabled || axis.HasError))
            return "执行中参与轴失去使能或发生故障";
        if (planRunning && !Observation.MeasurementDevicesConnected) return "执行中必要测量设备断开";
        return null;
    }
}
