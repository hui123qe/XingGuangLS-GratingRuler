using System;
using System.Collections.Generic;

namespace EncoderDaq;

public enum DaqState { Disconnected, Idle, Configured, Armed, Running, Completed, Fault }
public enum TriggerMode { Position, Time }
public enum ScanDirection { Forward = 1, Reverse = -1 }
public enum FrameStatus { Ok }

public sealed record AcquisitionConfig(TriggerMode Mode, double StartMm = 0, double EndMm = 0,
    double StepMm = 0, ScanDirection Direction = ScanDirection.Forward, double SampleHz = 0, long SampleCount = 0)
{
    public long ExpectedCount()
    {
        if (Mode == TriggerMode.Time)
        {
            if (!double.IsFinite(SampleHz) || SampleHz <= 0 || SampleHz > 1e9 || SampleCount < 0)
                throw new ArgumentException("时间触发需要有效的采样频率和非负样本数。");
            return SampleCount;
        }
        if (Mode != TriggerMode.Position || Direction is not (ScanDirection.Forward or ScanDirection.Reverse)
            || !double.IsFinite(StartMm) || !double.IsFinite(EndMm) || !double.IsFinite(StepMm)
            || StepMm <= 0 || (EndMm - StartMm) * (int)Direction < 0)
            throw new ArgumentException("位置触发的范围、方向或步距无效。");

        double intervals = Math.Abs(EndMm - StartMm) / StepMm;
        if (!double.IsFinite(intervals) || intervals >= long.MaxValue || StartMm + (int)Direction * StepMm == StartMm)
            throw new ArgumentException("触发点数量或步距超出表示范围。");
        // 用坐标判断末点是否在网格上，避免 (100.3 - 100) / 0.1 少算一个间隔。
        double nearest = Math.Round(intervals);
        double target = StartMm + (int)Direction * nearest * StepMm;
        double magnitude = Math.Max(Math.Abs(StartMm), Math.Abs(EndMm));
        double tolerance = Math.Min(StepMm / 4, 4 * (Math.BitIncrement(magnitude) - magnitude));
        if (Math.Abs(target - EndMm) <= tolerance) intervals = nearest;
        return (long)Math.Floor(intervals) + 1;
    }
}

public readonly record struct MeasurementFrame(long Sequence, long TimestampNs, double DutMm, double ReferenceMm,
    double LaserMm, double? TriggerPositionMm, FrameStatus Status);

public interface IAcquisitionCard
{
    DaqState State { get; }
    int PendingCount { get; }
    string? LastError { get; }
    void Open();
    void Configure(AcquisitionConfig config);
    void Arm();
    void Start();
    void Stop();
    MeasurementFrame[] ReadBatch(int maxFrames);
    void Close();
}

// 时钟只由 AdvanceTo 推进。卡内比较器使用无噪声 CH1，读数噪声仅施加在锁存值上。
public sealed class MockAcquisitionCard : IAcquisitionCard
{
    public const double DutScale = 1.000005;
    private readonly object _gate = new();
    private readonly Queue<MeasurementFrame> _fifo = new();
    private readonly int _capacity;
    private readonly double _noiseMm;
    private readonly Random _random;
    private Func<double, double>? _dutOffsetMm;
    private DaqState _state;
    private string? _error;
    private AcquisitionConfig _config = null!;
    private long _expected, _sequence, _startNs, _timeNs;
    private double _positionMm;
    private bool _hasPosition;

