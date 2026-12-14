using System.Diagnostics;
using ACS.SPiiPlusNET;

namespace GratingRuler.Devices.Acs;

/// <summary>
/// 一个实例持有一个 ACS 连接。同步方法只等待 SDK 调用完成，不等待运动或 Buffer 执行完成。
/// 数值单位沿用控制器配置；SDK 异常原样向调用方传递。
/// </summary>
public sealed class AcsController : IDisposable
{
    private readonly object _gate = new();
    private Api? _api;
    private bool _disposed;

    /// <summary>仅表示本对象持有已打开的连接，不是控制器在线检测。</summary>
    public bool IsConnected
    {
        get { lock (_gate) return _api is not null; }
    }

    public void ConnectTcp(string address, int port, int communicationTimeoutMs = 3000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(communicationTimeoutMs);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_api is not null) throw new InvalidOperationException("请先断开当前 ACS 连接。");

            Api api = new();
            bool opened = false;
            try
            {
                Trace.TraceInformation($"ACS ConnectTcp {address}:{port}");
                api.OpenCommEthernetTCP(address, port);
                opened = true;
                _api = api;
                api.SetTimeout(communicationTimeoutMs);
            }
            catch (Exception error)
            {
                if (opened)
                {
                    try { CloseConnection(); }
                    catch (Exception closeError) { error.Data["AcsCloseError"] = closeError; }
                }
                throw;
            }
        }
    }

    /// <summary>关闭通信，不隐含停止运动、停止 Buffer 或去使能。</summary>
    public void Disconnect()
    {
        lock (_gate) CloseConnection();
    }

    public void SetCommunicationTimeout(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(milliseconds);
        Invoke(api => api.SetTimeout(milliseconds), $"SetCommunicationTimeout {milliseconds}");
    }

    public void Enable(int axis) => Invoke(api => api.Enable((Axis)axis), $"Enable axis={axis}");
    public void Disable(int axis) => Invoke(api => api.Disable((Axis)axis), $"Disable axis={axis}");
    public void SetVelocity(int axis, double value) =>
        Invoke(api => api.SetVelocity((Axis)axis, value), $"SetVelocity axis={axis} value={value}");
    public void SetAcceleration(int axis, double value) =>
        Invoke(api => api.SetAcceleration((Axis)axis, value), $"SetAcceleration axis={axis} value={value}");
    public void SetDeceleration(int axis, double value) =>
        Invoke(api => api.SetDeceleration((Axis)axis, value), $"SetDeceleration axis={axis} value={value}");
    public void SetJerk(int axis, double value) =>
        Invoke(api => api.SetJerk((Axis)axis, value), $"SetJerk axis={axis} value={value}");

    public void MoveAbsolute(int axis, double position) =>
        Invoke(api => api.ToPoint(MotionFlags.ACSC_NONE, (Axis)axis, position),
            $"MoveAbsolute axis={axis} position={position}");
    public void MoveRelative(int axis, double distance) =>
        Invoke(api => api.ToPoint(MotionFlags.ACSC_AMF_RELATIVE, (Axis)axis, distance),
            $"MoveRelative axis={axis} distance={distance}");
    public void Jog(int axis, double velocity) =>
        Invoke(api => api.Jog(MotionFlags.ACSC_NONE, (Axis)axis, velocity),
            $"Jog axis={axis} velocity={velocity}");

    /// <summary>使用 ACS 完整减速曲线停止运动。</summary>
    public void Halt(int axis) => Invoke(api => api.Halt((Axis)axis), $"Halt axis={axis}");
    /// <summary>使用 ACS 缩减减速曲线停止运动，不等同于硬件急停。</summary>
    public void Kill(int axis) => Invoke(api => api.Kill((Axis)axis), $"Kill axis={axis}");

    public double GetFeedbackPosition(int axis) => Invoke(api => api.GetFPosition((Axis)axis));
    public double GetReferencePosition(int axis) => Invoke(api => api.GetRPosition((Axis)axis));
    public AcsAxisStatus GetAxisStatus(int axis) => Invoke(api => ReadAxisStatus(api, axis));

    /// <summary>
    /// 轮询直至轴与电机的运动位均清除，返回最终状态；停止不代表到达目标或无故障。
    /// 取消/超时不发送停止命令。不能跨 Disconnect/Connect 继续等待。
    /// </summary>
    public Task<AcsAxisStatus> WaitMotionEndAsync(int axis, TimeSpan timeout,
        CancellationToken cancellationToken = default, int pollIntervalMs = 20)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pollIntervalMs);
        cancellationToken.ThrowIfCancellationRequested();
        Api connection = Invoke(api => api);
        Stopwatch elapsed = Stopwatch.StartNew();

        // SDK 短调用在后台执行；每轮释放锁，停止与其他查询可在轮询间进入。
        return Task.Run(async () =>
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfTimedOut();
                AcsAxisStatus? stoppedStatus = null;
                lock (_gate)
                {
                    Api api = GetConnection();
                    if (!ReferenceEquals(api, connection))
                        throw new InvalidOperationException("ACS 连接已更换，原运动等待已失效。");
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfTimedOut();
                    MotorStates motor = api.GetMotorState((Axis)axis);
                    AxisStates state = api.GetAxisState((Axis)axis);
                    if ((motor & MotorStates.ACSC_MST_MOVE) == 0 && (state & AxisStates.ACSC_AST_MOVE) == 0)
                        stoppedStatus = ReadAxisStatus(api, axis);
                }
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfTimedOut();
                if (stoppedStatus is { IsMoving: false }) return stoppedStatus;
                TimeSpan remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) ThrowIfTimedOut();
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(pollIntervalMs)
                    ? remaining : TimeSpan.FromMilliseconds(pollIntervalMs), cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);

        void ThrowIfTimedOut()
        {
            if (elapsed.Elapsed >= timeout)
                throw new TimeoutException($"等待 ACS 轴 {axis} 运动结束超时（{timeout}）。");
        }
    }

    public bool ReadInput(int port, int bit) => Invoke(api => api.GetInput(port, bit) != 0);
    public bool ReadOutput(int port, int bit) => Invoke(api => api.GetOutput(port, bit) != 0);
    public void WriteOutput(int port, int bit, bool value) =>
        Invoke(api => api.SetOutput(port, bit, value ? 1 : 0), $"WriteOutput port={port} bit={bit} value={value}");

    // buffer=-1 表示全局变量；index/column=-1 表示未指定该维下标。
    public int ReadInteger(string name, int buffer = -1, int index = -1, int column = -1)
    {
        ValidateScalar(name, index, column);
        return Invoke(api => index < 0 ? api.ReadIntegerScalar(name, (ProgramBuffer)buffer)
            : column < 0 ? api.ReadIntegerScalar(name, index, (ProgramBuffer)buffer)
            : api.ReadIntegerScalar(name, index, column, (ProgramBuffer)buffer));
    }

    public double ReadReal(string name, int buffer = -1, int index = -1, int column = -1)
    {
        ValidateScalar(name, index, column);
        return Invoke(api => index < 0 ? api.ReadRealScalar(name, (ProgramBuffer)buffer)
            : column < 0 ? api.ReadRealScalar(name, index, (ProgramBuffer)buffer)
            : api.ReadRealScalar(name, index, column, (ProgramBuffer)buffer));
    }

    public int[] ReadIntegers(string name, int start, int count, int buffer = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int end = RangeEnd(start, count);
        return Invoke(api => api.ReadIntegerVector(name, start, end, (ProgramBuffer)buffer));
    }

    public double[] ReadReals(string name, int start, int count, int buffer = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int end = RangeEnd(start, count);
        return Invoke(api => api.ReadRealVector(name, start, end, (ProgramBuffer)buffer));
    }

    public int[,] ReadIntegerMatrix(string name, int row, int rowCount, int column, int columnCount, int buffer = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int lastRow = RangeEnd(row, rowCount);
        int lastColumn = RangeEnd(column, columnCount);
        return Invoke(api => api.ReadRealIntegerMatrix(name, row, lastRow, column, lastColumn, (ProgramBuffer)buffer));
    }

    public double[,] ReadRealMatrix(string name, int row, int rowCount, int column, int columnCount, int buffer = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int lastRow = RangeEnd(row, rowCount);
        int lastColumn = RangeEnd(column, columnCount);
        return Invoke(api => api.ReadRealMatrix(name, row, lastRow, column, lastColumn, (ProgramBuffer)buffer));
    }

    public void WriteInteger(string name, int value, int buffer = -1, int index = -1, int column = -1)
    {
        ValidateScalar(name, index, column);
        WriteVariable(name, value, buffer, index, index, column, column);
    }

    public void WriteReal(string name, double value, int buffer = -1, int index = -1, int column = -1)
    {
        ValidateScalar(name, index, column);
        WriteVariable(name, value, buffer, index, index, column, column);
    }

    public void WriteIntegers(string name, int[] values, int start = 0, int buffer = -1) =>
        WriteVector(name, values, start, buffer);
    public void WriteReals(string name, double[] values, int start = 0, int buffer = -1) =>
        WriteVector(name, values, start, buffer);
    public void WriteIntegerMatrix(string name, int[,] values, int row = 0, int column = 0, int buffer = -1) =>
        WriteMatrix(name, values, row, column, buffer);
    public void WriteRealMatrix(string name, double[,] values, int row = 0, int column = 0, int buffer = -1) =>
        WriteMatrix(name, values, row, column, buffer);

    public void LoadBuffer(int buffer, string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Invoke(api => api.LoadBuffer((ProgramBuffer)buffer, source), $"LoadBuffer buffer={buffer}");
    }

    public void CompileBuffer(int buffer) =>
        Invoke(api => api.CompileBuffer((ProgramBuffer)buffer), $"CompileBuffer buffer={buffer}");
    public void RunBuffer(int buffer, string? label = null) =>
        Invoke(api => api.RunBuffer((ProgramBuffer)buffer, label), $"RunBuffer buffer={buffer} label={label}");
    public void StopBuffer(int buffer) =>
        Invoke(api => api.StopBuffer((ProgramBuffer)buffer), $"StopBuffer buffer={buffer}");
    public ProgramStates GetBufferState(int buffer) => Invoke(api => api.GetProgramState((ProgramBuffer)buffer));

    /// <summary>原始 ACS 指令，不添加换行、改写语句或重试。</summary>
    public void Command(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        Invoke(api => api.Command(command), $"Command {command}");
    }

    public string Transaction(string request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request);
        return Invoke(api => api.Transaction(request), $"Transaction {request}");
    }

    /// <summary>
    /// 在连接锁内执行同步 SDK 调用。不得保留 Api、改变连接生命周期、启动异步 SDK 调用或长时间等待。
    /// </summary>
    public void WithNative(Action<Api> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Invoke(action, "WithNative");
    }

    /// <inheritdoc cref="WithNative(Action{Api})"/>
    public T WithNative<T>(Func<Api, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Invoke(action, "WithNative");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            CloseConnection();
            _disposed = true;
        }
    }

    private void CloseConnection()
    {
        if (_api is null) return;
        Trace.TraceInformation("ACS Disconnect");
        _api.CloseComm();
        _api = null;
    }

    private Api GetConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _api ?? throw new InvalidOperationException("ACS 尚未连接。");
    }

    private T Invoke<T>(Func<Api, T> action, string? operation = null)
    {
        lock (_gate)
        {
            Api api = GetConnection();
            if (operation is not null) Trace.TraceInformation($"ACS {operation}");
            return action(api);
        }
    }

    private void Invoke(Action<Api> action, string operation) =>
        Invoke(api => { action(api); return true; }, operation);

    private static AcsAxisStatus ReadAxisStatus(Api api, int axis) => new(axis,
        api.GetFPosition((Axis)axis), api.GetRPosition((Axis)axis),
        api.GetMotorState((Axis)axis), api.GetAxisState((Axis)axis),
        api.GetMotorError((Axis)axis), api.GetMotionError((Axis)axis), api.GetFault((Axis)axis));

    private void WriteVector(string name, Array values, int start, int buffer)
    {
        ArgumentNullException.ThrowIfNull(values);
        int end = RangeEnd(start, values.Length);
        WriteVariable(name, values, buffer, start, end, -1, -1);
    }

    private void WriteMatrix(string name, Array values, int row, int column, int buffer)
    {
        ArgumentNullException.ThrowIfNull(values);
        int lastRow = RangeEnd(row, values.GetLength(0));
        int lastColumn = RangeEnd(column, values.GetLength(1));
        WriteVariable(name, values, buffer, row, lastRow, column, lastColumn);
    }

    private void WriteVariable(string name, object value, int buffer, int from1, int to1, int from2, int to2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Invoke(api => api.WriteVariable(value, name, (ProgramBuffer)buffer, from1, to1, from2, to2),
            $"WriteVariable name={name} buffer={buffer} range=[{from1}:{to1},{from2}:{to2}]");
    }

    private static void ValidateScalar(string name, int index, int column)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(index, -1);
        ArgumentOutOfRangeException.ThrowIfLessThan(column, -1);
        if (index < 0 && column >= 0) throw new ArgumentException("指定第二维下标时必须同时指定第一维下标。");
    }

    private static int RangeEnd(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return checked(start + (count - 1));
    }
}

/// <summary>一次顺序查询的结果，不是控制器同一时刻的原子快照。保留厂商状态位与故障码。</summary>
public sealed record AcsAxisStatus(int Axis, double FeedbackPosition, double ReferencePosition,
    MotorStates MotorState, AxisStates AxisState, int MotorError, int MotionError, SafetyControlMasks Fault)
{
    public bool IsEnabled => (MotorState & MotorStates.ACSC_MST_ENABLE) != 0;
    public bool IsInPosition => (MotorState & MotorStates.ACSC_MST_INPOS) != 0;
    public bool IsMoving => (MotorState & MotorStates.ACSC_MST_MOVE) != 0 || (AxisState & AxisStates.ACSC_AST_MOVE) != 0;
    public bool HasError => MotorError != 0 || MotionError != 0 || Fault != 0;
}
