using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TsubasaDesk.App.Views;

public partial class TextPromptWindow : Window
{
    private readonly Func<string, string?> _validator;
    private bool _ready;
    public string? Value { get; private set; }

    public TextPromptWindow(string title, string subtitle, string initial, string confirmLabel, string placeholder, Func<string, string?> validator)
    {
        _validator = validator;
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        SubtitleText.Text = subtitle;
        ConfirmText.Text = confirmLabel;
        PlaceholderText.Text = placeholder;
        ValueInput.Text = initial ?? "";
        _ready = true;
        Validate();
        Loaded += (_, _) =>
        {
            ValueInput.Focus();
            ValueInput.SelectAll();
        };
    }

    private void ValueInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) { if (_ready) Validate(); }

    private void Validate()
    {
        var raw = ValueInput.Text ?? "";
        PlaceholderText.Visibility = raw.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var error = _validator(raw);
        ConfirmButton.IsEnabled = error is null && !string.IsNullOrWhiteSpace(raw);
        if (error is null)
        {
            FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SecondaryTextBrush");
            FeedbackText.Text = raw.Length > 0 ? "名称会在节点列表、主面板和分享链接中使用。" : "请输入一个名称。";
        }
        else
        {
            FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorTextBrush");
            FeedbackText.Text = error;
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_validator(ValueInput.Text ?? "") is not null) return;
        Value = (ValueInput.Text ?? "").Trim();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
        else if (e.Key == Key.Enter && ConfirmButton.IsEnabled) Confirm_Click(sender, e);
    }
}
