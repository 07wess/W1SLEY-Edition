using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace W1sleyEdition;

public partial class ReleaseNotesWindow : Window
{
    public ReleaseNotesWindow(string version, string releaseNotes)
    {
        InitializeComponent();
        VersionText.Text = $"v{version}";
        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(releaseNotes)
            ? "Bu sürüm için henüz bir değişiklik notu eklenmemiş."
            : releaseNotes;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }
}
