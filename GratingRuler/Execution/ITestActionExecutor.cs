using GratingRuler.Devices;
using GratingRuler.Devices.Acs;

namespace GratingRuler.Execution;

public interface ITestActionExecutor : IDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(string address, int port);
    Task DisconnectAsync();
    Task EnableAsync(IEnumerable<int> axes, bool enable, CancellationToken token = default);
    Task<IReadOnlyDictionary<string, AcsAxisStatus>> ReadAxesAsync(IEnumerable<AxisSetup> axes);
    Task<MachineObservation> ObserveAsync(ExecutionMode mode, IReadOnlyList<AxisSetup> axes,
        SafetyInputSettings[] inputs, CancellationToken token);
    Task<ActionOutcome> ExecuteAsync(TestAction action, ExecutionSettings settings, ExecutionMode mode,
        int stepIndex, IProgress<ExecutionUpdate> progress, CancellationToken token);
    Task StopAxesAsync(IEnumerable<int> axes, bool fast);
}
