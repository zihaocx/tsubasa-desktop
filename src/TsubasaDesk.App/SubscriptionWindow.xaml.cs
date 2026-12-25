using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TsubasaDesk.App.Views;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.App;

public partial class SubscriptionWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ObservableCollection<SubscriptionRow> _rows = [];
    private CancellationTokenSource? _operation;
    private bool _busy;
    private bool _closed;

    public SubscriptionWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        SubscriptionsList.ItemsSource = _rows;
        Loaded += (_, _) => ReloadRows();
        Closed += (_, _) =>
        {
            _closed = true;
            try { _operation?.Cancel(); } catch (ObjectDisposedException) { }
        };
    }

    private void ReloadRows(string? selectId = null)
    {
        var selected = selectId ?? (SubscriptionsList.SelectedItem as SubscriptionRow)?.Source.Id;
        _rows.Clear();
        foreach (var subscription in _vm.Subscriptions)
            _rows.Add(SubscriptionRow.From(subscription));
        SubCountText.Text = $"{_rows.Count} 个订阅";
        EmptySubsText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SubscriptionsList.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (selected is not null)
            SubscriptionsList.SelectedItem = _rows.FirstOrDefault(r => r.Source.Id == selected) ?? _rows.FirstOrDefault();
        else if (_rows.Count > 0)
            SubscriptionsList.SelectedIndex = 0;
        UpdateActionState();
    }

    private void SubscriptionsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionState();

    private void UpdateActionState()
    {
        var hasSelection = SubscriptionsList.SelectedItem is SubscriptionRow;
        RefreshSelectedButton.IsEnabled = !_busy && hasSelection;
        RemoveSelectedButton.IsEnabled = !_busy && hasSelection;
        RefreshAllButton.IsEnabled = !_busy && _rows.Count > 0;
        AddSubButton.IsEnabled = !_busy;
        ImportBatchButton.IsEnabled = !_busy;
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        if (status is not null) StatusText.Text = status;
        UpdateActionState();
    }

    private CancellationToken BeginOperation()
    {
        try { _operation?.Cancel(); } catch (ObjectDisposedException) { }
        _operation?.Dispose();
        _operation = new CancellationTokenSource();
        return _operation.Token;
    }

    private async void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        var url = SubUrlInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText.Text = "请先填写订阅地址。";
            SubUrlInput.Focus();
            return;
        }
        var token = BeginOperation();
        SetBusy(true, "正在获取并解析订阅…");
        try
        {
            var result = await _vm.AddSubscriptionAsync(SubNameInput.Text, url, token);
            if (_closed) return;
            SubNameInput.Text = "";
            SubUrlInput.Text = "";
            ReloadRows(result.Subscription.Id);
            SetBusy(false, $"已导入订阅「{result.Subscription.Name}」：新增 {result.Added} 个节点，更新 {result.Updated} 个，移除 {result.Removed} 个。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"导入订阅失败：{ex.Message}");
            SetBusy(false, "导入订阅失败：" + FormatError(ex));
        }
    }

    private async void RefreshSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || SubscriptionsList.SelectedItem is not SubscriptionRow row) return;
        var token = BeginOperation();
        SetBusy(true, $"正在刷新订阅「{row.Source.Name}」…");
        try
        {
            var result = await _vm.RefreshSubscriptionAsync(row.Source, token);
            if (_closed) return;
            ReloadRows(row.Source.Id);
            SetBusy(false, $"「{row.Source.Name}」已刷新：新增 {result.Added}，更新 {result.Updated}，移除 {result.Removed}。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Warn($"刷新订阅「{row.Source.Name}」失败：{ex.Message}");
            SetBusy(false, $"刷新「{row.Source.Name}」失败：" + FormatError(ex));
        }
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        var subscriptions = _vm.Subscriptions.ToList();
        if (subscriptions.Count == 0) return;
        var token = BeginOperation();
        SetBusy(true, $"正在刷新全部 {subscriptions.Count} 个订阅…");
        var success = 0;
        var failures = new List<string>();
        var added = 0;
        var updated = 0;
        var removed = 0;
        foreach (var subscription in subscriptions)
        {
            if (token.IsCancellationRequested || _closed) break;
            try
            {
                var result = await _vm.RefreshSubscriptionAsync(subscription, token);
                success++;
                added += result.Added;
                updated += result.Updated;
                removed += result.Removed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _vm.Log.Warn($"刷新订阅「{subscription.Name}」失败：{ex.Message}");
                failures.Add($"{subscription.Name}（{FormatError(ex)}）");
            }
        }
        if (_closed) return;
        ReloadRows();
        var message = $"全部刷新完成：成功 {success} 个，失败 {failures.Count} 个；新增 {added}，更新 {updated}，移除 {removed}。";
        if (failures.Count > 0) message += " " + string.Join("；", failures.Take(2));
        SetBusy(false, message);
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || SubscriptionsList.SelectedItem is not SubscriptionRow row) return;
        var confirm = new ConfirmWindow("移除订阅？",
            $"将从本机移除订阅「{row.Source.Name}」，并删除它导入的 {row.Source.ProfileIds.Count} 个节点（含这些节点上保存的凭据）。\n不会修改远端订阅服务器或已复制出去的分享链接。",
            "移除订阅") { Owner = this };
        if (confirm.ShowDialog() != true) return;
        if (_vm.RemoveSubscription(row.Source.Id, out var removedName))
        {
            ReloadRows();
            StatusText.Text = $"已移除订阅「{removedName}」及其导入的节点。";
        }
        else StatusText.Text = "移除订阅失败，订阅仍保留。";
    }

    private void ImportBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        var raw = BatchInput.Text ?? "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            StatusText.Text = "请先粘贴至少一条 tsubasa:// 节点链接或订阅内容。";
            BatchInput.Focus();
            return;
        }
        try
        {
            var result = _vm.ImportBatchText(raw);
            ReloadRows();
            BatchInput.Text = "";
            StatusText.Text = $"批量导入完成：新增 {result.Added} 个节点，更新 {result.Updated} 个。";
        }
        catch (Exception ex) when (ex is SubscriptionFormatException or IOException or UnauthorizedAccessException)
        {
            _vm.Log.Warn($"批量导入失败：{ex.Message}");
            StatusText.Text = "批量导入失败：" + ex.Message;
        }
    }

    private static string FormatError(Exception ex) =>
        ex is SubscriptionFormatException or IOException or UnauthorizedAccessException ? ex.Message : "无法连接订阅服务：" + ex.Message;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class SubscriptionRow
    {
        public required NodeSubscription Source { get; init; }
        public string Name => Source.Name;
        public string UrlDisplay => MaskUrl(Source.Url);
        public string StatusText => string.IsNullOrWhiteSpace(Source.LastMessage) ? "尚未刷新" : Source.LastMessage;
        public string UpdatedText => Source.LastUpdatedAt is { } time
            ? $"更新于 {time.ToLocalTime():MM-dd HH:mm}"
            : "未更新";

        public static SubscriptionRow From(NodeSubscription subscription) => new() { Source = subscription.Clone() };

        private static string MaskUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "（地址无效）";
            var left = uri.GetLeftPart(UriPartial.Path);
            return string.IsNullOrEmpty(uri.Query) ? left : left + "?••••";
        }
    }
}
