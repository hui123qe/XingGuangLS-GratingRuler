using System.Collections.ObjectModel;
using GratingRuler.Infrastructure;
using GratingRuler.Models;

namespace GratingRuler.ViewModels;

public sealed partial class TestPlanEditor : ObservableObject
{
    private string _planName = "新建测试计划";
    private string _dutType = "一维增量式光栅尺";
    private string _deviceId = "";
    private string _batch = "";
    private string _reference = MeasurementReference.Interferometer;
    private readonly Dictionary<(string Dut, string Task), Dictionary<string, string>> _taskValues = [];
    private (string Dut, string Task)? _fieldsOwner;
    private string _feedback = "填写参数后保存或确认。";
    private TestTask _selectedTask = TestTask.All[0];
    private bool _isLocked;
    private bool _isBusy;
    private bool _executionActive;
    private TestItem? _selectedStep;
    private string _stepName = "测试项 1";
    private int _previewIndex = -1;

    public TestPlanEditor() : this(new TestPlanStore()) { }

    public TestPlanEditor(TestPlanStore store)
    {
        _store = store;
        SaveCommand = new(async _ => await SaveAsync(), _ => CanManageRecords);
        RestoreCommand = new(async _ => await ShowRecordsAsync(), _ => !IsBusy && !ExecutionActive);
        LoadRecordCommand = new(async _ => await LoadRecordAsync(), _ => IsBrowsingPlans && !IsBusy
            && !ExecutionActive && SelectedRecord is not null);
        CancelLoadCommand = new(_ => CloseRecords(), _ => IsBrowsingPlans);
        LockCommand = new(_ => Lock(), _ => CanEdit);
        UnlockCommand = new(_ => { IsLocked = false; Feedback = "测试计划已解除锁定，可继续修改；原有内容已保留。"; }, _ => IsLocked && !IsBusy && !ExecutionActive);
        AddStepCommand = new(_ => StoreStep(false), _ => CanEdit);
        UpdateStepCommand = new(_ => StoreStep(true), _ => CanEdit && SelectedStep is not null);
        LoadStepCommand = new(_ => LoadStep(), _ => CanEdit && SelectedStep is not null);
        DeleteStepCommand = new(_ => { Steps.Remove(SelectedStep!); SelectedStep = Steps.LastOrDefault(); ResetPreview(); }, _ => CanEdit && SelectedStep is not null);
        ToggleStepCommand = new(_ =>
        {
            int index = Steps.IndexOf(SelectedStep!);
            var item = SelectedStep! with { Enabled = !SelectedStep.Enabled };
            Steps[index] = item;
            SelectedStep = item;
            ResetPreview();
        }, _ => CanEdit && SelectedStep is not null);
        MoveUpCommand = new(_ => MoveStep(-1), _ => CanEdit && SelectedStep is not null && Steps.IndexOf(SelectedStep) > 0);
        MoveDownCommand = new(_ => MoveStep(1), _ => CanEdit && SelectedStep is not null && Steps.IndexOf(SelectedStep) < Steps.Count - 1);
        NextPreviewCommand = new(_ => { _previewIndex++; OnPropertyChanged(nameof(PreviewText)); UpdateCommands(); }, _ => !IsBusy && !ExecutionActive && _previewIndex + 1 < Steps.Count);
        ResetPreviewCommand = new(_ => ResetPreview(), _ => !IsBusy && !ExecutionActive && _previewIndex >= 0);
        Steps.CollectionChanged += (_, _) => { UpdateCommands(); OnPropertyChanged(nameof(CanEditPlanType)); };
        RefreshTasks();
    }

