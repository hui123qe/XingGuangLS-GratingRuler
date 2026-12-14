using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GratingRuler.Execution;
using GratingRuler.ViewModels;
using GratingRuler.Views.Controls;
using GratingRuler.Views.Pages;

internal static partial class Program
{
    // 独立 STA 加载控件和弹窗，不执行 App.OnStartup，不显示窗口。
    private static Task WorkbenchChecks()
    {
        var finished = Signal();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    foreach (string file in new[] { "Colors", "ControlStyles" })
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri($"/GratingRuler;component/Resources/{file}.xaml", UriKind.Relative)
                        });
                    await RunPlanRecordChecksAsync();
                    await RunWorkbenchAsync();
                    finished.TrySetResult();
                }
                catch (Exception error) { finished.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }

    private static async Task RunWorkbenchAsync()
    {
        var plan = new TestPlanEditor { DeviceId = "offline-chart" };
        var point = Step("T01-S") with { Reference = "基准尺" };
        point.Fields["spacing"] = "5";
        point.Fields["cycles"] = "2";
        point.Fields["samples"] = "5";
        point.Fields["settle"] = "0.08";
        var scan = Step("T01-D");
        scan.Fields["triggerSpacing"] = "0.1";
        scan.Fields["cycles"] = "2";
        plan.Steps.Add(point);
        plan.Steps.Add(scan);
        var vm = new ExecutionViewModel(plan, new() { IsSimulation = true, Address = "", Port = 0 });
        try
        {
            foreach (var axis in vm.Axes) axis.PreparePose = false;
            var view = new TestWorkbenchView
            {
                DataContext = new { Execution = vm, Parameters = plan },
                Background = (Brush)Application.Current.FindResource("WorkspaceBrush"),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 14
            };
            view.Measure(new Size(1210, 820));
            view.Arrange(new Rect(0, 0, 1210, 820));
            view.UpdateLayout();
            var chart = FindControl<MeasurementChart>(view) ?? throw new Exception("未加载曲线");
            var table = FindControl<DataGrid>(view) ?? throw new Exception("未加载步骤表");
            Check(table.Columns.Select(c => c.Header).SequenceEqual(new[] { "步骤", "任务", "说明" }),
                "工作台用说明列呈现各项状态");
            Check(vm.Steps.All(row => row.Detail == "待执行")
                && new StepExecutionStatus(point with { Enabled = false }, false).Detail == "已跳过",
                "未开始与已禁用测试项分别显示待执行和已跳过");
            Check(FindControl<ProgressBar>(view) == null, "工作台已加载曲线且无进度条");
            await vm.InitializeAsync();
            Check(FindControl<TextBlock>(view, t => t.Text == "X 轴位置 / mm")?.ActualWidth > 0
                && FindControl<TextBlock>(view, t => t.Text == "Y 轴位置 / mm")?.ActualWidth > 0
                && vm.XPosition == "0" && vm.YPosition == "0", "二维平台初始显示 X、Y 两轴位置");
            var notice = (Border)view.FindName("OperationNoticePanel");
            var maintenance = new MaintenanceView { DataContext = view.DataContext };
            maintenance.Measure(new Size(1210, 820));
            maintenance.Arrange(new Rect(0, 0, 1210, 820));
            maintenance.UpdateLayout();
            Button start = FindButton(view, vm.StartCommand);
            Button stop = FindButton(view, vm.StopCommand);
            Button reset = FindButton(view, vm.ResetCommand);
            Check(start.Parent is StackPanel operations && operations.Children.Cast<UIElement>().SequenceEqual([start, stop, reset]),
                "工作台操作区仅显示启动、停止和复位按钮");
            Check(start.IsEnabled && stop.IsEnabled && reset.IsEnabled && notice.Visibility == Visibility.Collapsed,
                "工作台未就绪时允许点击三个操作按钮");
            Check(!FindButton(maintenance, vm.StopCommand).IsEnabled && vm.FastStopCommand.CanExecute(null)
                && vm.State == "已停止", "未运行时维护停止禁用，急停可锁存故障");
            start.Command.Execute(null);
            Check(!plan.ExecutionActive && !vm.CanStart && vm.Notice?.Reason.Contains("整机复位") == true
                && notice.Visibility == Visibility.Visible, "未复位启动只弹出原因");
            Render("notice");
            vm.DismissNoticeCommand.Execute(null);
            Check(notice.Visibility == Visibility.Collapsed, "可手动关闭提示");
            stop.Command.Execute(null);
            Check(vm.Notice?.Reason.Contains("没有正在执行") == true && !plan.ExecutionActive, "空闲停止只提示不下发动作");
            vm.ResetCommand.Execute(null);
            await WaitFor(() => vm.CanStart);
            Check(vm.Notice == null && vm.State == "空闲", "有效复位清除上次提示并进入空闲");
            vm.ToggleModeCommand.Execute(null);
            start.Command.Execute(null);
            Check(!plan.ExecutionActive && vm.Notice?.Reason.Contains("自动模式") == true, "手动模式提示切换模式");
            vm.ToggleModeCommand.Execute(null);
            vm.StartCommand.Execute(null);
            var staticCounts = new List<int>();
            var dynamicCounts = new List<int>();
            var staticSeriesCounts = new List<int>();
            var dynamicSeriesCounts = new List<int>();
            Track(0, staticCounts, staticSeriesCounts);
            Track(1, dynamicCounts, dynamicSeriesCounts);
            var beforeSecondPoint = new List<double>();
            var beforeFirstRoundTrip = new List<double>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(vm.XPosition) || !plan.ExecutionActive) return;
                if (vm.Steps[0] is { State: ItemState.Running, Plot.PointCount: 1 })
                    beforeSecondPoint.Add(X());
                if (vm.Steps.Count > 1 && vm.Steps[1] is { State: ItemState.Running, Plot.PointCount: 0 })
                    beforeFirstRoundTrip.Add(X());
            };
            double X() => double.Parse(vm.XPosition, CultureInfo.InvariantCulture);
            await WaitFor(() => staticCounts.Count > 0);
            Check(plan.ExecutionActive && chart.Plot?.PointCount is > 0 and < 12, "启动后运行中逐点绘制");
            Check(vm.Steps[0].Detail == "正常" && vm.Steps[1].Detail == "待执行", "正常采集不显示帧数或动作日志");
            var currentRow = vm.Steps[0];
            start.Command.Execute(null);
            Check(start.IsEnabled && vm.Notice?.Reason.Contains("重复启动") == true && vm.Steps[0] == currentRow,
                "重复启动提示不清除曲线");
            reset.Command.Execute(null);
            Check(reset.IsEnabled && !FindButton(maintenance, vm.ResetCommand).IsEnabled && vm.Notice?.Reason.Contains("先停止") == true
                && plan.ExecutionActive && stop.IsEnabled, "运行中复位只显示原因，仍可停止");
            vm.DismissNoticeCommand.Execute(null);
            await WaitFor(() => vm.Steps[0].Plot.PointCount == 1 && X() is > 0 and < 5);
            Render("moving");
            await WaitFor(() => !plan.ExecutionActive);
            Check(beforeSecondPoint.Count(x => x is > 0 and < 5) >= 2 && beforeSecondPoint.Contains(5),
                "到第二个静态采样点前已有多次平台位置反馈，停稳时显示平台位置");
            Check(beforeFirstRoundTrip.Count(x => x is > 0 and < 10) > 3 && beforeFirstRoundTrip.Max() > 9,
                "动态首条曲线发布前平台读数已连续跟随去回程");
            Check(staticCounts.SequenceEqual(Enumerable.Range(1, 12))
                && staticSeriesCounts.SequenceEqual([1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4])
                && vm.Steps[0].Plot.FrameCount == 60, "每个静态点的均值只发布一次");
            Check(dynamicCounts.SequenceEqual([202, 404]) && dynamicSeriesCounts.SequenceEqual([2, 4])
                && vm.XPosition == "0", "动态整轮更新去回程两条线，末次回调保留");
            CheckRoundTrips(vm.Steps[0].Plot, 3);
            CheckRoundTrips(chart.Plot!, 101);
            Check(vm.SelectedResult == vm.Steps[1] && !vm.Feedback.Contains("未采集"), "自动跟随步骤和完成状态");
            Check(vm.ReferenceSummary == "测量基准：激光干涉仪" && vm.YPosition == "0"
                && !new[] { vm.DutSummary, vm.ReferenceSummary, vm.AcquisitionSummary, vm.ControllerSummary,
                    vm.SafetySummary, vm.Feedback }.Any(text => text.Contains("仿真")),
                "运行结束后显示动态项基准，未运动的 Y 轴保持原位，界面无模式前缀");
            Check(vm.Steps.All(row => row.Detail == "正常") &&
                FindControl<TextBlock>(view, text => text.Text.Contains("最新偏差")) == null,
                "执行完成后只显示正常，曲线标题无采集统计");
            Render("dynamic");
            vm.SelectedResult = vm.Steps[0];
            Check(chart.Plot == vm.Steps[0].Plot && chart.Plot.PointCount == 12, "选择步骤可回看对应曲线");
            Check(vm.ReferenceSummary == "测量基准：基准尺" && chart.Plot?.Series[0].Points[2].ReferencePositionMm == 10 * 1.000001,
                "回看静态测试项时基准与横坐标同时切换为基准尺");
            Render("static");
            const string error = "采集卡读取超时，未能在指定时间内收到本次测试项的全部位置触发数据。请检查采集卡连接、触发源和测试行程配置。";
            vm.Steps[0].UpdateStatus(ItemState.Faulted, error, ItemVerdict.Invalid);
            Check(vm.Steps[0].Detail == error && vm.Steps[1].Detail == "正常", "错误说明仅影响对应行");
            // 全宽时该错误可显示在一行，在最小窗口宽度下检查实际换行。
            view.Measure(new Size(880, 610));
            view.Arrange(new Rect(0, 0, 880, 610));
            view.UpdateLayout();
            // DataGrid 在布局后异步重算星号列宽，等同于用户缩放窗口后等待下一帧。
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Render("fault");
            Check(FindControl<TextBlock>(table, text => text.Text == error)?.ActualHeight > 32, "窄窗口错误说明自动换行");
            Check(chart.ActualHeight >= 70 && chart.ActualWidth >= 210, "最小工作台布局仍能显示曲线");
            vm.StartCommand.Execute(null);
            Check(vm.Steps.All(row => row.Plot.PointCount == 0), "新计划清除上次曲线");
            await WaitFor(() => vm.Steps[0].Plot.PointCount == 1 && X() is > 0 and < 4);
            vm.StopCommand.Execute(null);
            await WaitFor(() => !plan.ExecutionActive && vm.State == "已停止");
            string stoppedX = vm.XPosition;
            await Task.Delay(120);
            Check(X() is > 0 and < 5 && vm.XPosition == stoppedX && vm.Steps[0].Plot.PointCount == 1,
                "点间停止后保留中途位置，未到达的目标不补采");
            Check(vm.Steps[0].Detail == "已停止" && vm.Steps[1].Detail == "待执行", "停止后各项说明与执行状态一致");
            Check(vm.State == "已停止" && !vm.CanStart && vm.CanReset, "停止后必须重新复位");
            vm.FastStopCommand.Execute(null);
            await WaitFor(() => vm.State == "故障" && vm.CanReset);
            Check(!vm.CanStart && vm.ReadinessDetail.Contains("急停"),
                "急停后设备状态栏保留故障原因并阻止直接启动");
            Render("abort");
            vm.ResetCommand.Execute(null);
            await WaitFor(() => vm.State == "空闲" && vm.CanStart);
            Check(!plan.ExecutionActive && !vm.CanReset, "故障复位完成后回到空闲，不自动启动");

            // 高速测试台按测试项选择测量轴，换轴不应隐藏或清空另一轴的位置。
            plan.Steps.Clear();
            plan.DutType = "二维增量式光栅尺";
            plan.SelectedTask = plan.AvailableTasks.Single(task => task.Id == "T05");
            var speed = Step("T05");
            speed.Fields["measurementAxis"] = "Y";
            speed.Fields["start"] = "3";
            plan.Steps.Add(speed);
            vm.StartCommand.Execute(null);
            await WaitFor(() => !plan.ExecutionActive && vm.YPosition == "3");
            Check(vm.XPosition == stoppedX && vm.Steps[0].State == ItemState.Completed,
                "Y 轴独立运行并返回起点时保留 X 轴位置");
            plan.Steps[0] = Step("T05");
            vm.StartCommand.Execute(null);
            await WaitFor(() => !plan.ExecutionActive && vm.Steps[0].State == ItemState.Completed);
            view.UpdateLayout();
            Check(vm.YPosition == "3" && FindControl<TextBlock>(view, t => t.Text == "Y 轴位置 / mm")?.ActualWidth > 0,
                "高速测试台切回 X 轴后仍显示 Y 轴末次位置");

            void Track(int index, List<int> counts, List<int> seriesCounts)
            {
                var row = vm.Steps[index];
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName != nameof(row.Plot)) return;
                    counts.Add(row.Plot.PointCount);
                    seriesCounts.Add(row.Plot.Series.Count);
                };
            }

            static void CheckRoundTrips(MeasurementPlot plot, int pointsPerLeg)
            {
                Check(plot.Series.Select(s => (s.Cycle, s.Leg)).SequenceEqual([
                    (1, ScanLeg.Outbound), (1, ScanLeg.Return), (2, ScanLeg.Outbound), (2, ScanLeg.Return)]),
                    "两轮往返共四条曲线，按轮次和行程分组");
                foreach (var series in plot.Series)
                {
                    var points = series.Points;
                    Check(points.Count == pointsPerLeg && (series.Leg == ScanLeg.Outbound
                        ? points[0].ReferencePositionMm < points[^1].ReferencePositionMm
                        : points[0].ReferencePositionMm > points[^1].ReferencePositionMm),
                        "去回程均按采集顺序独立绘制");
                }
            }

            void Render(string name)
            {
                view.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                Check(chart.ActualHeight >= 70 && chart.ActualWidth >= 210, "工作台曲线有足够的绘制空间");
                if (!Environment.GetCommandLineArgs().Contains("--preview")) return;
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(AppContext.BaseDirectory, $"workbench-{name}.png"));
                encoder.Save(output);
            }
        }
        finally { await vm.ShutdownAsync(); }

        static async Task WaitFor(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (!condition()) await Task.Delay(20, timeout.Token);
        }
    }

    private static Button FindButton(DependencyObject root, System.Windows.Input.ICommand command) =>
        FindControl<Button>(root, button => button.Command == command) ?? throw new Exception("未找到绑定命令的操作按钮");

    private static T? FindControl<T>(DependencyObject root, Predicate<T>? matches = null) where T : DependencyObject
    {
        if (root is T match && (matches == null || matches(match))) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindControl(VisualTreeHelper.GetChild(root, i), matches) is { } found) return found;
        return null;
    }
}
