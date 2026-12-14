using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace W1sleyEdition;

public partial class OperationProgressWindow : Window
{
    private bool _cancelRequested;
    private bool _allowClose;

    public OperationProgressWindow(string title, string status, string detail = "İptal isteği göndererek işlemi durdurabilirsin.")
    {
        InitializeComponent();
        Title = title;
        OperationTitleText.Text = title;
        OperationStatusText.Text = status;
        OperationDetailText.Text = detail;
    }

    public event EventHandler? CancelRequested;

    public void Report(double? percentage, string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Report(percentage, status));
            return;
        }

        OperationStatusText.Text = status;
        if (percentage is double value)
        {
            OperationProgressBar.IsIndeterminate = false;
            OperationProgressBar.Value = Math.Clamp(value, 0, 100);
            OperationPercentText.Text = $"{Math.Clamp(value, 0, 100):N0}% tamamlandı";
        }
        else
        {
            OperationProgressBar.IsIndeterminate = true;
            OperationPercentText.Text = "Devam ediyor";
        }
    }

    public void Finish()
    {
        _allowClose = true;
        if (IsVisible) Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestCancellation();

    private void RequestCancellation()
    {
        if (_cancelRequested) return;
        _cancelRequested = true;
        CancelOperationButton.IsEnabled = false;
        CancelOperationButton.Content = "İptal ediliyor…";
        OperationDetailText.Text = "İptal isteği gönderildi. İşlemin güvenli biçimde durması bekleniyor…";
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ProgressWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        RequestCancellation();
    }

    private void ProgressWindow_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        RequestCancellation();
    }
}
