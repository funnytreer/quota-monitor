using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace QuotaMonitor.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    public void Dispose()
    {
        // The short-lived smoke executable can still be releasing its image mapping.
        for (int attempt = 0; ; attempt++)
        {
            try { _temp.Delete(true); return; }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException)
            { Thread.Sleep(100); }
        }
    }
    private const string FileName = "QuotaMonitor-win-x64-v1.2.0.zip";
    private const string Download = UpdateService.ReleasesPageUrl + "/download/v1.2.0/";
    private static UpdateReleaseInfo Release => new(new(1,2,0), "v1.2.0", "", "", null, UpdateService.ReleasesPageUrl,
        FileName, Download + FileName, null, Download + "SHA256SUMS.txt");

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request));
    }

    [Theory]
    [InlineData("v1.2.0", "1.2", 0)]
    [InlineData("1.2.0.0", "1.2.0+git", 0)]
    [InlineData("1.2.0-beta.1", "1.2.0", -1)]
    [InlineData("1.2.0-beta.11", "1.2.0-beta.2", 1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    public void VersionPrecedence(string left, string right, int order)
    {
        Assert.True(AppVersion.TryParse(left, out var a) && AppVersion.TryParse(right, out _));
        AppVersion.TryParse(right, out var b);
        Assert.Equal(order, Math.Sign(a.CompareTo(b)));
    }

    private static HttpResponseMessage Metadata(bool draft = false, bool preview = false, string? asset = null) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
            draft, prerelease = preview, tag_name = "v1.2.0", html_url = UpdateService.ReleasesPageUrl + "/tag/v1.2.0",
            assets = new[] { new { name = FileName, browser_download_url = asset ?? Download + FileName },
                new { name = "SHA256SUMS.txt", browser_download_url = Download + "SHA256SUMS.txt" } }
        })) };

    [Fact]
    public async Task ConditionalCheckUsesValidatedCachedRelease()
    {
        int calls = 0;
        using var service = new UpdateService(new Handler(request =>
        {
            Assert.NotEmpty(request.Headers.UserAgent);
            Assert.Equal(UpdateService.LatestReleaseApiUrl, request.RequestUri!.AbsoluteUri);
            if (calls++ != 0)
            {
                Assert.Equal("\"tag\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                return new(HttpStatusCode.NotModified);
            }
            var response = Metadata();
            response.Headers.ETag = new EntityTagHeaderValue("\"tag\"");
            return response;
        }), new(1,0,0));
        var first = await service.CheckAsync(false, default);
        var second = await service.CheckAsync(true, default);
        Assert.Equal(UpdateState.Available, second.State);
        Assert.Same(first.Latest, second.Latest);
        Assert.Equal(Download + FileName, second.Latest!.AssetDownloadUrl);
    }

    [Fact]
    public async Task WindowsUpdateRemainsVisibleAfterADesktopRelease()
    {
        const string desktop = """{"tag_name":"desktop-2026.11.29-r2"}""";
        using var windows = Metadata();
        var list = "[" + desktop + "," + await windows.Content.ReadAsStringAsync() + "]";
        using var service = new UpdateService(new Handler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == UpdateService.LatestReleaseApiUrl)
                return new(HttpStatusCode.OK) { Content = new StringContent(desktop) };
            Assert.Equal("https://api.github.com/repos/funnytreer/quota-monitor/releases?per_page=30", url);
            return new(HttpStatusCode.OK) { Content = new StringContent(list) };
        }), new(1,0,0));
        var result = await service.CheckAsync(false, default);
        Assert.Equal(UpdateState.Available, result.State);
        Assert.Equal(Download + FileName, result.Latest!.AssetDownloadUrl);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    public async Task FriendlyHttpErrors(int code, bool current)
    {
        using var service = new UpdateService(new Handler(_ => new((HttpStatusCode)code)));
        var snapshot = await service.CheckAsync(true, default);
        Assert.Equal(current ? UpdateState.UpToDate : UpdateState.Error, snapshot.State);
        Assert.NotNull(snapshot.ErrorMessage);
    }

    [Fact]
    public async Task FailedChecksRetryAfterRestartAndResetBackoffOnSuccess()
    {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_temp.FullName, "prefs.json");
        var previous = now.AddDays(-1);
        var prefs = new Preferences { LastUpdateCheckAt = previous };
        using var service = new UpdateService(new Handler(_ => throw new HttpRequestException("offline")));
        var error = await service.CheckAsync(false, default);
        Assert.Equal(UpdateState.Error, error.State);
        foreach (int delay in new[] { 5, 15, 30, 60, 60 })
        {
            error.RecordCheck(prefs, now);
            prefs.Save(path);
            prefs = Preferences.Load(path);
            Assert.Equal(previous, prefs.LastUpdateCheckAt);
            Assert.False(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddMinutes(delay).AddSeconds(-1)));
            Assert.True(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddMinutes(delay)));
            now = now.AddMinutes(delay);
        }
        new UpdateSnapshot(UpdateState.UpToDate, new(1, 0, 0), CheckedAt: now).RecordCheck(prefs, now);
        Assert.Null(prefs.NextUpdateRetryAt);
        Assert.Equal(0, prefs.UpdateCheckFailures);
        Assert.False(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddHours(11)));
        Assert.True(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddHours(12)));
    }

    [Theory]
    [InlineData(403, false)]
    [InlineData(429, true)]
    public async Task AutomaticRetryHonorsRateLimitHeaders(int code, bool relative)
    {
        var now = DateTimeOffset.UtcNow;
        var prefs = new Preferences();
        using var service = new UpdateService(new Handler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)code);
            if (relative) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(45));
            else response.Headers.Add("X-RateLimit-Reset", now.AddMinutes(45).ToUnixTimeSeconds().ToString());
            return response;
        }));
        var snapshot = await service.CheckAsync(false, default);
        snapshot.RecordCheck(prefs, now);
        Assert.False(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddMinutes(44)));
        Assert.True(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddMinutes(46)));
        prefs.AutoCheckUpdates = false;
        Assert.False(UpdateSnapshot.IsAutoCheckDue(prefs, now.AddDays(1)));
    }

    [Fact]
    public async Task RejectsUntrustedUrlsAndSkipsPreviewReleases()
    {
        foreach (var response in new Func<HttpResponseMessage>[] { () => Metadata(true), () => Metadata(preview:true),
                     () => Metadata(asset:"https://github.com.evil.test/file.zip") })
        {
            using var service = new UpdateService(new Handler(_ => response()));
            Assert.Null((await service.CheckAsync(true, default)).Latest);
        }
        Assert.Equal("https://api.github.com/repos/funnytreer/quota-monitor/releases/latest", UpdateService.LatestReleaseApiUrl);
        Assert.False(UpdateService.IsReleasePage("https://github.com/funnytreer/quota-monitor-evil/releases"));
        Assert.False(UpdateService.IsReleasePage("https://github.com/funnytreer/quota-monitor-windows/releases"));
        Assert.False(UpdateService.IsAssetUrl("http://objects.githubusercontent.com/pkg"));
        using var redirected = new UpdateService(new Handler(_ => new(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri("https://other.test/path") } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => redirected.OpenAssetAsync(Download + FileName, default));
        using var timeout = new UpdateService(new Handler(_ => throw new TaskCanceledException()));
        Assert.Equal(UpdateState.Error, (await timeout.CheckAsync(false, default)).State);
    }

    [Theory]
    [InlineData("QuotaMonitor.exe", false, true)]
    [InlineData("wrapped/QuotaMonitor.exe", false, true)]
    [InlineData("QuotaMonitor.exe", true, false)]
    [InlineData("../outside.txt", false, false)]
    public async Task ChecksHashAndExtractionBeforeOfferingInstall(string entry, bool corrupt, bool valid)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        using (var file = zip.CreateEntry(entry).Open()) file.WriteByte(42);
        byte[] data = buffer.ToArray();
        var sum = corrupt ? new string('0',64) : Convert.ToHexString(SHA256.HashData(data));
        using var service = new UpdateService(new Handler(r => new(HttpStatusCode.OK) { Content =
            r.RequestUri!.AbsolutePath.EndsWith(".txt") ? new StringContent(sum + "  " + FileName) : new ByteArrayContent(data) }));
        var installer = new UpdateInstaller(service, _temp.FullName);
        var task = installer.PrepareAsync(Release, (_,_) => { }, default);
        if (valid) Assert.Equal(new byte[] {42}, File.ReadAllBytes(Path.Combine(await task, "QuotaMonitor.exe")));
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => task);
            Assert.Empty(_temp.GetFiles("*", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public void ChecksInstallLocationAndConsumesResultOnce()
    {
        string dir = _temp.FullName;
        Assert.False(UpdateInstaller.CheckSelfUpdateCapability("dotnet.exe", dir, Release).Allowed);
        Assert.False(UpdateInstaller.CheckSelfUpdateCapability("QuotaMonitor.exe", dir, Release with { ChecksumAssetUrl = null }).Allowed);
        var blocked = new DirectoryInfo(Path.Combine(dir, "not-writable"));
        File.WriteAllText(blocked.FullName, "");
        Assert.False(UpdateInstaller.CheckSelfUpdateCapability("QuotaMonitor.exe", blocked.FullName, Release).Allowed);
        Assert.True(UpdateInstaller.CheckSelfUpdateCapability("QuotaMonitor.exe", dir, Release).Allowed);
        File.WriteAllText(Path.Combine(dir, "QuotaMonitor.csproj"), "");
        Assert.False(UpdateInstaller.CheckSelfUpdateCapability("QuotaMonitor.exe", dir, Release).Allowed);
        var backup = Directory.CreateDirectory(Path.Combine(dir, "backup-old"));
        backup.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-5);
        var expected = new UpdateResultRecord(true, AppVersion.Current().ToString(), "1.0.0", null, DateTimeOffset.Now);
        File.WriteAllText(Path.Combine(dir, "last-update-result.json"), JsonSerializer.Serialize(expected));
        using var service = new UpdateService();
        var installer = new UpdateInstaller(service, dir);
        Assert.Equal(expected, installer.ConsumeResultAndClean());
        Assert.False(Directory.Exists(backup.FullName));
        Assert.Null(installer.ConsumeResultAndClean());
        File.WriteAllText(Path.Combine(dir, "last-update-result.json"), JsonSerializer.Serialize(expected with { TargetVersion = "0.0.0" }));
        Assert.False(installer.ConsumeResultAndClean()!.Success);
    }

    [Fact]
    public async Task CancelledDownloadRemovesPartialPackageAndStaging()
    {
        byte[] data = new byte[1024 * 1024];
        using var service = new UpdateService(new Handler(r => new(HttpStatusCode.OK) { Content =
            r.RequestUri!.AbsolutePath.EndsWith(".txt") ? new StringContent(Convert.ToHexString(SHA256.HashData(data)) + "\t" + FileName)
                : new ByteArrayContent(data) }));
        using var cancel = new CancellationTokenSource();
        var installer = new UpdateInstaller(service, _temp.FullName);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.PrepareAsync(Release, (state, progress) =>
        {
            if (state == UpdateState.Downloading && progress!.BytesReceived > 0) cancel.Cancel();
        }, cancel.Token));
        Assert.Empty(_temp.GetFiles("*", SearchOption.AllDirectories));
    }

    [Fact]
    public void PreferencesRetainUpdateChoicesAndSanitizeInvalidVersions()
    {
        string path = Path.Combine(_temp.FullName, "settings.json");
        File.WriteAllText(path, """{"AppearanceVersion":5}""");
        Assert.True(Preferences.Load(path).AutoCheckUpdates);
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        new Preferences { AutoCheckUpdates = false, SkippedUpdateVersion = "v1.2.3", LastNotifiedUpdateVersion = "bad",
            LastUpdateCheckAt = at }.Save(path);
        var p = Preferences.Load(path);
        Assert.False(p.AutoCheckUpdates);
        Assert.Equal(5, p.AppearanceVersion);
        Assert.Equal("1.2.3", p.SkippedUpdateVersion);
        Assert.Null(p.LastNotifiedUpdateVersion);
        Assert.Equal(at, p.LastUpdateCheckAt);
    }

    [Fact]
    public void FallsBackWhenCurrentUserCannotCreateFilesInInstallDirectory()
    {
        var dir = _temp.CreateSubdirectory("read-only");
        var acl = dir.GetAccessControl();
        var restricted = dir.GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        restricted.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
        try
        {
            dir.SetAccessControl(restricted);
            var capability = UpdateInstaller.CheckSelfUpdateCapability("QuotaMonitor.exe", dir.FullName, Release);
            Assert.False(capability.Allowed);
            Assert.Contains("写入", capability.Reason);
        }
        finally { dir.SetAccessControl(acl); }
    }

    [Fact]
    public void AutomaticChecksRespectCooldownSkippedVersionQuietHoursAndPriorNotification()
    {
        var noon = new DateTimeOffset(DateTime.Today.AddHours(12));
        var p = new Preferences { LastUpdateCheckAt = noon, QuietHoursEnabled = true, QuietStart = "23:00", QuietEnd = "08:00" };
        var available = new UpdateSnapshot(UpdateState.Available, new(1,0,0), Release);
        Assert.False(UpdateSnapshot.IsAutoCheckDue(p, noon.AddHours(11)));
        Assert.True(UpdateSnapshot.IsAutoCheckDue(p, noon.AddHours(12)));
        Assert.False(available.ShouldNotify(p, noon.AddHours(12)));
        Assert.True(available.ShouldNotify(p, noon));
        p.LastNotifiedUpdateVersion = "1.2.0";
        Assert.False(available.ShouldNotify(p, noon));
        p.LastNotifiedUpdateVersion = null;
        p.SkippedUpdateVersion = "1.2.0";
        Assert.Null(available.HighlightedVersion(p));
        Assert.False(available.ShouldNotify(p, noon));
        Assert.True(available.HasUpdate);
        p.AutoCheckUpdates = false;
        Assert.False(UpdateSnapshot.IsAutoCheckDue(p, noon.AddDays(1)));
    }

    [Fact]
    public async Task StartupAcknowledgmentIsBoundToAttemptAndVersionAndWaitsForCommit()
    {
        var ticket = Guid.NewGuid().ToString("N");
        string prefix = $@"Local\QuotaMonitor.Update.{ticket}.1.2.0";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".Ready");
        using var committed = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".Committed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.False(UpdateInstaller.ConfirmStartup(ticket, new(1, 1, 0), timeout.Token));
        Assert.False(UpdateInstaller.ConfirmStartup(Guid.NewGuid().ToString("N"), new(1, 2, 0), timeout.Token));
        Assert.False(ready.WaitOne(0));
        var confirmation = Task.Run(() => UpdateInstaller.ConfirmStartup(ticket, new(1, 2, 0), timeout.Token));
        Assert.True(ready.WaitOne(3000));
        Assert.False(confirmation.IsCompleted);
        committed.Set();
        Assert.True(await confirmation);
    }

    // Use an isolated Windows GUI executable so the real installer can exercise process exit,
    // hang, startup confirmation and old-version restart without touching the user's running app.
    private async Task BuildStartupProbe(string output)
    {
        var file = Path.Combine(_temp.FullName, "Probe.cs");
        File.WriteAllText(file, """
            using System.IO;
            using System.Threading;
            class Probe {
                static void Main(string[] args) {
                    if (args.Length == 0) { File.WriteAllText("restarted.txt", File.ReadAllText("app.dll")); return; }
                    if (args.Length != 2 || args[0] != "--update-start") return;
                    string mode = File.ReadAllText("mode.txt");
                    if (mode == "exit") return;
                    if (mode == "hang") { Thread.Sleep(15000); return; }
                    string prefix = @"Local\QuotaMonitor.Update." + args[1] + ".1.2.0";
                    using (var ready = EventWaitHandle.OpenExisting(prefix + ".Ready"))
                    using (var committed = EventWaitHandle.OpenExisting(prefix + ".Committed")) {
                        ready.Set();
                        if (mode == "crash") return;
                        if (committed.WaitOne(8000)) File.WriteAllText("restarted.txt", File.ReadAllText("app.dll"));
                    }
                }
            }
            """);
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        var start = new ProcessStartInfo(compiler)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string arg in new[] { "/nologo", "/target:winexe", "/out:" + output, file }) start.ArgumentList.Add(arg);
        using var build = Process.Start(start)!;
        var messages = await build.StandardOutput.ReadToEndAsync();
        await build.WaitForExitAsync();
        Assert.True(build.ExitCode == 0, messages);
    }

    [Theory]
    [InlineData("healthy", null)]
    [InlineData("locked", null)]
    [InlineData("exit", "exited before startup")]
    [InlineData("crash", "exited immediately")]
    [InlineData("hang", "Timed out")]
    public async Task HelperUpgradesOrRollsBackWithoutRemovingUserFiles(string mode, string? failure)
    {
        var install = _temp.CreateSubdirectory("portable app").FullName;
        var stage = _temp.CreateSubdirectory("staging").FullName;
        bool success = mode == "healthy";
        await BuildStartupProbe(Path.Combine(install, "QuotaMonitor.exe"));
        File.Copy(Path.Combine(install, "QuotaMonitor.exe"), Path.Combine(stage, "QuotaMonitor.exe"));
        File.WriteAllText(Path.Combine(install, "mode.txt"), mode);
        File.WriteAllText(Path.Combine(install, "keep.txt"), "personal");
        File.WriteAllText(Path.Combine(install, "app.dll"), "old");
        File.WriteAllText(Path.Combine(install, "retired.dll"), "obsolete");
        File.WriteAllText(Path.Combine(install, ".update-manifest.txt"), "QuotaMonitor.exe\napp.dll\nretired.dll\n");
        File.WriteAllText(Path.Combine(stage, "app.dll"), "new");
        File.WriteAllText(Path.Combine(stage, "added.dll"), "addition");
        var script = Path.Combine(_temp.FullName, "apply-update.ps1");
        using (var resource = typeof(UpdateInstaller).Assembly.GetManifestResourceStream("QuotaMonitor.ApplyUpdate")!)
        using (var dest = File.Create(script)) resource.CopyTo(dest);
        var result = Path.Combine(_temp.FullName, "last-update-result.json");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,
            "-TargetPid",int.MaxValue.ToString(),"-SourceDir",stage,"-InstallDir",install,"-BackupDir",Path.Combine(_temp.FullName,"backup"),
            "-ResultFile",result,"-NewVersion","1.2.0","-PreviousVersion","1.0.0",
            "-StartupTimeoutMs",mode == "hang" ? "1200" : "10000" }) start.ArgumentList.Add(arg);
        using var locked = mode == "locked" ? File.Open(Path.Combine(install,"retired.dll"), FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(File.Exists(result), await process.StandardError.ReadToEndAsync());
        var record = JsonSerializer.Deserialize<UpdateResultRecord>(File.ReadAllText(result))!;
        Assert.True(record.Success == success, record.ErrorMessage);
        Assert.Equal(success ? 0 : 1, process.ExitCode);
        if (failure != null) Assert.Contains(failure, record.ErrorMessage);
        Assert.Equal("personal", File.ReadAllText(Path.Combine(install,"keep.txt")));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(_temp.FullName,"backup","keep.txt")));
        var actual = File.ReadAllText(Path.Combine(install,"app.dll"));
        Assert.True(actual == (success ? "new" : "old"), $"app.dll={actual}. {record.ErrorMessage}");
        Assert.Equal(!success, File.Exists(Path.Combine(install,"retired.dll")));
        Assert.Equal(success, File.Exists(Path.Combine(install,"added.dll")));
        Assert.Equal(!success, File.ReadAllText(Path.Combine(install,".update-manifest.txt")).Contains("retired.dll"));
        var restarted = Path.Combine(install, "restarted.txt");
        for (int i = 0; i < 100 && !File.Exists(restarted); i++) await Task.Delay(50);
        Assert.Equal(actual, File.ReadAllText(restarted));
    }
}
