using System;

namespace QuotaMonitor;

internal enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Verifying, Installing, Error }

internal sealed record UpdateReleaseInfo(AppVersion Version, string TagName, string Title, string ReleaseNotes,
    DateTimeOffset? PublishedAt, string ReleasePageUrl, string? AssetName, string? AssetDownloadUrl,
    long? AssetSizeBytes, string? ChecksumAssetUrl);

internal sealed record UpdateProgress(long BytesReceived, long? TotalBytes, double? Percentage);

internal sealed record UpdateSnapshot(UpdateState State, AppVersion CurrentVersion, UpdateReleaseInfo? Latest = null,
    UpdateProgress? Progress = null, bool CanSelfUpdate = false, string? SelfUpdateUnavailableReason = null,
    string? ErrorMessage = null, DateTimeOffset? CheckedAt = null, TimeSpan? RetryAfter = null)
{
    public bool Busy => State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing;
    public bool HasUpdate => Latest != null && Latest.Version.CompareTo(CurrentVersion) > 0;
    public string? HighlightedVersion(Preferences preferences) =>
        HasUpdate && Latest!.Version.ToString() != preferences.SkippedUpdateVersion ? Latest.Version.ToString() : null;
    public bool ShouldNotify(Preferences preferences, DateTimeOffset now) =>
        preferences.AutoCheckUpdates && HighlightedVersion(preferences) is string version &&
        version != preferences.LastNotifiedUpdateVersion && !AlertEngine.IsQuiet(preferences, TimeOnly.FromDateTime(now.LocalDateTime));

    public static bool IsAutoCheckDue(Preferences preferences, DateTimeOffset now)
    {
        if (!preferences.AutoCheckUpdates) return false;
        if (preferences.NextUpdateRetryAt is { } retry) return now >= retry;
        return preferences.LastUpdateCheckAt is not {} last || now < last || now - last >= TimeSpan.FromHours(12);
    }

    public void RecordCheck(Preferences preferences, DateTimeOffset now)
    {
        if (State is UpdateState.Available or UpdateState.UpToDate)
        {
            preferences.LastUpdateCheckAt = CheckedAt ?? now;
            preferences.NextUpdateRetryAt = null;
            preferences.UpdateCheckFailures = 0;
        }
        else if (State == UpdateState.Error)
        {
            preferences.UpdateCheckFailures = Math.Min(4, preferences.UpdateCheckFailures + 1);
            int minutes = preferences.UpdateCheckFailures switch { 1 => 5, 2 => 15, 3 => 30, _ => 60 };
            var delay = Math.Clamp(RetryAfter?.TotalMinutes ?? minutes, minutes, 12 * 60);
            preferences.NextUpdateRetryAt = now.AddMinutes(delay);
        }
    }
    public string Summary => ErrorMessage ?? State switch
    {
        UpdateState.Available => $"发现新版本 v{Latest?.Version}", UpdateState.Checking => "正在检查…",
        UpdateState.UpToDate => "当前已是最新版本", UpdateState.Downloading => "正在下载安装包…",
        UpdateState.Verifying => "正在校验并解压…", UpdateState.Installing => "准备重启…", _ => "尚未检查"
    };
}

internal sealed record UpdateResultRecord(bool Success, string TargetVersion, string? PreviousVersion,
    string? ErrorMessage, DateTimeOffset RecordedAt);