    public string[] DutTypes { get; } = ["一维增量式光栅尺", "二维增量式光栅尺", "绝对式光栅尺", "模拟量传感器", "IO 传感器", "激光工具胶（名称待确认）"];
    public IReadOnlyList<string> References => MeasurementReference.Options;
    public ObservableCollection<TestTask> AvailableTasks { get; } = [];
    public ObservableCollection<ParameterField> MotionFields { get; } = [];
    public ObservableCollection<ParameterField> MeasurementFields { get; } = [];
    public ObservableCollection<ParameterField> PoseFields { get; } = [];
    public ObservableCollection<ParameterField> AnalysisFields { get; } = [];
    public ObservableCollection<ParameterField> CalculationFields { get; } = [];
    public bool IsReferenceCalculated => IsSpeed && MeasurementFields.Any(field => field.Key == "referenceMode" && field.Value == "基准位置计算");
    public bool HasPose => PoseFields.Count > 0;
    public bool IsSpeed => SelectedTask.Id == "T05";
    public string MotionTitle => SelectedTask.Id == "T06" ? "平移运动与动态 Rz 轨迹（待定）" : "运动参数";
    private IEnumerable<ParameterField> AllFields => MotionFields.Concat(MeasurementFields).Concat(PoseFields).Concat(AnalysisFields).Concat(CalculationFields);
    public RelayCommand SaveCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand LockCommand { get; }
    public RelayCommand UnlockCommand { get; }
    public ObservableCollection<TestItem> Steps { get; } = [];
    public string StepName { get => _stepName; set => Set(ref _stepName, value); }
    public TestItem? SelectedStep
    {
        get => _selectedStep;
        set { if (Set(ref _selectedStep, value)) UpdateCommands(); }
    }
    public string PreviewText => _previewIndex < 0 ? "流程预览：尚未开始（不发送运动或采集指令）"
        : $"预览 {_previewIndex + 1}/{Steps.Count} · {Steps[_previewIndex].Name} · Rx/Ry/Rz = {Steps[_previewIndex].Pose} ° · 到位 → 稳定 → 按本步参数测试"
          + (_previewIndex == Steps.Count - 1 ? " · 已到末步" : "");
    public RelayCommand AddStepCommand { get; }
    public RelayCommand UpdateStepCommand { get; }
    public RelayCommand LoadStepCommand { get; }
    public RelayCommand DeleteStepCommand { get; }
    public RelayCommand ToggleStepCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }
    public RelayCommand NextPreviewCommand { get; }
    public RelayCommand ResetPreviewCommand { get; }

    public string PlanName { get => _planName; set { if (CanEdit) Set(ref _planName, value); } }
    public TestPlan CreatePlan() => new TestPlan(PlanName, DutType, DeviceId, Batch, Steps.ToArray()).Copy();

    public string DutType
    {
        get => _dutType;
        set { if (CanEditPlanType && Set(ref _dutType, value)) { RefreshTasks(); NotifySummary(); } }
    }
    public string Bench => IsSpeed ? "高速测试台" : "常规测试台";
    public string DeviceId { get => _deviceId; set { if (CanEdit && Set(ref _deviceId, value)) NotifySummary(); } }
    public string Batch { get => _batch; set { if (CanEdit && Set(ref _batch, value)) NotifySummary(); } }
    public string Reference { get => _reference; set { if (CanEdit && Set(ref _reference, value)) NotifySummary(); } }
    public TestTask SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (value is null || !CanEdit || !Set(ref _selectedTask, value)) return;
            RebuildFields();
            OnPropertyChanged(nameof(TaskNote));
            OnPropertyChanged(nameof(ActionSummary));
            OnPropertyChanged(nameof(Bench));
            OnPropertyChanged(nameof(IsSpeed));
            OnPropertyChanged(nameof(MotionTitle));
            NotifySummary();
        }
    }
    public string Feedback { get => _feedback; private set => Set(ref _feedback, value); }
    public bool IsLocked
    {
        get => _isLocked;
        private set { if (Set(ref _isLocked, value)) { UpdateCommands(); OnPropertyChanged(nameof(LockText)); } }
    }
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) UpdateCommands(); }
    }
    public bool ExecutionActive
    {
        get => _executionActive;
        internal set { if (Set(ref _executionActive, value)) UpdateCommands(); }
    }
    public bool CanEditPlanType => CanEdit && Steps.Count == 0;
    public bool CanManageRecords => !IsBusy && !ExecutionActive && !IsBrowsingPlans;
    public bool CanEdit => !IsLocked && CanManageRecords;
    public string LockText => IsLocked ? "已锁定" : "";
    public string DeviceText => string.IsNullOrWhiteSpace(DeviceId) ? "未填写" : DeviceId;
    public string BatchText => string.IsNullOrWhiteSpace(Batch) ? "未填写" : Batch;
    public string ActionSummary => SelectedTask.Id switch
    {
        _ when !References.Contains(Reference) => MeasurementReference.SelectionRequired,
        "T01-S" or "T03" or "T01-D" when !TestItem.SupportsEncoderSimulation(DutType, Reference, SelectedTask.Id)
            => "仅执行计划中的运动和等待，当前被测类型或基准尚未接入采集。",
        "T01-S" => "准备姿态 → 逐点移动 → 稳定 → 定时采样取均值，去程和回程各绘制一条曲线，逐点更新。",
        "T03" => "准备姿态 → 单向逐点移动 → 稳定 → 定时采样取均值，逐点绘制曲线。",
        "T01-D" => "准备姿态 → 首点外侧 → 按被测尺位置触发，每次往返完成后同时更新去程和回程两条曲线。",
        "T04" => "MoveTo（准备姿态） → WaitStable → MoveTo（固定位置） → WaitStable → 等待配置时长（未采集）",
        "T06" => "动作方案待定，暂不允许执行。",
        _ => "MoveTo（准备姿态） → WaitStable → MoveTo（起点） → MoveTo（终点） → MoveTo（起点）；采集未接入"
    };
    public string TaskNote => SelectedTask.Id switch
    {
        "T01-D" => "动态采集须确认触发源、参考锁存和时间对齐方式。",
        "T02" => "仅适用于具有 Z 相输出的设备；需确认通道、有效边沿及位置窗口。",
        "T04" => "到位 → 设置测试状态 → 等待稳定 → 采集；断电对象待确认，状态配置不执行供断电。",
        "T05" => "被测速度、加速度由传感器自身计算输出；匀速段比较速度，加速与减速段分别比较加速度。",
        "T06" => "联动、旋转中心及评价公式待确认，此任务仅供参数设计参考。",
        "T07" => "须分别定义电气边沿和物理边界，并确认硬件锁存能力。",
        _ => "点位范围、基准独立性及评价规则须结合设备配置复核。"
    };

    private void RefreshTasks()
    {
        var previous = SelectedTask.Id;
        var allowed = TestTask.All.Where(task => IsTaskAllowed(DutType, task.Id)).ToArray();
        AvailableTasks.Clear();
        foreach (var task in allowed) AvailableTasks.Add(task);
        SelectedTask = allowed.FirstOrDefault(task => task.Id == previous) ?? allowed[0];
        if (_fieldsOwner != (DutType, SelectedTask.Id)) RebuildFields();
        // 清空选项会让 ComboBox 暂时丢失选中项，即便任务未变也要刷新绑定。
        OnPropertyChanged(nameof(SelectedTask));
    }

    private static bool IsTaskAllowed(string dutType, string taskId) => dutType switch
    {
        "IO 传感器" => taskId == "T07",
        "一维增量式光栅尺" => taskId is "T01-S" or "T01-D" or "T02" or "T03" or "T04" or "T05",
        "二维增量式光栅尺" => taskId is "T01-S" or "T01-D" or "T02" or "T03" or "T04" or "T05" or "T06",
        _ => taskId is "T01-S" or "T01-D" or "T03" or "T04" or "T05"
    };

    private void RebuildFields()
    {
        if (_fieldsOwner is { } owner)
            _taskValues[owner] = AllFields.ToDictionary(field => field.Key, field => field.Value);
        MotionFields.Clear();
        MeasurementFields.Clear();
        PoseFields.Clear();
        AnalysisFields.Clear();
        CalculationFields.Clear();
        MotionFields.Add(new("start", SelectedTask.Category == "Noise" ? "固定位置" : "起始位置", "mm", "0"));
        if (SelectedTask.Category != "Noise")
            MotionFields.Add(new("end", "终止位置", "mm", "100"));
        MotionFields.Add(new("velocity", "运动速度", "mm/s", "10", 0.001));
        MotionFields.Add(new("acceleration", "加速度", "mm/s²", "100", 0.001));
        MotionFields.Add(new("deceleration", "减速度", "mm/s²", "100", 0.001));
        if (SelectedTask.Id != "T03")
            MeasurementFields.Add(new("cycles", "循环次数", "次", "3", 1, true));
        switch (SelectedTask.Category)
        {
            case "Static":
                MeasurementFields.Add(new("spacing", "点位间隔", "mm", "10", 0.001));
                MeasurementFields.Add(new("settle", "稳定时间", "s", "1", 0));
                MeasurementFields.Add(new("sampleRate", "采样频率", "Hz", "10000", 1));
                MeasurementFields.Add(new("samples", "每点样本数", "个", "10", 1, true));
                break;
            case "Edge":
                MeasurementFields.Add(new("sampleRate", SelectedTask.Id == "T07" ? "采集频率" : "采样频率", "Hz", "1000", 1));
                MeasurementFields.Add(new("windowStart", "窗口起点", "mm", "0"));
                MeasurementFields.Add(new("windowEnd", "窗口终点", "mm", "100"));
                break;
            case "Dynamic":
                MeasurementFields.Add(new("triggerSpacing", "触发间隔", "mm", "1", 0.001));
                break;
            default:
                MeasurementFields.Add(new("sampleRate", "采样频率", "Hz", "1000", 1));
                if (SelectedTask.Category == "Noise")
                {
                    MeasurementFields.Add(new("powerState", "测试状态", "", "上电", choices: ["上电", "断电"]));
                    MeasurementFields.Add(new("settle", "稳定时长", "s", "1", 0));
                    MeasurementFields.Add(new("duration", "采集时长", "s", "10", 0.001));
                }
                break;
        }
        PoseFields.Add(new("poseZ", "准备 Z 位置", "mm", "0"));
        PoseFields.Add(new("poseRx", "准备 Rx 角度", "°", "0"));
        PoseFields.Add(new("poseRy", "准备 Ry 角度", "°", "0"));
        PoseFields.Add(new("poseRz", "准备 Rz 角度", "°", "0"));
        PoseFields.Add(new("poseSettle", "姿态稳定时长", "s", "1", 0));
        if (SelectedTask.Id == "T06")
        {
            MotionFields.Add(new("rzStart", "Rz 起始角度", "°", "0"));
            MotionFields.Add(new("rzEnd", "Rz 终止角度", "°", "1"));
            MotionFields.Add(new("rzVelocity", "Rz 角速度", "°/s", "1", 0.001));
            MotionFields.Add(new("rzAcceleration", "Rz 角加速度", "°/s²", "1", 0.001));
            MotionFields.Add(new("rzDeceleration", "Rz 角减速度", "°/s²", "1", 0.001));
        }
        if (IsSpeed)
        {
            MeasurementFields.Add(new("measurementAxis", "测量轴", "", "X", choices: DutType == "二维增量式光栅尺" ? ["X", "Y"] : ["X"]));
            var referenceMode = new ParameterField("referenceMode", "基准数据来源", "", "基准直接输出", choices: ["基准直接输出", "基准位置计算"]);
            referenceMode.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ParameterField.Value)) OnPropertyChanged(nameof(IsReferenceCalculated));
            };
            MeasurementFields.Add(referenceMode);
            AnalysisFields.Add(new("timeOffset", "被测时间修正", "ms", "0"));
            AnalysisFields.Add(new("trimDuration", "过渡剔除时长", "s", "0", 0));
            AnalysisFields.Add(new("velocityLimit", "速度误差限值", "mm/s", "", 0));
            AnalysisFields.Add(new("accelerationLimit", "加速段误差限值", "mm/s²", "", 0));
            AnalysisFields.Add(new("decelerationLimit", "减速段误差限值", "mm/s²", "", 0));
            CalculationFields.Add(new("differenceWindow", "差分窗口点数", "点", "3", 3, true));
            CalculationFields.Add(new("filterWindow", "平滑窗口点数", "点", "1", 1, true));
        }
        _fieldsOwner = (DutType, SelectedTask.Id);
        if (_taskValues.TryGetValue(_fieldsOwner.Value, out var values))
            foreach (var field in AllFields)
                if (values.TryGetValue(field.Key, out var value)) field.Value = value;
        OnPropertyChanged(nameof(HasPose));
        OnPropertyChanged(nameof(IsReferenceCalculated));
    }

    private bool Validate()
    {
        if (!References.Contains(Reference)) { Feedback = MeasurementReference.SelectionRequired; return false; }
        var fields = AllFields.ToArray();
        var valid = true;
        foreach (var field in fields.Where(field => IsReferenceCalculated || !CalculationFields.Contains(field)))
            valid &= field.Validate();
        if (!valid) { Feedback = "参数格式有误，请检查标红项。"; return false; }
        var start = fields.First(field => field.Key == "start").Number;
        var end = fields.FirstOrDefault(field => field.Key == "end")?.Number;
        if (end == start) { Feedback = "起始位置和终止位置不能相同。"; return false; }
        var spacing = fields.FirstOrDefault(field => field.Key == "spacing")?.Number;
        if (end.HasValue && spacing.HasValue && spacing > Math.Abs(end.Value - start))
        { Feedback = "点位间隔不能大于测试行程。"; return false; }
        var windowStart = fields.FirstOrDefault(field => field.Key == "windowStart")?.Number;
        var windowEnd = fields.FirstOrDefault(field => field.Key == "windowEnd")?.Number;
        if (windowStart.HasValue && windowEnd <= windowStart)
        { Feedback = "窗口终点必须大于窗口起点。"; return false; }
        var triggerSpacing = fields.FirstOrDefault(field => field.Key == "triggerSpacing")?.Number;
        if (end.HasValue && triggerSpacing > Math.Abs(end.Value - start))
        { Feedback = "触发间隔不能大于测试行程。"; return false; }
        if (IsReferenceCalculated && CalculationFields.Any(field => field.Number % 2 == 0))
        { Feedback = "差分和平滑窗口点数必须为奇数；平滑窗口为 1 时不滤波。"; return false; }
        return true;
    }

    private void Lock()
    {
        if (string.IsNullOrWhiteSpace(PlanName) || string.IsNullOrWhiteSpace(DeviceId)) { Feedback = "请填写计划名称和设备编号。"; return; }
        if (Steps.Count == 0) { Feedback = "请先添加测试项。"; return; }
        foreach (var item in Steps)
        {
            if (ItemError(item, DutType, Steps[0].TaskId == "T05") is { } error)
            { SelectedStep = item; Feedback = $"{item.Name}：{error}"; return; }
        }
        IsLocked = true;
        Feedback = "测试计划已确定；可保存或到工作台启动。";
    }

    private static string? ItemError(TestItem item, string dut, bool speedBench)
    {
        if (!MeasurementReference.Options.Contains(item.Reference)) return MeasurementReference.SelectionRequired;
        if (string.IsNullOrWhiteSpace(item.Name) || !IsTaskAllowed(dut, item.TaskId)
            || item.TaskId == "T06" || (item.TaskId == "T05") != speedBench)
            return "测试项名称、类型或测试台配置无效。";
        var editor = new TestPlanEditor();
        editor.ApplyFields(dut, "", "", item.Reference, item.TaskId, item.Fields);
        if (editor.AllFields.Any(field => !item.Fields.ContainsKey(field.Key))) return "测试项缺少参数。";
        return editor.Validate() ? null : editor.Feedback;
    }

    private void StoreStep(bool replace)
    {
        TryAcceptStep(this, replace);
    }

    public TestPlanEditor CreateStepEditor(bool edit)
    {
        var editor = new TestPlanEditor();
        var source = SelectedStep;
        if (source is not null)
            editor.ApplyFields(DutType, DeviceId, Batch, source.Reference, source.TaskId, source.Fields);
        else
            editor.ApplyFields(DutType, DeviceId, Batch, Reference, SelectedTask.Id,
                AllFields.ToDictionary(field => field.Key, field => field.Value));
        editor.StepName = edit && source is not null ? source.Name : $"测试项 {Steps.Count + 1}";
        editor.Feedback = "配置本步骤的姿态、运动及采集参数，确认后显示为流程节点。";
        return editor;
    }

    public bool TryAcceptStep(TestPlanEditor editor, bool replace)
    {
        if (!CanEdit || (replace && SelectedStep is null)) return false;
        if (string.IsNullOrWhiteSpace(editor.StepName)) { editor.Feedback = "请填写步骤名称。"; return false; }
        if (editor.DutType != DutType) { editor.Feedback = "测试项的被测类型必须与计划一致。"; return false; }
        if (!editor.Validate()) return false;
        if (editor.SelectedTask.Id == "T06") { editor.Feedback = "动态 Rz 方案待定，暂不能加入流程。"; return false; }
        if (Steps.Any(step => step != (replace ? SelectedStep : null) &&
            ((step.TaskId == "T05") != editor.IsSpeed)))
        { editor.Feedback = "同一计划不能混用常规测试台和高速测试台。"; return false; }
        var step = new TestItem(editor.StepName.Trim(), editor.Reference, editor.SelectedTask.Id,
            editor.AllFields.ToDictionary(field => field.Key, field => field.Value)) { Enabled = !replace || SelectedStep!.Enabled };
        var index = SelectedStep is null ? Steps.Count - 1 : Steps.IndexOf(SelectedStep);
        if (replace) Steps[index] = step;
        else Steps.Insert(index + 1, step);
        SelectedStep = step;
        ResetPreview();
        Feedback = replace ? "已更新所选步骤。" : "已插入步骤；后续修改表单不会影响已保存步骤。";
        if (!replace) StepName = $"测试项 {Steps.Count + 1}";
        ApplyFields(DutType, DeviceId, Batch, step.Reference, step.TaskId, step.Fields);
        return true;
    }

    private void LoadStep()
    {
        var step = SelectedStep!;
        ApplyFields(DutType, DeviceId, Batch, step.Reference, step.TaskId, step.Fields);
        StepName = step.Name;
        Feedback = "已载入所选步骤，修改后点击“更新所选步骤”。";
    }

    private void ApplyFields(string dut, string device, string batch, string reference, string taskId, Dictionary<string, string> fields)
    {
        DutType = dut;
        DeviceId = device;
        Batch = batch;
        Reference = reference;
        SelectedTask = AvailableTasks.First(task => task.Id == taskId);
        _taskValues.Remove((DutType, SelectedTask.Id));
        _fieldsOwner = null;
        RebuildFields();
        foreach (var field in AllFields)
            if (fields.TryGetValue(field.Key, out var value)) field.Value = value ?? "";
    }

    private void MoveStep(int direction)
    {
        var index = Steps.IndexOf(SelectedStep!);
        Steps.Move(index, index + direction);
        ResetPreview();
    }

    private void ResetPreview()
    {
        _previewIndex = -1;
        OnPropertyChanged(nameof(PreviewText));
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanManageRecords));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanEditPlanType));
        SaveCommand.RaiseCanExecuteChanged();
        RestoreCommand.RaiseCanExecuteChanged();
        LoadRecordCommand.RaiseCanExecuteChanged();
        CancelLoadCommand.RaiseCanExecuteChanged();
        LockCommand.RaiseCanExecuteChanged();
        UnlockCommand.RaiseCanExecuteChanged();
        AddStepCommand.RaiseCanExecuteChanged();
        UpdateStepCommand.RaiseCanExecuteChanged();
        LoadStepCommand.RaiseCanExecuteChanged();
        DeleteStepCommand.RaiseCanExecuteChanged();
        ToggleStepCommand.RaiseCanExecuteChanged();
        MoveUpCommand.RaiseCanExecuteChanged();
        MoveDownCommand.RaiseCanExecuteChanged();
        NextPreviewCommand.RaiseCanExecuteChanged();
        ResetPreviewCommand.RaiseCanExecuteChanged();
    }
    private void NotifySummary()
    {
        OnPropertyChanged(nameof(ActionSummary));
        OnPropertyChanged(nameof(DeviceText));
        OnPropertyChanged(nameof(BatchText));
    }

}
