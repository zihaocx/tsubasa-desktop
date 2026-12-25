using System.Windows;
using System.Windows.Input;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.App;

public partial class BackupNodeWindow : Window
{
    private readonly MainViewModel _vm;

    public BackupNodeWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        var primary = _vm.SelectedProfile;
        if (primary is null) return;
        CurrentPrimaryText.Text = $"主节点「{primary.Name}」连续自动重连失败后，自动切换到所选备用节点。";
        var options = new List<BackupOption>
        {
            new(null, "不使用备用节点", "故障时只保留手动重连。")
        };
        foreach (var profile in _vm.Profiles.Where(p => p.Id != primary.Id))
            options.Add(new BackupOption(profile.Id, profile.Name, $"{profile.TransportBadge} · {profile.ServerCountText} · 由本机节点库选择"));
        OptionsList.ItemsSource = options;
        var current = _vm.SelectedBackupId;
        OptionsList.SelectedItem = options.FirstOrDefault(o => o.Id == current) ?? options[0];
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveSelection();

    private void OptionsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => SaveSelection();

    private void SaveSelection()
    {
        if (OptionsList.SelectedItem is not BackupOption option) return;
        if (_vm.SetSelectedBackup(option.Id))
        {
            DialogResult = true;
            Close();
        }
        else
        {
            StatusText.Text = "保存备用节点失败，请查看主界面提示。";
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
    }

    private sealed record BackupOption(string? Id, string Title, string Description)
    {
        public override string ToString() => Title;
    }
}
