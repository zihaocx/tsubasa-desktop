using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.App.Views;

public partial class EditorWindow : Window
{
    private readonly TunnelProfile _profile;
    private readonly bool _isNew;
    private bool _ready;
    private bool _feedbackIsError;
    public TunnelProfile? Profile { get; private set; }

    public EditorWindow(TunnelProfile? existing)
    {
        InitializeComponent();
        _isNew = existing is null;
        _profile = existing?.Clone() ?? new TunnelProfile
        {
            Name = "",
            Servers = [],
            Fec = true,
            Obfs = false,
            ObfsPrefix = "none"
        };
        HeadingText.Text = _isNew ? "手动配置节点" : "编辑节点";
        SubheadingText.Text = _isNew ? "填写服务器提供的连接信息，保存后即可在本机使用。" : $"修改「{_profile.Name}」的本机配置，不会同步到服务器。";
        SaveButtonText.Text = _isNew ? "保存节点" : "保存更改";
        NameInput.Text = _profile.Name;
        ServersInput.Text = string.Join(Environment.NewLine, _profile.Servers);
        PasswordInput.Password = _profile.Password;
        FecToggle.IsChecked = _profile.Fec;
        // Official QUIC/TLS camouflage takes the obfuscation's place. Keep
        // imported transport, look, SNI and tunnel address intact when editing.
        var camouflage = _profile.HasLook;
        ObfsToggle.IsChecked = _profile.Obfs && !camouflage;
        ObfsToggle.IsEnabled = !camouflage;
        if (camouflage)
        {
            ObfsToggle.Opacity = 0.45;
            ObfsHintText.Text = $"该节点使用 {_profile.Look.ToUpperInvariant()} 伪装，不能再叠加 TLS 混淆。";
        }
        TransportBadgeText.Text = $"{_profile.TransportBadge} / Yamabiko";
        HarqToggle.IsChecked = _profile.Harq;
        FecGenInput.Text = _profile.FecGen.ToString(CultureInfo.InvariantCulture);
        FecMinInput.Text = _profile.FecMin.ToString(CultureInfo.InvariantCulture);
        FecTargetInput.Text = _profile.FecTarget.ToString("0.###############", CultureInfo.InvariantCulture);
        PathsInput.Text = _profile.Paths.ToString(CultureInfo.InvariantCulture);
        KeepaliveInput.Text = _profile.KeepaliveSeconds.ToString(CultureInfo.InvariantCulture);
        HopInput.Text = _profile.HopSeconds.ToString(CultureInfo.InvariantCulture);
        _ready = true;
        UpdateFecOptions();
        Loaded += (_, _) => { NameInput.Focus(); NameInput.SelectAll(); };
    }

    private void UpdateFecOptions()
    {
        if (FecOptions is null) return;
        var on = FecToggle.IsChecked == true;
        FecOptions.IsEnabled = on;
        FecOptions.Opacity = on ? 1 : 0.48;
    }

    private void FecToggle_Changed(object sender, RoutedEventArgs e) { if (_ready) UpdateFecOptions(); }
    private void Input_Changed(object sender, TextChangedEventArgs e) { if (_ready) ResetFeedback(); }
    private void PasswordInput_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        PasswordHint.Text = string.IsNullOrEmpty(PasswordInput.Password) ? "请输入服务器的访问密码。" : "密码已填写。它只保存在本机加密存储中，不会写入运行配置。";
        ResetFeedback();
    }

    private void ResetFeedback()
    {
        if (!_feedbackIsError || FeedbackText is null) return;
        _feedbackIsError = false;
        FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SecondaryTextBrush");
        FeedbackText.Text = "密码不会写入运行配置；停止连接后临时配置会自动移除。";
    }

    private void ShowError(string message)
    {
        _feedbackIsError = true;
        FeedbackText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorTextBrush");
        FeedbackText.Text = message;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameInput.Text.Trim();
        if (name.Length == 0) { ShowError("请填写节点名称。"); NameInput.Focus(); return; }
        if (name.Length > LinkCodec.NameMaxLength) { ShowError($"节点名称不能超过 {LinkCodec.NameMaxLength} 个字符。"); NameInput.Focus(); return; }

        var servers = ServersInput.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (servers.Count == 0) { ShowError("请至少填写一个服务器地址，格式为 host:port。"); ServersInput.Focus(); return; }
        if (PasswordInput.Password.Length == 0) { ShowError("请填写服务器访问密码。"); PasswordInput.Focus(); return; }

        var ci = CultureInfo.InvariantCulture;
        if (!int.TryParse(FecGenInput.Text.Trim(), NumberStyles.None, ci, out var gen) || gen > 255) { ShowError("FEC 分组大小应为 0–255 的整数。"); FecGenInput.Focus(); return; }
        if (!int.TryParse(FecMinInput.Text.Trim(), NumberStyles.None, ci, out var min) || min > gen) { ShowError("FEC 最小冗余应为 0 到分组大小之间的整数。"); FecMinInput.Focus(); return; }
        if (!double.TryParse(FecTargetInput.Text.Trim(), NumberStyles.Float, ci, out var target) || double.IsNaN(target) || double.IsInfinity(target) || target < 0 || target >= 1) { ShowError("FEC 目标残损率应为 0（含）到 1（不含）之间的小数，例如 0.001。"); FecTargetInput.Focus(); return; }
        if (!int.TryParse(PathsInput.Text.Trim(), NumberStyles.None, ci, out var paths) || paths is < 1 or > 16) { ShowError("并发路径数应为 1–16 的整数。"); PathsInput.Focus(); return; }
        if (!int.TryParse(KeepaliveInput.Text.Trim(), NumberStyles.None, ci, out var keepalive) || keepalive is < 1 or > 3600) { ShowError("心跳间隔应为 1–3600 秒。"); KeepaliveInput.Focus(); return; }
        if (!int.TryParse(HopInput.Text.Trim(), NumberStyles.None, ci, out var hop) || hop > 86400) { ShowError("自动换路间隔应为 0–86400 秒；填写 0 可关闭。"); HopInput.Focus(); return; }

        var candidate = _profile.Clone();
        candidate.Name = name;
        candidate.Servers = servers;
        candidate.Password = PasswordInput.Password;
        candidate.Fec = FecToggle.IsChecked == true;
        candidate.FecGen = gen;
        candidate.FecMin = min;
        candidate.FecTarget = target;
        candidate.Paths = paths;
        candidate.Harq = HarqToggle.IsChecked == true;
        candidate.Obfs = !candidate.HasLook && ObfsToggle.IsChecked == true;
        // This editor does not expose an obfuscation-prefix choice. Preserve a
        // server-provided prefix instead of silently switching it to TLS.
        candidate.ObfsPrefix = candidate.Obfs ? candidate.ObfsPrefix : "none";
        candidate.KeepaliveSeconds = keepalive;
        candidate.HopSeconds = hop;
        // Transport, camouflage (look / SNI) and tunnel address came from the
        // imported share link. This editor does not expose them as text fields;
        // preserve them instead of downgrading the node to plain UDP.

        var errors = LinkCodec.Validate(candidate);
        if (errors.Count > 0)
        {
            ShowError(errors[0]);
            if (errors[0].Contains("服务器地址")) { ServersInput.Focus(); ServersInput.CaretIndex = ServersInput.Text.Length; }
            return;
        }
        Profile = candidate;
        DialogResult = true;
    }

    private void Servers_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; Save_Click(sender, e); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
        else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; Save_Click(sender, e); }
    }
}
