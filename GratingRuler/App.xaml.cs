using System.Windows;
using GratingRuler.ViewModels;
using GratingRuler.Views;

namespace GratingRuler;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var viewModel = new MainViewModel();
        var window = new MainWindow { DataContext = viewModel };
        window.Loaded += async (_, _) => await viewModel.InitializeAsync();
        bool closing = false;
        bool canClose = false;
        window.Closing += async (_, args) =>
        {
            if (canClose) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            try
            {
                await viewModel.ShutdownAsync();
                canClose = true;
                window.Close();
            }
            catch (Exception error)
            {
                MessageBox.Show(window, error.Message, "关闭未完成", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { closing = false; }
        };
        window.Closed += (_, _) => viewModel.Dispose();
        MainWindow = window;
        window.Show();
    }
}
