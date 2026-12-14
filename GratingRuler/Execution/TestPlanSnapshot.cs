using System.Globalization;
using EncoderDaq;
using GratingRuler.Models;

namespace GratingRuler.Execution;

public enum ExecutionMode { Simulation, AcsMotion }

public sealed record MotionProfile(double Velocity, double Acceleration, double Deceleration);
public sealed record AxisSetup(string Name, int Number, bool PreparePose, MotionProfile Profile, double Tolerance);
public sealed record ExecutionSettings(string ScanAxis, TimeSpan MotionTimeout, IReadOnlyList<AxisSetup> Axes);

// 启动时从编辑模型生成快照，执行期间不再读取表单。
public sealed record TestItemSnapshot(string Name, string TaskId, string TaskName, string ScanAxis,
    double Start, double End, MotionProfile Profile, int Cycles, double Spacing,
    TimeSpan Settle, TimeSpan Duration, IReadOnlyDictionary<string, double> Pose, TimeSpan PoseSettle,
    string Reference, IReadOnlyDictionary<string, string> Fields)
{
    public bool IsStatic => TaskId is "T01-S" or "T03";
    public AcquisitionConfig? EncoderConfig { get; init; }

    public bool Enabled { get; init; } = true;

    public IEnumerable<double> Points(bool reverse)
    {
        double length = Math.Abs(End - Start);
        int intervals = checked((int)Math.Ceiling(length / Spacing));
        for (int offset = 0; offset <= intervals; offset++)
        {
            int index = reverse ? intervals - offset : offset;
            yield return index == intervals ? End : Start + Math.Sign(End - Start) * index * Spacing;
        }
    }
}

