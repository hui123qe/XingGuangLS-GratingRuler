using System.Windows.Controls;
using System.Windows.Input;
using GratingRuler.Infrastructure;
using GratingRuler.ViewModels;

namespace GratingRuler.Views.Pages;

public partial class TestPlanRecordsView : UserControl
{
    public TestPlanRecordsView() => InitializeComponent();

    private void Record_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || DataContext is not TestPlanEditor editor ||
            sender is not DataGridRow { Item: TestPlanRecord record } || editor.IsBusy) return;
        editor.SelectedRecord = record;
        editor.LoadRecordCommand.Execute(null);
        e.Handled = true;
    }
}
