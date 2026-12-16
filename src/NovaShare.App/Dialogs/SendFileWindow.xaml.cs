using System.ComponentModel;
using System.Windows;
using NovaShare.App.ViewModels;

namespace NovaShare.App.Dialogs;

public partial class SendFileWindow : Window
{
    private readonly SendFileViewModel _vm;

    public SendFileWindow(SendFileViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.CloseRequested += ok => { try { DialogResult = ok; } catch { Close(); } };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsBusy) _vm.CancelCommand.Execute(null);
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e) { _vm.Cleanup(); base.OnClosed(e); }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _ = _vm.AddPathsAsync(paths);
    }
}
