using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace GratingRuler.Models;

public static class TestPlanSerializer
{
    private const int CurrentVersion = 4;
    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
    internal sealed record PlanDocument(int Version, DateTimeOffset SavedAt, TestPlan Plan);

    public static string Serialize(TestPlan plan) => Serialize(plan, DateTimeOffset.Now);

    internal static string Serialize(TestPlan plan, DateTimeOffset savedAt)
    {
        Validate(plan);
        return JsonSerializer.Serialize(new PlanDocument(CurrentVersion, savedAt, plan), FileOptions);
    }

    public static TestPlan Deserialize(string json) => ReadDocument(json).Plan;

    internal static PlanDocument ReadDocument(string json)
    {
        var document = JsonSerializer.Deserialize<PlanDocument>(json) ?? throw new JsonException("测试计划为空。");
        if (document.Version != CurrentVersion)
            throw new JsonException($"仅支持版本 {CurrentVersion} 的测试计划。");
        Validate(document.Plan);
        if (document.SavedAt == default) throw new JsonException("缺少保存时间。");
        return document;
    }

    private static void Validate(TestPlan plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.Name) || plan.DutType is null || plan.DeviceId is null
            || plan.Batch is null || plan.Items is null || plan.Items.Any(item => item is null
                || string.IsNullOrWhiteSpace(item.Name) || item.TaskId is null || item.Fields is null
                || item.Fields.Values.Any(value => value is null)))
            throw new JsonException("测试计划格式无效。");
        foreach (var item in plan.Items)
            if (!MeasurementReference.Options.Contains(item.Reference))
                throw new JsonException($"{item.Name}：{MeasurementReference.SelectionRequired}");
    }
}
