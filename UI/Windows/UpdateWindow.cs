using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace QuotaMonitor;

internal sealed class UpdateWindow : GlassWindow
{
    private readonly TextBlock _versions = Visuals.Text("", 18, bold: true);
    private readonly TextBlock _meta = Visuals.Text("", 11, Visuals.Gray);
    private readonly TextBlock _status = Visuals.Text("", 12);
    private readonly TextBlock _notes = Visuals.Text("", 12);
    private readonly Border _fill = new() { Height = 4, CornerRadius = new(2), Background = Visuals.Blue, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _track;
    private readonly Button _skip, _page, _primary;
    private readonly TextBlock _primaryLabel = Visuals.Text("", 12, System.Windows.Media.Brushes.White, true);
    private UpdateSnapshot _snapshot;
    internal event Action? Check, Install, Cancel, Skip, OpenPage;

    internal UpdateWindow(UpdateSnapshot initial) : base("检查更新", 440, gutter: 8, native: true)
    {
        _snapshot = initial;
        SizeToContent = SizeToContent.Manual;
        Width = 440; Height = 380; MinWidth = 400; MinHeight = 340;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new DockPanel { Margin = new Thickness(14, 10, 14, 12) };
        Frame.Child = panel;
        var head = Visuals.Columns(22,-1,30);
        Visuals.Place(head, Visuals.Symbol("\uE895", 15, Visuals.Blue), 0);
        Visuals.Place(head, Visuals.Text("软件更新", 16, bold: true), 1);
        Visuals.Place(head, Visuals.Button(Visuals.Symbol("\uE711",12), "关闭", 28,28, Close), 2);
        head.MouseLeftButtonDown += (_,e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };
        AddDocked(head, Dock.Top);
        var info = new StackPanel();
        info.Children.Add(_versions); info.Children.Add(_meta);
        var card = Visuals.Card(info); card.Margin = new Thickness(0,8,0,6);
        AddDocked(card, Dock.Top);
        var actions = Visuals.Columns(0,0,-1,0);
        _skip = Visuals.ActionButton("跳过此版本", () => Skip?.Invoke());
        _page = Visuals.ActionButton("前往下载页", () => OpenPage?.Invoke());
        _primary = Visuals.Button(_primaryLabel, "", double.NaN, 31, Primary);
        _primary.Padding = new Thickness(12,2,12,2);
        _primary.Background = Visuals.Blue;
        Visuals.Place(actions, _skip, 0); Visuals.Place(actions, _page, 1); Visuals.Place(actions, _primary, 3);
        AddDocked(actions, Dock.Bottom);
        var progress = new StackPanel { Margin = new Thickness(0,6,0,8) };
        _status.TextWrapping = TextWrapping.Wrap;
        progress.Children.Add(_status);
        _track = new Border { Height = 4, Margin = new Thickness(0,4,0,0), CornerRadius = new(2),
            Background = Visuals.ThemeBrush("Normal.Track"), Child = _fill };
        _track.SizeChanged += (_,_) => SizeBar();
        progress.Children.Add(_track);
        AddDocked(progress, Dock.Bottom);
        _notes.TextWrapping = TextWrapping.Wrap;
        var scroll = new ScrollViewer { Content = _notes, Style = (Style)FindResource("PanelScroll"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(Visuals.Card(scroll));
        KeyDown += (_,e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Present(initial);
        void AddDocked(UIElement item, System.Windows.Controls.Dock side) { DockPanel.SetDock(item, side); panel.Children.Add(item); }
    }

    private void Primary()
    {
        if (_snapshot.State is UpdateState.Downloading or UpdateState.Verifying) Cancel?.Invoke();
        else if (_snapshot.State == UpdateState.Available)
        {
            if (_snapshot.CanSelfUpdate) Install?.Invoke(); else OpenPage?.Invoke();
        }
        else Check?.Invoke();
    }

    private void SizeBar() => _fill.Width = _track.ActualWidth * Math.Clamp(_snapshot.Progress?.Percentage ?? 0, 0, 100) / 100;

    internal void Present(UpdateSnapshot value)
    {
        _snapshot = value;
        var release = value.Latest;
        Visuals.SetText(_versions, value.HasUpdate ? $"v{value.CurrentVersion}  →  v{release!.Version}" : $"v{value.CurrentVersion}");
        var date = release?.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var size = release?.AssetSizeBytes is long bytes ? $"{bytes / 1048576d:F1} MB" : null;
        Visuals.SetText(_meta, string.Join(" · ", new[] { date, size }.Where(s => s != null)));
        _meta.Visibility = _meta.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Visuals.SetText(_notes, string.IsNullOrWhiteSpace(release?.ReleaseNotes) ? "本次发布未提供更新说明" : release.ReleaseNotes);
        string status = value.Summary;
        if (!value.Busy && value.SelfUpdateUnavailableReason != null) status += "\n" + value.SelfUpdateUnavailableReason;
        if (value.Progress is { } p)
            status += p.TotalBytes is long total ? $"  {p.Percentage:F0}% · {p.BytesReceived / 1048576d:F1} / {total / 1048576d:F1} MB" : $"  {p.BytesReceived / 1048576d:F1} MB";
        Visuals.SetText(_status, status);
        _track.Visibility = value.Busy ? Visibility.Visible : Visibility.Collapsed;
        SizeBar();
        _skip.Visibility = value.State == UpdateState.Available ? Visibility.Visible : Visibility.Collapsed;
        _page.Visibility = value.State == UpdateState.Available && !value.CanSelfUpdate ? Visibility.Collapsed : Visibility.Visible;
        var action = value.State switch {
            UpdateState.Available => value.CanSelfUpdate ? "立即更新并重启" : "打开 GitHub 下载页",
            UpdateState.Downloading => "取消下载", UpdateState.Checking => "正在检查…",
            UpdateState.Installing => "准备重启…", UpdateState.Verifying => "取消更新", _ => "重新检查" };
        Visuals.SetText(_primaryLabel, action);
        AutomationProperties.SetName(_primary, action);
        _primary.IsEnabled = !value.Busy || value.State is UpdateState.Downloading or UpdateState.Verifying;
    }
}
