using System.IO;
using System.Text.Json;
using GratingRuler.Models;

namespace GratingRuler.Infrastructure;

public sealed record TestPlanRecord(string FileName, DateTimeOffset SavedAt, string Name, string DeviceId,
    string Batch, string DutType, int ItemCount)
{
    public DateTime LocalTime => SavedAt.LocalDateTime;
}

// 每次保存生成独立文件。列表从目录重建，不依赖进程内缓存或额外的索引文件。
public sealed class TestPlanStore
{
    public string DirectoryPath { get; }

    public TestPlanStore(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GratingRuler", "TestPlans"));
    }

    public async Task<TestPlanRecord> SaveAsync(TestPlan plan)
    {
        var now = DateTimeOffset.Now;
        string json = TestPlanSerializer.Serialize(plan, now);
        var invalid = Path.GetInvalidFileNameChars();
        string name = string.Concat(plan.Name.Trim().Take(48).Select(c => invalid.Contains(c) ? '_' : c));
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string fileName = $"{now:yyyyMMdd_HHmmss_fff}_{name}_{suffix}.json";
        string path = Path.Combine(DirectoryPath, fileName);

        Directory.CreateDirectory(DirectoryPath);
        string temporary = Path.Combine(DirectoryPath, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(temporary, json).ConfigureAwait(false);
            File.Move(temporary, path);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
        return Summary(fileName, now, plan);
    }

    public Task<(IReadOnlyList<TestPlanRecord> Records, int Unreadable)> ListAsync() =>
        Task.Run<(IReadOnlyList<TestPlanRecord>, int)>(() =>
        {
            Directory.CreateDirectory(DirectoryPath);
            List<TestPlanRecord> records = [];
            int unreadable = 0;
            foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
            {
                try
                {
                    var document = TestPlanSerializer.ReadDocument(File.ReadAllText(path));
                    records.Add(Summary(Path.GetFileName(path), document.SavedAt, document.Plan));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    unreadable++;
                }
            }
            return (records.OrderByDescending(record => record.SavedAt).ThenBy(record => record.FileName).ToArray(), unreadable);
        });

    public async Task<TestPlan> LoadAsync(TestPlanRecord record)
    {
        if (Path.GetFileName(record.FileName) != record.FileName ||
            !record.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new IOException("配置记录文件名无效。");
        string path = Path.Combine(DirectoryPath, record.FileName);
        var document = TestPlanSerializer.ReadDocument(await File.ReadAllTextAsync(path).ConfigureAwait(false));
        if (Summary(record.FileName, document.SavedAt, document.Plan) != record)
            throw new IOException("所选记录已变更，请刷新后重新选择。");
        return document.Plan;
    }

    private static TestPlanRecord Summary(string fileName, DateTimeOffset savedAt, TestPlan plan) =>
        new(fileName, savedAt, plan.Name, plan.DeviceId, plan.Batch, plan.DutType, plan.Items.Count);
}
