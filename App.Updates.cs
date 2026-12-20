using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace QuotaMonitor;

public partial class App
{
    private readonly UpdateService _updates = new();
    private readonly SemaphoreSlim _updateGate = new(1);
    private UpdateSnapshot _updateState = new(UpdateState.Idle, AppVersion.Current());
    private UpdateInstaller? _installer;
    private UpdateWindow? _updateWindow;
    private CancellationTokenSource? _download;
    private bool _updatesReady, _notifyPending;
    private string? _installResult;

    private async Task InitializeUpdatesAsync()
    {
        _installer = new(_updates, Path.Combine(Path.GetDirectoryName(_settingsPath)!, "Updates"));
        var location = UpdateInstaller.CheckSelfUpdateCapability(Environment.ProcessPath, AppContext.BaseDirectory);
        SetUpdate(_updateState with { CheckedAt = _preferences.LastUpdateCheckAt, SelfUpdateUnavailableReason = location.Reason });
        try
        {
            var result = await Task.Run(_installer.ConsumeResultAndClean);
            if (_exiting) return;
            if (result != null)
            {
                _installResult = result.Success ? $"已更新至 v{result.TargetVersion}" : $"升级至 v{result.TargetVersion} 失败：{result.ErrorMessage}";
                if (!result.Success) SetUpdate(_updateState with { State = UpdateState.Error, ErrorMessage = _installResult });
                if (!AlertEngine.IsQuiet(_preferences, TimeOnly.FromDateTime(DateTime.Now)))
                    _notifications?.Show("额度监控器 · 软件更新", result.Success ? _installResult : "升级失败，请查看详情或从发布页手动下载。",
                        !result.Success, OpenUpdateWindow);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning(e.Message); }
        try { await Task.Delay(TimeSpan.FromSeconds(10), _exited.Token); }
        catch (OperationCanceledException) { return; }
        _updatesReady = true;
        OnUpdateClock();
    }

    private void OnUpdateClock()
    {
        if (!_updatesReady || _exiting || !_preferences.AutoCheckUpdates) return;
        if (_notifyPending) NotifyAvailableUpdate();
        if (UpdateSnapshot.IsAutoCheckDue(_preferences, DateTimeOffset.Now))
            _ = CheckForUpdateAsync(false);
    }

    private string? HighlightedVersion => _updateState.HighlightedVersion(_preferences);

    private void SetUpdate(UpdateSnapshot value)
    {
        if (_exiting) return;
        _updateState = value;
        _settings?.PresentUpdate(value);
        _updateWindow?.Present(value);
        _details?.PresentUpdate(HighlightedVersion);
        _trayMenu?.PresentUpdate(HighlightedVersion);
    }

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_exiting || !await _updateGate.WaitAsync(0)) return;
        try
        {
            SetUpdate(_updateState with { State = UpdateState.Checking, ErrorMessage = null, Progress = null });
            var state = await _updates.CheckAsync(manual, _exited.Token);
            if (_exiting) return;
            var capability = UpdateInstaller.CheckSelfUpdateCapability(Environment.ProcessPath, AppContext.BaseDirectory, state.Latest);
            state = state with { CanSelfUpdate = state.HasUpdate && capability.Allowed, SelfUpdateUnavailableReason = capability.Reason };
            state.RecordCheck(_preferences, DateTimeOffset.Now);
            SetUpdate(state);
            _notifyPending = !manual && HighlightedVersion != null;
            if (_notifyPending) NotifyAvailableUpdate();
            SavePreferences();
        }
        catch (OperationCanceledException) when (_exiting) { }
        finally { _updateGate.Release(); }
    }

    private void NotifyAvailableUpdate()
    {
        string? version = HighlightedVersion;
        if (!_preferences.AutoCheckUpdates || version == null || version == _preferences.LastNotifiedUpdateVersion)
        { _notifyPending = false; return; }
        if (!_updateState.ShouldNotify(_preferences, DateTimeOffset.Now)) return;
        _notifyPending = false;
        _notifications?.Show($"发现新版本 v{version}", "点击查看更新内容并一键升级。", false, OpenUpdateWindow);
        _preferences.LastNotifiedUpdateVersion = version;
        SavePreferences();
    }

    private void OpenUpdateFromTray()
    {
        if (HighlightedVersion != null || _updateState.Busy) OpenUpdateWindow();
        else ManualUpdateCheck();
    }

    private void ManualUpdateCheck()
    {
        OpenUpdateWindow();
        _ = CheckForUpdateAsync(true);
    }

    private void OpenUpdateWindow()
    {
        if (_exiting) return;
        if (_updateWindow == null)
        {
            var window = new UpdateWindow(_updateState);
            _updateWindow = window;
            window.Check += () => _ = CheckForUpdateAsync(true);
            window.OpenPage += () => OpenReleasePage(_updateState.Latest?.ReleasePageUrl);
            window.Cancel += () => _download?.Cancel();
            window.Install += () => _ = InstallUpdateAsync();
            window.Skip += () =>
            {
                if (!_updateState.HasUpdate || _updateState.Busy) return;
                _preferences.SkippedUpdateVersion = _updateState.Latest!.Version.ToString();
                SavePreferences();
                SetUpdate(_updateState);
                window.Close();
            };
            window.Closed += (_,_) => _updateWindow = null;
            window.Show();
        }
        _updateWindow.Activate();
    }

    private void OpenReleasePage(string? url)
    {
        try { Process.Start(new ProcessStartInfo(UpdateService.IsReleasePage(url) ? url! : UpdateService.ReleasesPageUrl) { UseShellExecute = true }); }
        catch (Win32Exception) { SetUpdate(_updateState with { ErrorMessage = "未能打开默认浏览器，请稍后重试" }); }
    }

    private async Task InstallUpdateAsync()
    {
        var available = _updateState;
        if (_installer == null || available.State != UpdateState.Available || !available.CanSelfUpdate
            || available.Latest is not { } release || !await _updateGate.WaitAsync(0)) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_exited.Token);
        _download = cancel;
        try
        {
            SetUpdate(available with { State = UpdateState.Downloading });
            var progress = new Progress<(UpdateState State, UpdateProgress? Progress)>(p =>
            {
                if (_download == cancel && !_exiting && !cancel.IsCancellationRequested && _updateState.State is UpdateState.Downloading or UpdateState.Verifying)
                    SetUpdate(available with { State = p.State, Progress = p.Progress });
            });
            var staging = await Task.Run(() => _installer.PrepareAsync(release,
                (s,p) => ((IProgress<(UpdateState, UpdateProgress?)>)progress).Report((s,p)), cancel.Token), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            SetUpdate(available with { State = UpdateState.Installing });
            _installer.Launch(staging, release);
            SavePreferences();
            ExitApp();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        { SetUpdate(available); }
        catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or Win32Exception or
            UnauthorizedAccessException or OperationCanceledException or NotSupportedException or ArgumentException)
        {
            SetUpdate(available with { State = UpdateState.Error, ErrorMessage = "升级未完成：" +
                (e is OperationCanceledException ? "下载超时" : e.Message) });
        }
        finally { _download = null; _updateGate.Release(); }
    }
}
