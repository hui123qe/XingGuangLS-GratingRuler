using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GratingRuler.Infrastructure;
using GratingRuler.ViewModels;

namespace GratingRuler.Views.Pages;

public partial class TestPlanRecordsWindow : Window
{
    private readonly TestPlanEditor _editor;

    public TestPlanRecordsWindow(TestPlanEditor editor)
    {
        InitializeComponent();
        _editor = editor;
        DataContext = editor;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _editor.PropertyChanged += EditorChanged;
        _editor.RestoreCommand.Execute(null);
    }

    private void EditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TestPlanEditor.IsBrowsingPlans) && !_editor.IsBrowsingPlans)
            Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _editor.PropertyChanged -= EditorChanged;
        // 标题栏关闭和 Alt+F4 也要释放浏览状态，不能让主界面保持只读。
        if (_editor.IsBrowsingPlans) _editor.CancelLoadCommand.Execute(null);
        base.OnClosed(e);
    }

    private void Record_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _editor.IsBusy ||
            sender is not DataGridRow { Item: TestPlanRecord record }) return;
        _editor.SelectedRecord = record;
        _editor.LoadRecordCommand.Execute(null);
        e.Handled = true;
    }
}
