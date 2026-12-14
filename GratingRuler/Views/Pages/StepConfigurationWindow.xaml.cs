using System.Windows;
using GratingRuler.ViewModels;

namespace GratingRuler.Views.Pages;

public partial class StepConfigurationWindow : Window
{
    private readonly TestPlanEditor _workflow;
    private readonly TestPlanEditor _editor;
    private readonly bool _edit;

    public StepConfigurationWindow(TestPlanEditor workflow, bool edit)
    {
        InitializeComponent();
        _workflow = workflow;
        _edit = edit;
        _editor = workflow.CreateStepEditor(edit);
        DataContext = _editor;
        Title = edit ? "编辑测试项" : "添加测试项";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_workflow.TryAcceptStep(_editor, _edit)) DialogResult = true;
    }
}
