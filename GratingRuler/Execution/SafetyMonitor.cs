using GratingRuler.Devices.Acs;

namespace GratingRuler.Execution;

// 只使用平台编码器反馈。未映射的轴没有读数，不能用指令位置或测量尺代替。
public readonly record struct PlatformPosition(double? XMm, double? YMm)
{
    public static PlatformPosition FromAxes(IReadOnlyDictionary<string, AcsAxisStatus> axes)
    {
        return new(Position("X"), Position("Y"));
        double? Position(string name) => axes.TryGetValue(name, out var axis) && double.IsFinite(axis.FeedbackPosition)
            ? axis.FeedbackPosition : null;
    }
}

public sealed record MachineObservation(bool SafetyHealthy, bool ControllerConnected,
    bool MeasurementDevicesConnected, bool DeviceFault, string Detail,
    IReadOnlyDictionary<string, AcsAxisStatus> Axes)
{
    public long ConfigurationRevision { get; init; }
    public long SampleId { get; init; }
    public PlatformPosition Platform { get; init; } = ControllerConnected ? PlatformPosition.FromAxes(Axes) : default;
    public static MachineObservation Unknown { get; } = new(false, false, false, false, "设备条件尚未读取", new Dictionary<string, AcsAxisStatus>());
    public static MachineObservation Simulated { get; } = new(true, true, true, false, "未读取实际设备状态", new Dictionary<string, AcsAxisStatus>());
}

// 与计划调度独立运行；只发布设备条件，整机控制器决定是否锁存故障。
public sealed class SafetyMonitor(Func<CancellationToken, Task<MachineObservation>> sample,
    Action<MachineObservation> publish, TimeSpan interval)
{
    private CancellationTokenSource _stop = new();
    private Task? _loop;

    public void Start()
    {
        if (_loop is { IsCompleted: false }) return;
        if (_stop.IsCancellationRequested) { _stop.Dispose(); _stop = new(); }
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Task<MachineObservation> reading = sample(_stop.Token);
                try { publish(await reading.WaitAsync(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    // 退出前等正在进行的 SDK 读取返回，不能将后台读留给已断开的连接。
                    try { await reading.ConfigureAwait(false); } catch { }
                    break;
                }
                catch (TimeoutException)
                {
                    publish(MachineObservation.Unknown with { DeviceFault = true, Detail = "设备监控读取超时" });
                    // 不重复创建阻塞读任务，旧读完成后也不能覆盖超时故障。
                    try { await reading.ConfigureAwait(false); } catch { }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                publish(MachineObservation.Unknown with { DeviceFault = true, Detail = $"设备监控失败：{error.Message}" });
            }
            try { await Task.Delay(interval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
        }
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        if (_loop is not null) await _loop.ConfigureAwait(false);
    }
}
