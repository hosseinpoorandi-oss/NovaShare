using System.Windows;

namespace NovaShare.App.Dialogs;

/// <summary>Asked before a new device (or, optionally, every file) is accepted. Closing the window counts as "decline".</summary>
public partial class ApprovalWindow : Window
{
    public ApprovalResult Result { get; private set; } = ApprovalResult.Decline;

    public ApprovalWindow(IncomingRequest req)
    {
        InitializeComponent();
        var loc = LocalizationService.Instance;
        var who = string.IsNullOrWhiteSpace(req.Sender) ? req.DeviceName : $"{req.Sender} ({req.DeviceName})";
        MessageText.Text = req.Kind == "text"
            ? string.Format(loc.T("Appr_TextMsg"), who)
            : string.Format(loc.T("Appr_FileMsg"), who, req.Description, ByteSize.Format(req.Size));
        DeviceText.Text = req.DeviceName;
    }

    private void Finish(ApprovalResult r) { Result = r; DialogResult = true; }
    private void Accept_Click(object sender, RoutedEventArgs e) => Finish(ApprovalResult.Accept);
    private void Trust_Click(object sender, RoutedEventArgs e) => Finish(ApprovalResult.AcceptAndTrust);
    private void Decline_Click(object sender, RoutedEventArgs e) => Finish(ApprovalResult.Decline);
    private void Block_Click(object sender, RoutedEventArgs e) => Finish(ApprovalResult.Block);
}
