using EncoderDaq;
using GratingRuler.Devices;

namespace GratingRuler.Execution;

// 卡只观察平台的运动轨迹。每次布防从本段起始位置和相对时间零开始。
internal sealed class SimulatedEncoderAcquisition(MockMotionSource motion, MockAcquisitionCard card,
    AcquireAction action, Action<string> report)
{
    private const int BatchSize = 1024;
    private readonly MeasurementCapture _capture = action.Capture;
    private readonly double _velocity = action.Profile.Velocity;

    public async Task ExecuteAsync(CancellationToken token)
    {
        AcquisitionConfig config = _capture.Config;
        if (config.Mode == TriggerMode.Time)
        {
            report("定时采样");
            await CollectAsync(config, _capture.FirstLeg, () => HoldAsync(config, token), token);
            _capture.FinishPoint();
        }
        else
        {
            await ScanAsync(config, ScanLeg.Outbound, token);
            int returnStart = _capture.Points.Count;
            var reverse = config with
            {
                StartMm = config.EndMm,
                EndMm = config.StartMm,
                Direction = config.Direction == ScanDirection.Forward ? ScanDirection.Reverse : ScanDirection.Forward
            };
            await ScanAsync(reverse, ScanLeg.Return, token);
            report("返回起点");
            await motion.MoveToAsync(config.StartMm, _velocity, token);
            _capture.FinishRoundTrip(returnStart);
        }
    }

    private async Task ScanAsync(AcquisitionConfig leg, ScanLeg direction, CancellationToken token)
    {
        int sign = (int)leg.Direction;
        double margin = Math.Min(leg.StepMm / 2, 0.1);
        double from = (leg.StartMm - sign * margin) / MockAcquisitionCard.DutScale;
        double to = (leg.EndMm + sign * margin) / MockAcquisitionCard.DutScale;
        await motion.MoveToAsync(from, _velocity, token);
        report($"第 {_capture.Cycle} 次往返 · {direction.Label()} PEG 采集");
        long lastNs = 0;
        double lastMm = from;
        await CollectAsync(leg, direction, () => motion.MoveToAsync(to, _velocity, token, SampleSegment), token);

        void SampleSegment(long elapsedNs, double positionMm)
        {
            // 一段运动可能跨越大量 PEG 点。仅在采集卡内部细分读批，批次不控制平台位置。
            double intervals = Math.Abs(positionMm - lastMm) * MockAcquisitionCard.DutScale / leg.StepMm;
            long batches = Math.Max(1, checked((long)Math.Ceiling(intervals / BatchSize)));
            long startNs = lastNs;
            for (long i = 1; i <= batches && card.State == DaqState.Running; i++)
            {
                token.ThrowIfCancellationRequested();
                double ratio = (double)i / batches;
                lastNs = Math.Max(lastNs + 1, startNs + (long)Math.Round((elapsedNs - startNs) * ratio));
                card.AdvanceTo(lastNs, i == batches ? positionMm : lastMm + (positionMm - lastMm) * ratio);
                Drain();
            }
            lastMm = positionMm;
        }
    }

    private async Task HoldAsync(AcquisitionConfig config, CancellationToken token)
    {
        for (long sampled = 0; sampled < config.SampleCount && card.State == DaqState.Running; sampled += BatchSize)
        {
            token.ThrowIfCancellationRequested();
            long end = Math.Min(sampled + BatchSize, config.SampleCount);
            long elapsedNs = checked((long)Math.Ceiling(end * 1e9 / config.SampleHz));
            card.AdvanceTo(elapsedNs, motion.PositionMm);
            Drain();
        }
        int displayMs = (int)Math.Min(250, config.SampleCount * 1000 / config.SampleHz);
        if (displayMs > 0) await Task.Delay(displayMs, token).ConfigureAwait(false);
    }

    private async Task CollectAsync(AcquisitionConfig config, ScanLeg leg, Func<Task> advance, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long before = _capture.FrameCount;
        card.Open();
        try
        {
            card.AdvanceTo(0, motion.PositionMm);
            card.Configure(config, x => DutOffsetMm(x, leg, _capture.Cycle));
            card.Arm();
            card.Start();
            await advance().ConfigureAwait(false);
            if (card.State == DaqState.Fault) throw new InvalidOperationException(card.LastError);
            if (card.State != DaqState.Completed) throw new InvalidOperationException("行程结束时采集尚未完成。");
        }
        finally
        {
            card.Stop();
            Drain();
            card.Close();
        }
        long actual = _capture.FrameCount - before;
        long expected = config.ExpectedCount();
        if (actual != expected)
            throw new InvalidOperationException($"采集帧数不符，应为 {expected}，实际 {actual}。");
    }

    // 位置相关的周期误差在停顿取均值后仍然可见。各项幅值以 μm 表示，仅用于离线演示。
    private static double DutOffsetMm(double xMm, ScanLeg leg, int cycle)
    {
        double ripple = 0.065 * Math.Sin(Math.Tau * xMm / 36.5)
                      + 0.016 * Math.Sin(Math.Tau * xMm / 7.2);
        double repeatability = 0.014 * Math.Sin(Math.Tau * xMm / 15.7 + cycle * 2.4);
        double reversal = leg switch { ScanLeg.Outbound => 0.032, ScanLeg.Return => -0.032, _ => 0 };
        return (ripple + repeatability + reversal) / 1000;
    }

    private void Drain()
    {
        while (card.PendingCount > 0)
            _capture.AddBatch(card.ReadBatch(BatchSize));
    }
}
