namespace GratingRuler.Models;

// 统一的持久化配置，不保存整机或测试项的运行状态。
public sealed record TestPlan(string Name, string DutType, string DeviceId, string Batch,
    IReadOnlyList<TestItem> Items)
{
    public TestPlan Copy() => this with
    {
        Items = Array.AsReadOnly(Items.Select(item => item with { Fields = new(item.Fields) }).ToArray())
    };
}
