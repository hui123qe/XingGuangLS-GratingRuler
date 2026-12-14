using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GratingRuler.Infrastructure;
using GratingRuler.Models;
using GratingRuler.ViewModels;
using GratingRuler.Views.Pages;

internal static partial class Program
{
    private static async Task RunPlanRecordChecksAsync()
    {
        var folder = Directory.CreateTempSubdirectory("GratingRuler-PlanChecks-");
        ExecutionViewModel? workbench = null;
        try
        {
            var store = new TestPlanStore(folder.FullName);
            var editor = new TestPlanEditor(store)
            {
                PlanName = "往返精度 / X 轴",
                DeviceId = "LS-001",
                Batch = "A01"
            };
            editor.Steps.Add(Step("T01-S") with { Reference = "基准尺", Name = "静态点测" });
            editor.Steps.Add(Step("T01-D") with { Enabled = false, Name = "动态往返" });
            await Execute(editor, editor.RestoreCommand);
            Check(editor.IsBrowsingPlans && editor.VisibleRecords.Count == 0 &&
                !editor.LoadRecordCommand.CanExecute(null), "空目录显示空列表，不能加载空记录");
            editor.CancelLoadCommand.Execute(null);
            await Execute(editor, editor.SaveCommand);
            Check(folder.GetFiles("*.json").Length == 1 && editor.Feedback.Contains("已保存"), "保存生成独立 JSON 配置文件");

            editor.Batch = "A02";
            editor.Steps[0].Fields["end"] = "25";
            editor.SelectedStep = editor.Steps[1];
            editor.MoveUpCommand.Execute(null);
            await Execute(editor, editor.SaveCommand);
            editor.DeviceId = "LS-002";
            editor.PlanName = "单向位置误差";
            editor.Batch = "B01";
            editor.Steps.Clear();
            editor.Steps.Add(Step("T03"));
            await Execute(editor, editor.SaveCommand);
            Check(folder.GetFiles().Length == 3, "同名记录追加保存，不覆盖历史文件或残留临时文件");

            // 新实例从文件目录重建列表，覆盖选中、取消、按批次查找和恢复。
            var reopened = new TestPlanEditor(new TestPlanStore(folder.FullName))
            {
                DeviceId = "current",
                PlanName = "尚未保存的计划"
            };
            reopened.Steps.Add(Step("T03"));
            workbench = new ExecutionViewModel(reopened, new() { IsSimulation = true, Address = "", Port = 0 });
            var view = new ParametersView
            {
                DataContext = reopened,
                Background = (Brush)Application.Current.FindResource("WorkspaceBrush"),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 14
            };
            view.Measure(new Size(980, 550));
            view.Arrange(new Rect(0, 0, 980, 550));
            view.UpdateLayout();
            var open = FindControl<Button>(view, button => button.Content as string == "加载")
                ?? throw new Exception("缺少加载按钮");
            Check(open.IsEnabled && FindControl<DataGrid>(view) is null, "主界面不再包含记录表格");
            var dialog = await OpenRecordsAsync(reopened);
            view.UpdateLayout();
            var recordsView = (FrameworkElement)dialog.Content;
            recordsView.Measure(new Size(920, 490));
            recordsView.Arrange(new Rect(0, 0, 920, 490));
            recordsView.UpdateLayout();
            Check(!open.IsEnabled && open.ActualWidth > 0 && ((TextBox)view.FindName("PlanNameInput")).ActualWidth > 0,
                "记录弹窗打开时计划编辑区保留，不重复打开弹窗");
            var table = FindControl<DataGrid>(recordsView) ?? throw new Exception("缺少配置表格");
            Check(recordsView.Visibility == Visibility.Visible && table.Items.Count == 3 &&
                reopened.VisibleRecords.Select(record => record.Batch).SequenceEqual(["B01", "A02", "A01"]),
                "重启后记录按保存时间倒序显示");
            table.SelectedItem = reopened.VisibleRecords[2];
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(reopened.SelectedRecord?.Batch == "A01" && reopened.PlanName == "尚未保存的计划" &&
                FindButton(recordsView, reopened.LoadRecordCommand).IsEnabled, "只选中记录不替换当前编辑内容");
            RenderRecords(recordsView);
            reopened.CancelLoadCommand.Execute(null);
            Check(!Application.Current.Windows.Cast<Window>().Contains(dialog) && !reopened.IsBrowsingPlans &&
                reopened.DeviceId == "current" && reopened.Steps[0].TaskId == "T03", "取消加载关闭弹窗并保留原计划");

            dialog = await OpenRecordsAsync(reopened);
            reopened.RecordSearch = "A01";
            dialog.Close();
            Check(reopened.CanEdit && open.IsEnabled && reopened.RecordSearch == "" && reopened.DeviceId == "current",
                "标题栏关闭恢复主页面编辑和再次加载能力");

            dialog = await OpenRecordsAsync(reopened);
            reopened.SelectedRecord = reopened.VisibleRecords[0];
            void CloseDuringLoad(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(reopened.IsBusy) && reopened.IsBusy) dialog.Close();
            }
            reopened.PropertyChanged += CloseDuringLoad;
            await Execute(reopened, reopened.LoadRecordCommand);
            reopened.PropertyChanged -= CloseDuringLoad;
            Check(reopened.CanEdit && reopened.DeviceId == "current" && reopened.PlanName == "尚未保存的计划",
                "加载期间关闭弹窗，异步读取完成后不覆盖当前计划");

            dialog = await OpenRecordsAsync(reopened);
            reopened.RecordSearch = "ls-001";
            Check(reopened.VisibleRecords.Count == 2, "按设备编号筛选同名记录");
            reopened.SelectedRecord = reopened.VisibleRecords[0];
            reopened.RecordSearch = "A01";
            Check(reopened.VisibleRecords.Count == 1 && reopened.SelectedRecord is null
                && !reopened.LoadRecordCommand.CanExecute(null), "筛选后不得加载隐藏的记录");
            reopened.SelectedRecord = reopened.VisibleRecords.Single();
            await Execute(reopened, reopened.LoadRecordCommand);
            Check(!Application.Current.Windows.Cast<Window>().Contains(dialog) &&
                !reopened.IsBrowsingPlans && !reopened.IsLocked && reopened.Batch == "A01" &&
                reopened.DeviceId == "LS-001" && reopened.PlanName == "往返精度 / X 轴" && reopened.Steps.Count == 2 &&
                reopened.Steps[0].Fields["end"] == "10" && reopened.Steps[0].Reference == "基准尺" &&
                reopened.Steps[1].Reference == "激光干涉仪" && !reopened.Steps[1].Enabled,
                "指定记录恢复所有计划信息、步骤顺序、基准、启用状态与参数");
            Check(workbench.Steps.Count == 2 && workbench.Steps[1].Detail == "已跳过" &&
                workbench.ReferenceSummary == "测量基准：基准尺" && !reopened.ExecutionActive,
                "工作台同步加载的配置，不自动运行");
            reopened.LockCommand.Execute(null);
            Check(reopened.IsLocked, "恢复的计划可重新校验并锁定");
            await Execute(reopened, reopened.RestoreCommand);
            reopened.RecordSearch = "往返精度";
            reopened.SelectedRecord = reopened.VisibleRecords.Single(record => record.Batch == "A02");
            await Execute(reopened, reopened.LoadRecordCommand);
            Check(!reopened.IsLocked && reopened.Batch == "A02" && reopened.Steps[1].Fields["end"] == "25" &&
                workbench.Steps[0].Name == "动态往返" && workbench.SelectedResult == workbench.Steps[1],
                "从锁定计划加载同名的另一条记录，恢复该次保存的值");

            dialog = await OpenRecordsAsync(reopened);
            var damaged = reopened.VisibleRecords.Single(record => record.Batch == "A01");
            reopened.SelectedRecord = damaged;
            string damagedPath = Path.Combine(folder.FullName, damaged.FileName);
            var document = JsonNode.Parse(await File.ReadAllTextAsync(damagedPath))!;
            document["Plan"]!["Items"]![0]!["Fields"]!["end"] = "invalid";
            await File.WriteAllTextAsync(damagedPath, document.ToJsonString());
            await Execute(reopened, reopened.LoadRecordCommand);
            Check(Application.Current.Windows.Cast<Window>().Contains(dialog) &&
                reopened.IsBrowsingPlans && reopened.RecordMessage.Contains("加载失败") &&
                reopened.Batch == "A02" && workbench.Steps[0].Name == "动态往返", "无效参数不改变编辑器或工作台");
            await File.WriteAllTextAsync(damagedPath, "{");
            await Execute(reopened, reopened.LoadRecordCommand);
            Check(reopened.IsBrowsingPlans && reopened.RecordMessage.Contains("加载失败") && reopened.Batch == "A02",
                "所选文件损坏不破坏当前计划");
            await Execute(reopened, reopened.RestoreCommand);
            Check(reopened.VisibleRecords.Count == 2 && reopened.RecordMessage.Contains("跳过"),
                "单条记录损坏不妨碍其他记录加载");
            reopened.SelectedRecord = reopened.VisibleRecords[0];
            File.Delete(Path.Combine(folder.FullName, reopened.SelectedRecord.FileName));
            await Execute(reopened, reopened.LoadRecordCommand);
            Check(reopened.RecordMessage.Contains("不存在") && reopened.Batch == "A02", "所选文件丢失时保留当前计划");
            dialog.Close();
        }
        finally
        {
            if (workbench is not null) await workbench.ShutdownAsync();
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }

        static async Task<TestPlanRecordsWindow> OpenRecordsAsync(TestPlanEditor editor)
        {
            var dialog = new TestPlanRecordsWindow(editor);
            // 初始化窗口句柄以走和正式弹窗相同的读取路径，不在桌面显示窗口。
            new WindowInteropHelper(dialog).EnsureHandle();
            await UntilAsync(() => editor.IsBrowsingPlans && !editor.IsBusy);
            return dialog;
        }

        static async Task Execute(TestPlanEditor editor, RelayCommand command)
        {
            if (!command.CanExecute(null)) throw new Exception("配置记录命令不可用");
            command.Execute(null);
            await UntilAsync(() => !editor.IsBusy);
        }
    }

    private static void RenderRecords(FrameworkElement view)
    {
        if (!Environment.GetCommandLineArgs().Contains("--preview")) return;
        view.UpdateLayout();
        var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, "plan-records.png"));
        encoder.Save(output);
    }
}
