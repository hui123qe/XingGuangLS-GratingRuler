using System.Diagnostics;

namespace GratingRuler.Devices;

// 单轴平台编码器。运动线程写入实际走到的位置，监控线程独立读取。
internal sealed class MockMotionSource
{
    private double _positionMm;
    public double PositionMm => Volatile.Read(ref _positionMm);

    // 同一段运动可供位置比较器观察。回调中的时间为本段虚拟运动时间，与界面缩时无关。
    public async Task MoveToAsync(double target, double velocity, CancellationToken token,
        Action<long, double>? observe = null)
    {
        token.ThrowIfCancellationRequested();
        double start = PositionMm;
        if (start == target) return;
        double seconds = Math.Abs(target - start) / velocity;
        long durationNs = Math.Max(1, checked((long)Math.Round(seconds * 1e9)));
        // 约 25 倍速回放，短行程也保留可见的中间位置。
        double playbackMs = Math.Clamp(seconds * 1000 / 25, 150, 1500);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(15, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            double ratio = Math.Min(1, clock.Elapsed.TotalMilliseconds / playbackMs);
            double position = ratio == 1 ? target : start + (target - start) * ratio;
            Volatile.Write(ref _positionMm, position);
            observe?.Invoke((long)Math.Round(durationNs * ratio), position);
            if (ratio == 1) return;
        }
    }
}