    public MockAcquisitionCard(int capacity = 16384, double noiseAmplitudeMm = 0, int seed = 1)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (!double.IsFinite(noiseAmplitudeMm) || noiseAmplitudeMm < 0)
            throw new ArgumentOutOfRangeException(nameof(noiseAmplitudeMm));
        _capacity = capacity;
        _noiseMm = noiseAmplitudeMm;
        _random = new Random(seed);
    }

    public DaqState State { get { lock (_gate) return _state; } }
    public int PendingCount { get { lock (_gate) return _fifo.Count; } }
    public string? LastError { get { lock (_gate) return _error; } }

    public void Open()
    {
        lock (_gate)
        {
            Require(DaqState.Disconnected);
            _state = DaqState.Idle;
        }
    }

    public void Configure(AcquisitionConfig config) => Configure(config, null);

    // 仅供离线工作台设置被测尺的读数误差，不改变 CH1 触发坐标。
    internal void Configure(AcquisitionConfig config, Func<double, double>? dutOffsetMm)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            if (_state is not (DaqState.Idle or DaqState.Configured or DaqState.Completed) || _fifo.Count != 0)
                throw new InvalidOperationException("请先停止采集并读空 FIFO，故障后需关闭并重新打开。");
            _expected = config.ExpectedCount();
            _config = config;
            _dutOffsetMm = dutOffsetMm;
            _state = DaqState.Configured;
        }
    }

    public void Arm()
    {
        lock (_gate)
        {
            Require(DaqState.Configured);
            _state = DaqState.Armed;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            Require(DaqState.Armed);
            if (_config.Mode == TriggerMode.Position &&
                (!_hasPosition || (_positionMm * DutScale - _config.StartMm) * (int)_config.Direction >= 0))
                throw new InvalidOperationException("启动位置采集前，CH1 必须位于首个触发点外侧。");
            _startNs = _timeNs;
            _sequence = 0;
            _state = DaqState.Running;
            if (_config.Mode == TriggerMode.Time) Latch(0, _positionMm, null);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_state is DaqState.Running or DaqState.Armed) _state = DaqState.Completed;
        }
    }

    public MeasurementFrame[] ReadBatch(int maxFrames)
    {
        if (maxFrames <= 0) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        lock (_gate)
        {
            if (_fifo.Count == 0) return Array.Empty<MeasurementFrame>();
            var frames = new MeasurementFrame[Math.Min(maxFrames, _fifo.Count)];
            for (int i = 0; i < frames.Length; i++) frames[i] = _fifo.Dequeue();
            return frames;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _fifo.Clear();
            _error = null;
            _dutOffsetMm = null;
            _hasPosition = false;
            _timeNs = 0;
            _positionMm = 0;
            _state = DaqState.Disconnected;
        }
    }

    public void AdvanceTo(long tNs, double xMm)
    {
        lock (_gate)
        {
            if (_state == DaqState.Disconnected) throw new InvalidOperationException("采集卡未打开。");
            if (tNs < 0 || (_hasPosition && tNs <= _timeNs)) throw new ArgumentOutOfRangeException(nameof(tNs));
            if (!double.IsFinite(xMm * DutScale)) throw new ArgumentOutOfRangeException(nameof(xMm));
            if (_state == DaqState.Running)
            {
                if (_config.Mode == TriggerMode.Position) CrossTargets(tNs, xMm);
                else SampleTime(tNs, xMm);
            }
            _timeNs = tNs;
            _positionMm = xMm;
            _hasPosition = true;
        }
    }

    private void CrossTargets(long endNs, double xMm)
    {
        int sign = (int)_config.Direction;
        double from = _positionMm * DutScale;
        double to = xMm * DutScale;
        if ((to - from) * sign <= 0) return;
        while (_state == DaqState.Running)
        {
            double target = _config.StartMm + sign * _sequence * _config.StepMm;
            if ((target - _config.EndMm) * sign > 0) target = _config.EndMm;
            if ((target - to) * sign > 0) break;
            double fraction = (target - from) / (to - from);
            long elapsed = _timeNs - _startNs + (long)Math.Round(fraction * (endNs - _timeNs));
            Latch(elapsed, target / DutScale, target);
        }
    }

    private void SampleTime(long endNs, double xMm)
    {
        while (_state == DaqState.Running)
        {
            // 由序号求采样时刻，避免非整数周期逐次舍入造成累计漂移。
            double offset = Math.Round(_sequence * 1e9 / _config.SampleHz);
            if (offset > endNs - _startNs) break;
            long elapsed = (long)offset;
            double fraction = (double)(elapsed - (_timeNs - _startNs)) / (endNs - _timeNs);
            Latch(elapsed, _positionMm + (xMm - _positionMm) * fraction, null);
        }
    }

    private void Latch(long timestampNs, double xMm, double? trigger)
    {
        if (_fifo.Count == _capacity)
        {
            _error = $"采集卡 FIFO 溢出，容量 {_capacity} 帧。";
            _state = DaqState.Fault;
            return;
        }
        double noise = _noiseMm == 0 ? 0 : (2 * _random.NextDouble() - 1) * _noiseMm;
        double dutMm = xMm * DutScale + (_dutOffsetMm?.Invoke(xMm) ?? 0) + noise;
        _fifo.Enqueue(new MeasurementFrame(_sequence++, timestampNs, dutMm,
            xMm * 1.000001, xMm, trigger, FrameStatus.Ok));
        if (_expected > 0 && _sequence == _expected) _state = DaqState.Completed;
    }

    private void Require(DaqState expected)
    {
        if (_state != expected) throw new InvalidOperationException($"采集卡状态为 {_state}，需要 {expected}。");
    }
}