public sealed record TestPlanSnapshot(string Name, string DutType, string DeviceId, string Batch,
    IReadOnlyList<TestItemSnapshot> Items, ExecutionSettings Settings)
{
    public IEnumerable<string> RequiredAxisNames => Items.Where(step => step.Enabled).Select(step => step.ScanAxis)
        .Concat(Settings.Axes.Where(axis => axis.PreparePose).Select(axis => axis.Name)).Distinct();

    public static TestPlanSnapshot Create(TestPlan source, ExecutionSettings settings)
    {
        TestPlan copy = source.Copy();
        TestItem[] snapshots = copy.Items.ToArray();
        if (snapshots.Length == 0 || !snapshots.Any(item => item.Enabled)) throw new InvalidOperationException("请在编辑流程中至少启用一个测试项。");
        if (string.IsNullOrWhiteSpace(copy.Name)) throw new InvalidOperationException("请填写计划名称。");
        if (string.IsNullOrWhiteSpace(copy.DeviceId)) throw new InvalidOperationException("请填写设备编号。");
        if (snapshots.Any(step => (step.TaskId == "T05") != (snapshots[0].TaskId == "T05")))
            throw new InvalidOperationException("同一计划不能混用常规测试台和高速测试台。");
        settings = settings with { Axes = Array.AsReadOnly(settings.Axes.ToArray()) };
        if (settings.ScanAxis is not ("X" or "Y")) throw new ArgumentException("请选择 X 或 Y 作为测试轴。");
        if (settings.MotionTimeout <= TimeSpan.Zero) throw new ArgumentException("运动超时必须大于零。");

        List<TestItemSnapshot> steps = [];
        foreach (TestItem step in snapshots)
        {
            if (string.IsNullOrWhiteSpace(step.Name)) throw new InvalidOperationException("测试项名称不能为空。");
            if (!MeasurementReference.Options.Contains(step.Reference))
                throw new InvalidOperationException($"{step.Name}：{MeasurementReference.SelectionRequired}");
            if (step.TaskId is not ("T01-S" or "T01-D" or "T02" or "T03" or "T04" or "T05" or "T07"))
                throw new NotSupportedException($"{step.Name}：任务 {step.TaskId} 尚不支持执行。");
            double start = Number(step, "start");
            double end = step.TaskId == "T04" ? start : Number(step, "end");
            if (step.TaskId != "T04" && start == end) throw Invalid(step, "起止位置不能相同");
            MotionProfile profile = new(Positive(step, "velocity"), Positive(step, "acceleration"), Positive(step, "deceleration"));
            int cycles = step.TaskId == "T03" ? 1 : Integer(step, "cycles");
            double spacing = step.TaskId is "T01-S" or "T03" ? Positive(step, "spacing") : 1;
            if (step.TaskId is "T01-S" or "T03")
            {
                double intervals = Math.Ceiling(Math.Abs(end - start) / spacing);
                if (spacing > Math.Abs(end - start) || !double.IsFinite(intervals) || intervals >= int.MaxValue)
                    throw Invalid(step, "点位间隔或点位数量无效");
            }
            Dictionary<string, double> pose = new()
            {
                ["Z"] = Number(step, "poseZ"), ["Rx"] = Number(step, "poseRx"),
                ["Ry"] = Number(step, "poseRy"), ["Rz"] = Number(step, "poseRz")
            };
            string scanAxis = step.TaskId == "T05" ? step.Fields.GetValueOrDefault("measurementAxis", "X") : settings.ScanAxis;
            if (scanAxis is not ("X" or "Y")) throw Invalid(step, "测量轴无效");
            TimeSpan settle = step.TaskId is "T01-S" or "T03" or "T04" ? Seconds(step, "settle") : TimeSpan.Zero;
            TimeSpan duration = step.TaskId == "T04" ? Seconds(step, "duration") : TimeSpan.Zero;
            steps.Add(new(step.Name, step.TaskId, step.TaskName, scanAxis, start, end, profile,
                cycles, spacing, settle, duration, new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(pose), Seconds(step, "poseSettle"),
                step.Reference, new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(step.Fields)))
            {
                Enabled = step.Enabled,
                EncoderConfig = CreateEncoderConfig(copy.DutType, step, start, end)
            });
        }
        return new(copy.Name, copy.DutType, copy.DeviceId, copy.Batch, steps.AsReadOnly(), settings);
    }

    public TestPlanSnapshot Copy() => this with
    {
        Items = Array.AsReadOnly(Items.Select(item => item with
        {
            Pose = new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(new Dictionary<string, double>(item.Pose)),
            Fields = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(item.Fields))
        }).ToArray()),
        Settings = Settings with { Axes = Array.AsReadOnly(Settings.Axes.ToArray()) }
    };

    public void ValidateAxes()
    {
        AxisSetup[] required = RequiredAxisNames.Select(name => Settings.Axes.SingleOrDefault(axis => axis.Name == name)
            ?? throw new InvalidOperationException($"缺少 {name} 轴配置。")).ToArray();
        if (required.Any(axis => axis.Number < 0)) throw new InvalidOperationException("请填写所有参与运动轴的 ACS 轴号。");
        if (required.Select(axis => axis.Number).Distinct().Count() != required.Length)
            throw new InvalidOperationException("参与运动的逻辑轴不能配置成同一个 ACS 轴号。");
    }

    private static AcquisitionConfig? CreateEncoderConfig(string dut, TestItem step, double start, double end)
    {
        if (!step.Enabled || !TestItem.SupportsEncoderSimulation(dut, step.Reference, step.TaskId)) return null;

        AcquisitionConfig config;
        if (step.TaskId is "T01-S" or "T03")
        {
            config = new(TriggerMode.Time,
                SampleHz: Positive(step, "sampleRate"), SampleCount: Integer(step, "samples"));
        }
        else
        {
            double interval = Positive(step, "triggerSpacing");
            if (interval > Math.Abs(end - start)) throw Invalid(step, "触发间隔不能大于测试行程");
            config = new(TriggerMode.Position, start, end, interval,
                start < end ? ScanDirection.Forward : ScanDirection.Reverse);
        }
        config.ExpectedCount();
        return config;
    }

    private static double Number(TestItem step, string key)
    {
        if (!step.Fields.TryGetValue(key, out string? text)
            || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw Invalid(step, $"参数 {key} 无效");
        return value;
    }

    private static double Positive(TestItem step, string key)
    {
        double value = Number(step, key);
        return value > 0 ? value : throw Invalid(step, $"参数 {key} 必须大于零");
    }

    private static int Integer(TestItem step, string key)
    {
        double value = Positive(step, key);
        return value <= int.MaxValue && value == Math.Truncate(value) ? (int)value : throw Invalid(step, $"参数 {key} 必须为正整数");
    }

    private static TimeSpan Seconds(TestItem step, string key)
    {
        double value = Number(step, key);
        // Task.Delay 使用的单次时长范围；不允许无效草稿转为负数或溢出。
        if (value < 0 || value > (uint.MaxValue - 1) / 1000d) throw Invalid(step, $"参数 {key} 时长无效");
        return TimeSpan.FromSeconds(value);
    }

    private static InvalidOperationException Invalid(TestItem step, string message) => new($"{step.Name}：{message}。");
}
