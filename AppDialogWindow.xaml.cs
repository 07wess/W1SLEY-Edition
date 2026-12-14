using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;

namespace W1sleyEdition;

public partial class AppDialogWindow : Window
{
    private readonly MessageBoxResult _closeResult;
    private readonly MessageBoxResult _defaultResult;

    private AppDialogWindow(string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxDefaultButton defaultButton)
    {
        InitializeComponent();
        Title = title;
        DialogTitleText.Text = title;
        DialogMessageText.Text = message;
        _closeResult = GetCloseResult(buttons);

        var actions = GetActions(buttons);
        _defaultResult = GetDefaultResult(buttons, defaultButton);
        foreach (var action in actions)
        {
            var button = new WpfButton
            {
                Content = action.Label,
                MinWidth = 104,
                Height = 38,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(16, 8, 16, 8),
                Style = (Style)FindResource(action.IsPrimary ? typeof(WpfButton) : (object)"SecondaryButton"),
                IsDefault = action.Result == _defaultResult
            };
            button.Click += (_, _) => Complete(action.Result);
            DialogButtonsPanel.Children.Add(button);
        }

        ApplyImageStyle(image);
        Loaded += (_, _) =>
        {
            var defaultButtonControl = DialogButtonsPanel.Children
                .OfType<WpfButton>()
                .FirstOrDefault(button => button.IsDefault);
            defaultButtonControl?.Focus();
        };
    }

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

    public static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        var dialog = new AppDialogWindow(message, title, buttons, image, defaultButton);
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.ShowDialog();
        return dialog.Result;
    }

    private static IReadOnlyList<DialogAction> GetActions(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK => [new("Tamam", MessageBoxResult.OK, true)],
        MessageBoxButton.OKCancel =>
        [
            new("İptal", MessageBoxResult.Cancel, false),
            new("Tamam", MessageBoxResult.OK, true)
        ],
        MessageBoxButton.YesNo =>
        [
            new("Hayır", MessageBoxResult.No, false),
            new("Evet", MessageBoxResult.Yes, true)
        ],
        MessageBoxButton.YesNoCancel =>
        [
            new("İptal", MessageBoxResult.Cancel, false),
            new("Hayır", MessageBoxResult.No, false),
            new("Evet", MessageBoxResult.Yes, true)
        ],
        _ => [new("Tamam", MessageBoxResult.OK, true)]
    };

    private static MessageBoxResult GetDefaultResult(MessageBoxButton buttons, MessageBoxDefaultButton defaultButton)
    {
        var canonical = buttons switch
        {
            MessageBoxButton.OK => new[] { MessageBoxResult.OK },
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK }
        };
        var requestedIndex = defaultButton switch
        {
            MessageBoxDefaultButton.Button2 => 1,
            MessageBoxDefaultButton.Button3 => 2,
            _ => 0
        };
        return canonical[Math.Min(requestedIndex, canonical.Length - 1)];
    }

    private static MessageBoxResult GetCloseResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.YesNoCancel or MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        _ => MessageBoxResult.OK
    };

    private void ApplyImageStyle(MessageBoxImage image)
    {
        var palette = image switch
        {
            MessageBoxImage.Warning => (Glyph: "\uE7BA", Accent: MediaColor.FromRgb(243, 176, 90), Surface: MediaColor.FromRgb(42, 33, 22), Border: MediaColor.FromRgb(103, 75, 42)),
            MessageBoxImage.Error => (Glyph: "\uEA39", Accent: MediaColor.FromRgb(238, 93, 117), Surface: MediaColor.FromRgb(45, 23, 32), Border: MediaColor.FromRgb(105, 49, 70)),
            MessageBoxImage.Question => (Glyph: "\uE897", Accent: MediaColor.FromRgb(77, 208, 225), Surface: MediaColor.FromRgb(18, 33, 41), Border: MediaColor.FromRgb(40, 80, 91)),
            _ => (Glyph: "\uE946", Accent: MediaColor.FromRgb(77, 208, 225), Surface: MediaColor.FromRgb(18, 33, 41), Border: MediaColor.FromRgb(40, 80, 91))
        };

        DialogIconText.Text = palette.Glyph;
        DialogIconText.Foreground = new SolidColorBrush(palette.Accent);
        DialogIconSurface.Background = new SolidColorBrush(palette.Surface);
        DialogIconSurface.BorderBrush = new SolidColorBrush(palette.Border);
        DialogFrame.BorderBrush = new SolidColorBrush(palette.Border);
    }

    private void Complete(MessageBoxResult result)
    {
        Result = result;
        DialogResult = result is MessageBoxResult.Yes or MessageBoxResult.OK;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Complete(_closeResult);

    private void DialogWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Complete(_closeResult);
    }

    private sealed record DialogAction(string Label, MessageBoxResult Result, bool IsPrimary);
}
