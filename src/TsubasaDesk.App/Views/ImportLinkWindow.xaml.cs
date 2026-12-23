using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.App.Views;

public partial class ImportLinkWindow : Window
{
    private TunnelProfile? _parsed;
    public TunnelProfile? Profile => _parsed;

    public ImportLinkWindow(string? initialText = null)
    {
        InitializeComponent();
        Loaded += (_, _) => { LinkInput.Focus(); LinkInput.CaretIndex = LinkInput.Text.Length; };
        if (!string.IsNullOrWhiteSpace(initialText)) LinkInput.Text = initialText;
    }

    private void LinkInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        var raw = LinkInput.Text ?? "";
        Placeholder.Visibility = string.IsNullOrEmpty(raw) ? Visibility.Visible : Visibility.Collapsed;
        LengthText.Text = string.IsNullOrEmpty(raw) ? "等待粘贴" : $"{raw.Length:N0} 个字符";
        if (string.IsNullOrWhiteSpace(raw))
        {
            _parsed = null;
            PreviewPanel.Visibility = Visibility.Collapsed;
            ImportButton.IsEnabled = false;
            SetFeedback("等待粘贴链接。你的节点密码不会显示在预览中。", "#E946", "FeedbackNeutralForegroundBrush", "FeedbackNeutralBackgroundBrush", "FeedbackNeutralBorderBrush");
            return;
        }
        if (LinkCodec.TryDecode(raw, out var profile, out var error) && profile is not null)
        {
            _parsed = profile;
            PreviewPanel.DataContext = null;
            PreviewPanel.DataContext = profile;
            PreviewPanel.Visibility = Visibility.Visible;
            ImportButton.IsEnabled = true;
            SetFeedback("链接解析成功。请确认下面的节点信息，再导入本机。", "#E73E", "FeedbackSuccessForegroundBrush", "FeedbackSuccessBackgroundBrush", "FeedbackSuccessBorderBrush");
        }
        else
        {
            _parsed = null;
            PreviewPanel.Visibility = Visibility.Collapsed;
            ImportButton.IsEnabled = false;
            SetFeedback(error ?? "无法识别这条分享链接。", "#E783", "FeedbackErrorForegroundBrush", "FeedbackErrorBackgroundBrush", "FeedbackErrorBorderBrush");
        }
    }

    private void SetFeedback(string text, string glyph, string foregroundKey, string backgroundKey, string borderKey)
    {
        FeedbackText.Text = text;
        FeedbackGlyph.Text = char.ConvertFromUtf32(Convert.ToInt32(glyph.TrimStart('#'), 16));
        FeedbackGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, foregroundKey);
        FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, foregroundKey == "FeedbackNeutralForegroundBrush" ? "SecondaryTextBrush" : foregroundKey);
        FeedbackPanel.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, backgroundKey);
        FeedbackPanel.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, borderKey);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text)) { SetFeedback("剪贴板中没有可粘贴的文本。", "#E783", "FeedbackErrorForegroundBrush", "FeedbackErrorBackgroundBrush", "FeedbackErrorBorderBrush"); return; }
            LinkInput.Text = text.Trim();
            LinkInput.CaretIndex = LinkInput.Text.Length;
            LinkInput.Focus();
        }
        catch (Exception) { SetFeedback("暂时无法读取剪贴板，请直接用 Ctrl+V 粘贴。", "#E783", "FeedbackErrorForegroundBrush", "FeedbackErrorBackgroundBrush", "FeedbackErrorBorderBrush"); }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_parsed is null) return;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
        else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && ImportButton.IsEnabled) DialogResult = true;
    }
}
