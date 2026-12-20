using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuotaMonitor;

internal sealed class UpdateInstaller(UpdateService service, string updatesDirectory)
{
    private const long MaxPackage = 512L * 1024 * 1024;
    internal static (bool Allowed, string? Reason) CheckSelfUpdateCapability(string? processPath, string? appDir,
        UpdateReleaseInfo? release = null)
    {
        if (string.IsNullOrEmpty(appDir) || !string.Equals(Path.GetFileName(processPath), "QuotaMonitor.exe", StringComparison.OrdinalIgnoreCase))
            return (false, "当前以源码或开发模式运行，请前往 GitHub 下载发布包");
        var dir = new DirectoryInfo(appDir);
        var data = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuotaMonitor"));
        var install = Path.TrimEndingDirectorySeparator(dir.FullName);
        if (data.Equals(install, StringComparison.OrdinalIgnoreCase) || data.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || install.StartsWith(data + Path.DirectorySeparatorChar + "Updates" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return (false, "请将便携包解压至单独的程序目录后更新");
        for (var parent = dir; parent != null; parent = parent.Parent)
            if (File.Exists(Path.Combine(parent.FullName, "QuotaMonitor.csproj")))
                return (false, "当前以源码或开发模式运行，请使用 git pull 或前往 GitHub 下载发布包");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return (false, "当前进程不适用 x64 安装包，请前往发布页选择版本");
        if (release != null && (!UpdateService.IsAssetUrl(release.AssetDownloadUrl) || !UpdateService.IsAssetUrl(release.ChecksumAssetUrl)
            || !string.Equals(release.AssetName, $"QuotaMonitor-win-x64-v{release.Version}.zip", StringComparison.OrdinalIgnoreCase)))
            return (false, "该版本未附带完整校验包，请前往 GitHub 下载页手动更新");
        try
        {
            if (!dir.Exists || dir.Parent == null) throw new IOException();
            for (var ancestor = dir; ancestor != null; ancestor = ancestor.Parent)
                if (ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            using var probe = new FileStream(Path.Combine(appDir, $".write-probe-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (false, "当前安装目录不可安全写入，请前往 GitHub 下载页手动更新"); }
        return (true, null);
    }

    internal async Task<string> PrepareAsync(UpdateReleaseInfo release, Action<UpdateState, UpdateProgress?> report,
        CancellationToken token)
    {
        var expectedName = $"QuotaMonitor-win-x64-v{release.Version}.zip";
        if (release.Version.PreRelease != null || !expectedName.Equals(release.AssetName, StringComparison.OrdinalIgnoreCase)
            || !UpdateService.IsAssetUrl(release.ChecksumAssetUrl) || !UpdateService.IsAssetUrl(release.AssetDownloadUrl))
            throw new InvalidDataException("发布资产不完整");
        var versionDir = Path.Combine(updatesDirectory, release.Version.ToString());
        var attempt = Path.Combine(versionDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(attempt);
        var part = Path.Combine(attempt, "package.zip.part");
        var package = Path.Combine(attempt, "package.zip");
        try
        {
            using var sumsResponse = await service.OpenAssetAsync(release.ChecksumAssetUrl!, token);
            using var sums = new MemoryStream();
            await DownloadAsync(sumsResponse, sums, 128 * 1024, null, null, token);
            var matches = Encoding.UTF8.GetString(sums.ToArray()).TrimStart('\uFEFF').Split('\n')
                .Select(line => Regex.Match(line.TrimEnd('\r'), @"^([A-Fa-f0-9]{64})[ \t]+\*?(.+)$"))
                .Where(m => m.Success && expectedName.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1) throw new InvalidDataException("校验清单没有唯一匹配的安装包");
            using var response = await service.OpenAssetAsync(release.AssetDownloadUrl!, token);
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await DownloadAsync(response, output, MaxPackage, release.AssetSizeBytes,
                    p => report(UpdateState.Downloading, p), token);
            File.Move(part, package);
            report(UpdateState.Verifying, null);
            await using var input = File.OpenRead(package);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] block = new byte[81920];
            int count;
            var clock = Stopwatch.StartNew();
            while ((count = await input.ReadAsync(block, token)) != 0)
            {
                sha.AppendData(block, 0, count);
                if (clock.ElapsedMilliseconds >= 100 || input.Position == input.Length)
                {
                    report(UpdateState.Verifying, new(input.Position, input.Length, 100d * input.Position / input.Length));
                    clock.Restart();
                }
            }
            var actual = sha.GetHashAndReset();
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(matches[0].Groups[1].Value)))
                throw new InvalidDataException("安装包完整性校验失败");
            input.Position = 0;
            var staging = Path.Combine(attempt, "staging");
            Directory.CreateDirectory(staging);
            return await ExtractAsync(input, staging, token);
        }
        catch
        {
            Directory.Delete(attempt, true);
            throw;
        }
    }

    private static async Task DownloadAsync(HttpResponseMessage response, Stream output, long limit, long? declared,
        Action<UpdateProgress>? progress, CancellationToken token)
    {
        var total = declared ?? response.Content.Headers.ContentLength;
        if (total > limit || total < 0) throw new InvalidDataException("发布文件大小异常");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[81920];
        long received = 0;
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            int count = await input.ReadAsync(buffer, timeout.Token);
            if (count == 0) break;
            received += count;
            if (received > limit || received > total) throw new InvalidDataException("下载内容超过声明大小");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            if (clock.ElapsedMilliseconds >= 100) { Report(); clock.Restart(); }
        }
        if (total.HasValue && received != total) throw new InvalidDataException("安装包下载不完整");
        Report();
        void Report() => progress?.Invoke(new(received, total, total > 0 ? 100d * received / total : null));
    }

    internal static async Task<string> ExtractAsync(Stream input, string staging, CancellationToken token)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging)) + Path.DirectorySeparatorChar;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 20000) throw new InvalidDataException("压缩包文件过多");
        long remaining = 2L * 1024 * 1024 * 1024;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = entry.FullName.Replace('\\','/');
            bool directory = path.EndsWith('/');
            var components = (directory ? path[..^1] : path).Split('/');
            if (components.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase))
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("安装包包含不安全的文件路径");
            var dest = Path.GetFullPath(Path.Combine(root, path));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase) || entry.Length > remaining)
                throw new InvalidDataException("安装包路径或大小异常");
            remaining -= entry.Length;
            if (directory) { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var source = entry.Open();
            await using var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            long written = 0;
            byte[] buffer = new byte[81920];
            int count;
            while ((count = await source.ReadAsync(buffer, token)) != 0)
            {
                written += count;
                if (written > entry.Length) throw new InvalidDataException("解压文件超出声明大小");
                await file.WriteAsync(buffer.AsMemory(0, count), token);
            }
            if (written != entry.Length) throw new InvalidDataException("解压文件不完整");
        }
        if (!File.Exists(Path.Combine(staging, "QuotaMonitor.exe")))
        {
            var nested = Directory.GetFileSystemEntries(staging);
            if (nested.Length != 1 || !File.Exists(Path.Combine(nested[0], "QuotaMonitor.exe")))
                throw new InvalidDataException("安装包缺少 QuotaMonitor.exe");
            // Move the verified directory as a unit (it may contain a file named like its parent).
            var sibling = Path.Combine(Path.GetDirectoryName(staging)!, "unwrapped-" + Guid.NewGuid().ToString("N"));
            Directory.Move(nested[0], sibling);
            Directory.Delete(staging);
            Directory.Move(sibling, staging);
        }
        return staging;
    }

    internal void Launch(string staging, UpdateReleaseInfo release)
    {
        var appDir = AppContext.BaseDirectory;
        var capability = CheckSelfUpdateCapability(Environment.ProcessPath, appDir, release);
        if (!capability.Allowed) throw new IOException(capability.Reason);
        var attempt = Directory.GetParent(staging)!.FullName;
        var script = Path.Combine(attempt, "apply-update.ps1");
        using var content = typeof(UpdateInstaller).Assembly.GetManifestResourceStream("QuotaMonitor.ApplyUpdate")!;
        using var reader = new StreamReader(content);
        File.WriteAllText(script, reader.ReadToEnd(), new UTF8Encoding(true));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = attempt };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
            "-File", script, "-TargetPid", Environment.ProcessId.ToString(), "-SourceDir", staging, "-InstallDir", Path.TrimEndingDirectorySeparator(appDir),
            "-BackupDir", Path.Combine(updatesDirectory, $"backup-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"),
            "-ResultFile", Path.Combine(updatesDirectory, "last-update-result.json"), "-NewVersion", release.Version.ToString(),
            "-PreviousVersion", AppVersion.Current().ToString() }) start.ArgumentList.Add(arg);
        using var helper = Process.Start(start) ?? throw new IOException("无法启动更新助手");
    }

    internal static bool ConfirmStartup(string ticket, AppVersion version, CancellationToken token)
    {
        if (!Guid.TryParseExact(ticket, "N", out var id)) return false;
        string prefix = $@"Local\QuotaMonitor.Update.{id:N}.{version}";
        try
        {
            using var ready = EventWaitHandle.OpenExisting(prefix + ".Ready");
            using var committed = EventWaitHandle.OpenExisting(prefix + ".Committed");
            if (token.IsCancellationRequested) return false;
            ready.Set();
            // The helper writes the result before waking us, so it cannot be consumed too early.
            return WaitHandle.WaitAny([committed, token.WaitHandle], TimeSpan.FromSeconds(25)) == 0;
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            Trace.TraceWarning(e.Message);
            return false;
        }
    }

    internal UpdateResultRecord? ConsumeResultAndClean()
    {
        if (!Directory.Exists(updatesDirectory)) return null;
        string path = Path.Combine(updatesDirectory, "last-update-result.json");
        UpdateResultRecord? result = null;
        if (File.Exists(path))
        {
            try { result = JsonSerializer.Deserialize<UpdateResultRecord>(File.ReadAllText(path)); }
            catch (JsonException) { }
            if (result?.Success == true && result.TargetVersion != AppVersion.Current().ToString())
                result = result with { Success = false, ErrorMessage = "启动版本与目标版本不一致" };
            File.Delete(path);
        }
        foreach (var dir in new DirectoryInfo(updatesDirectory).EnumerateDirectories())
        {
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (!AppVersion.TryParse(dir.Name, out _) && !dir.Name.StartsWith("backup-", StringComparison.Ordinal)) continue;
            var marker = Path.Combine(dir.FullName, ".completed");
            if (result?.Success == true && dir.Name == result.TargetVersion)
                File.WriteAllText(marker, result.TargetVersion);
            if (dir.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-3) ||
                (File.Exists(marker) && dir.Name != AppVersion.Current().ToString()))
                try { dir.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return result;
    }
}
