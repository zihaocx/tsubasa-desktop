using System.Windows;
using System.Windows.Input;

namespace TsubasaDesk.App.Views;

public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string description, string confirmLabel)
    {
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        DescriptionText.Text = description;
        ConfirmText.Text = confirmLabel;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) DialogResult = false; }
}
