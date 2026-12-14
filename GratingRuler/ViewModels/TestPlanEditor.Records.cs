using System.IO;
using System.Text.Json;
using GratingRuler.Infrastructure;
using GratingRuler.Models;

namespace GratingRuler.ViewModels;

public sealed partial class TestPlanEditor
{
    private readonly TestPlanStore _store;
    private IReadOnlyList<TestPlanRecord> _records = [];
    private TestPlanRecord? _selectedRecord;
    private bool _isBrowsingPlans;
    private string _recordSearch = "", _recordMessage = "";

    public RelayCommand LoadRecordCommand { get; }
    public RelayCommand CancelLoadCommand { get; }
    public string RecordDirectory => _store.DirectoryPath;
    public string RecordMessage { get => _recordMessage; private set => Set(ref _recordMessage, value); }
    public bool IsBrowsingPlans
    {
        get => _isBrowsingPlans;
        private set { if (Set(ref _isBrowsingPlans, value)) UpdateCommands(); }
    }
    public TestPlanRecord? SelectedRecord
    {
        get => _selectedRecord;
        set { if (Set(ref _selectedRecord, value)) LoadRecordCommand.RaiseCanExecuteChanged(); }
    }
    public string RecordSearch
    {
        get => _recordSearch;
        set { if (Set(ref _recordSearch, value)) FilterRecords(); }
    }
    public IReadOnlyList<TestPlanRecord> VisibleRecords { get; private set; } = [];

    private void FilterRecords()
    {
        string term = RecordSearch.Trim();
        bool Match(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        VisibleRecords = term.Length == 0 ? _records : _records.Where(record =>
            Match(record.Name) || Match(record.DeviceId) || Match(record.Batch)).ToArray();
        if (SelectedRecord is not null && !VisibleRecords.Contains(SelectedRecord)) SelectedRecord = null;
        OnPropertyChanged(nameof(VisibleRecords));
    }

    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(PlanName)) { Feedback = "请填写计划名称。"; return; }
        IsBusy = true;
        try
        {
            var record = await _store.SaveAsync(CreatePlan());
            Feedback = $"已保存“{record.Name}” · {record.LocalTime:yyyy-MM-dd HH:mm:ss.fff}。点击“加载”可查看记录。";
        }
        catch (Exception error) when (IsRecordError(error)) { Feedback = $"保存失败：{error.Message}"; }
        finally { IsBusy = false; }
    }

    private async Task ShowRecordsAsync()
    {
        IsBusy = true;
        IsBrowsingPlans = true;
        SelectedRecord = null;
        RecordMessage = "正在读取配置记录…";
        try
        {
            var (records, unreadable) = await _store.ListAsync();
            if (!IsBrowsingPlans) return;
            _records = records;
            RecordMessage = unreadable == 0 ? "" : $"有 {unreadable} 个文件无法读取，已跳过。";
        }
        catch (Exception error) when (IsRecordError(error))
        {
            _records = [];
            RecordMessage = $"无法读取配置目录：{error.Message}";
        }
        finally
        {
            FilterRecords();
            IsBusy = false;
        }
    }

    private async Task LoadRecordAsync()
    {
        if (SelectedRecord is not { } record) return;
        IsBusy = true;
        RecordMessage = "正在加载测试计划…";
        try
        {
            var plan = await _store.LoadAsync(record);
            // 读取期间允许关闭弹窗，迟到的结果不能覆盖正在编辑的计划。
            if (!IsBrowsingPlans) return;
            if (!DutTypes.Contains(plan.DutType))
            {
                RecordMessage = "记录中的被测类型无效，当前计划已保留。";
                return;
            }
            foreach (var item in plan.Items)
            {
                if (ItemError(item, plan.DutType, plan.Items[0].TaskId == "T05") is not { } error) continue;
                RecordMessage = $"“{item.Name}”加载失败。{error} 当前计划已保留。";
                return;
            }
            if (ExecutionActive) { RecordMessage = "设备正在执行操作，当前计划已保留。"; return; }

            // 文件读取和校验全部通过后，才在界面线程替换计划。
            CloseRecords();
            IsBusy = false;
            ApplyPlan(plan);
            Feedback = $"已加载“{plan.Name}” · {record.LocalTime:yyyy-MM-dd HH:mm:ss.fff}，共 {Steps.Count} 个测试项。";
        }
        catch (FileNotFoundException) { RecordMessage = "所选记录已不存在，请刷新列表。"; }
        catch (Exception error) when (IsRecordError(error)) { RecordMessage = $"加载失败：{error.Message}"; }
        finally { IsBusy = false; }
    }

    private void ApplyPlan(TestPlan plan)
    {
        IsLocked = false;
        ResetPreview();
        Steps.Clear();
        _taskValues.Clear();
        _fieldsOwner = null;
        PlanName = plan.Name;
        DutType = plan.DutType;
        DeviceId = plan.DeviceId;
        Batch = plan.Batch;
        if (plan.Items.FirstOrDefault() is { } first)
            ApplyFields(DutType, DeviceId, Batch, first.Reference, first.TaskId, first.Fields);
        else
            ApplyFields(DutType, DeviceId, Batch, MeasurementReference.Interferometer, AvailableTasks[0].Id, []);
        foreach (var item in plan.Items) Steps.Add(item);
        SelectedStep = Steps.FirstOrDefault();
        StepName = $"测试项 {Steps.Count + 1}";
    }

    private void CloseRecords()
    {
        IsBrowsingPlans = false;
        SelectedRecord = null;
        _records = [];
        if (RecordSearch.Length == 0) FilterRecords();
        else RecordSearch = "";
    }

    private static bool IsRecordError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException;
}
