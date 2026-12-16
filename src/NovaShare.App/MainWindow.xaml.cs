using System.Windows;
using System.Windows.Media.Animation;
using NovaShare.App.ViewModels;

namespace NovaShare.App;

public partial class MainWindow : Window
{
    private bool _running;

    public MainWindow(MainViewModel vm, SettingsService settings)
    {
        InitializeComponent();
        DataContext = vm;

        void Apply()
        {
            var sb = (Storyboard)Resources["OrbsAnim"];
            if (settings.AnimatedBackground) { sb.Begin(this, true); _running = true; }
            else if (_running) { sb.Stop(this); _running = false; } // circles return to their resting position
        }
        Action<string> onChanged = key => { if (key == "AnimatedBackground") Dispatcher.Invoke(Apply); };
        Loaded += (_, _) => Apply();
        settings.Changed += onChanged;
        Closed += (_, _) => settings.Changed -= onChanged;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || DataContext is not MainViewModel vm) return;
        // open the dialog after the drop completes so Explorer is not blocked
        Dispatcher.BeginInvoke(new Action(() => vm.DropFilesCommand.Execute(paths)));
    }
}
