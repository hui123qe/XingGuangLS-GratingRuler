using System.Text.Json.Serialization;

namespace GratingRuler.Models;

// 选项文字也是测试计划中保存的基准名称。
public static class MeasurementReference
{
    public const string Interferometer = "激光干涉仪";
    public const string Ruler = "基准尺";
    public const string SelectionRequired = "请选择基准尺或激光干涉仪作为测量基准。";
    public static IReadOnlyList<string> Options { get; } = Array.AsReadOnly(new[] { Interferometer, Ruler });
}

// 每步保存独立参数快照；编辑表单不会改变已加入的步骤。
public sealed record TestItem(string Name, string Reference, string TaskId, Dictionary<string, string> Fields)
{
    public bool Enabled { get; init; } = true;
    public static bool SupportsEncoderSimulation(string dut, string reference, string taskId) =>
        dut is "一维增量式光栅尺" or "二维增量式光栅尺" or "绝对式光栅尺"
        && MeasurementReference.Options.Contains(reference)
        && taskId is "T01-S" or "T03" or "T01-D";
    [JsonIgnore] public string EnabledText => Enabled ? "已启用" : "已禁用";
    [JsonIgnore] public string TaskName => TestTask.All.First(task => task.Id == TaskId).DisplayName;
    [JsonIgnore] public string Pose => $"{Value("poseRx")} / {Value("poseRy")} / {Value("poseRz")}";
    [JsonIgnore] public string Range => $"{Value("start")} → {Value("end", "固定位置")}";
    [JsonIgnore] public string Cycles => Value("cycles", "1");
    private string Value(string key, string fallback = "0") => Fields.GetValueOrDefault(key, fallback);
}
