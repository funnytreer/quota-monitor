using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace QuotaMonitor;

internal sealed class UpdateService : IDisposable
{
    internal const string RepoPath = "/funnytreer/quota-monitor/releases";
    internal const string ReleasesPageUrl = "https://github.com" + RepoPath;
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos" + RepoPath + "/latest";
    internal readonly HttpClient Client;
    private readonly AppVersion _current;
    private EntityTagHeaderValue? _etag;
    private UpdateReleaseInfo? _cached;

    internal UpdateService(HttpMessageHandler? handler = null, AppVersion? current = null)
    {
        _current = current ?? AppVersion.Current();
        Client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        Client.DefaultRequestHeaders.UserAgent.ParseAdd($"QuotaMonitor/{_current}");
    }

    private static bool Secure(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
        && uri.UserInfo.Length == 0;

    internal static bool IsReleasePage(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && Secure(u)
        && u.Host == "github.com" && (u.AbsolutePath == RepoPath || u.AbsolutePath.StartsWith(RepoPath + "/", StringComparison.Ordinal));

    internal static bool IsAssetUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && Secure(u)
        && ((u.Host == "github.com" && u.AbsolutePath.StartsWith(RepoPath + "/download/", StringComparison.Ordinal))
            || u.Host is "objects.githubusercontent.com" or "release-assets.githubusercontent.com");

    internal async Task<HttpResponseMessage> OpenAssetAsync(string url, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            if (!IsAssetUrl(url)) throw new InvalidDataException("下载链接不在 GitHub 发布域名范围内");
            var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri next)
                    url = new Uri(new Uri(url), next).AbsoluteUri;
                else response.EnsureSuccessStatusCode();
            }
        }
        throw new InvalidDataException("下载链接重定向次数过多");
    }

    internal async Task<UpdateSnapshot> CheckAsync(bool manual, CancellationToken token)
    {
        var now = DateTimeOffset.Now;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (_etag != null) request.Headers.IfNoneMatch.Add(_etag);
            using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _etag = null;
                _cached = null;
                return new(UpdateState.UpToDate, _current, CheckedAt: now,
                    ErrorMessage: manual ? "当前仓库尚未发布正式版本，可在发布页查看源码更新" : null);
            }
            if ((int)response.StatusCode is 403 or 429)
                return new(UpdateState.Error, _current, ErrorMessage: "GitHub API 请求过于频繁，请稍后重试或前往发布页查看",
                    CheckedAt: now, RetryAfter: RateLimitDelay(response.Headers, now));
            if (response.StatusCode != HttpStatusCode.NotModified || _etag == null)
            {
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                var latest = json.RootElement;
                if (AppVersion.TryParse(latest.GetProperty("tag_name").GetString(), out _))
                {
                    _cached = Parse(latest);
                    _etag = response.Headers.ETag;
                }
                else
                {
                    // A desktop-* or Mac release can be marked latest in the shared repository.
                    // Its ETag says nothing about changes to the Windows release list.
                    _etag = null;
                    _cached = await FindWindowsReleaseAsync(token).ConfigureAwait(false);
                }
            }
            var newer = _cached != null && _cached.Version.CompareTo(_current) > 0;
            return new(newer ? UpdateState.Available : UpdateState.UpToDate, _current, _cached, CheckedAt: now);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new(UpdateState.Error, _current, ErrorMessage: "连接 GitHub 超时，请稍后重试", CheckedAt: now); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException or InvalidDataException)
        { return new(UpdateState.Error, _current, ErrorMessage: "无法读取 GitHub 发布信息，请稍后重试或前往下载页", CheckedAt: now); }
    }

    private async Task<UpdateReleaseInfo?> FindWindowsReleaseAsync(CancellationToken token)
    {
        using var response = await Client.GetAsync("https://api.github.com/repos" + RepoPath + "?per_page=30", token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var list = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        UpdateReleaseInfo? best = null;
        foreach (var item in list.RootElement.EnumerateArray())
        {
            if (!AppVersion.TryParse(item.GetProperty("tag_name").GetString(), out var version) ||
                (best != null && version.CompareTo(best.Version) <= 0)) continue;
            if (Parse(item) is { AssetDownloadUrl: not null } windows) best = windows;
        }
        return best;
    }

    private static TimeSpan RateLimitDelay(HttpResponseHeaders headers, DateTimeOffset now)
    {
        var delay = headers.RetryAfter?.Delta ?? headers.RetryAfter?.Date - now;
        if (headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out var seconds)
            && seconds > now.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds) - now;
            if (delay == null || reset > delay) delay = reset;
        }
        return delay ?? TimeSpan.FromHours(1);
    }

    private static UpdateReleaseInfo? Parse(JsonElement json)
    {
        if (json.GetProperty("draft").GetBoolean() || json.GetProperty("prerelease").GetBoolean()) return null;
        var tag = json.GetProperty("tag_name").GetString();
        if (!AppVersion.TryParse(tag, out var version)) throw new InvalidDataException("发布版本无效");
        if (version.PreRelease != null) return null;
        var page = json.GetProperty("html_url").GetString();
        if (!IsReleasePage(page)) throw new InvalidDataException("发布页地址无效");
        string expected = $"QuotaMonitor-win-x64-v{version}.zip";
        string? name = null, zip = null, sums = null;
        long? size = null;
        foreach (var a in json.GetProperty("assets").EnumerateArray())
        {
            var file = a.GetProperty("name").GetString();
            bool package = expected.Equals(file, StringComparison.OrdinalIgnoreCase);
            if (!package && file != "SHA256SUMS.txt") continue;
            var link = a.GetProperty("browser_download_url").GetString();
            if (!IsAssetUrl(link)) throw new InvalidDataException("发布文件地址无效");
            if (package)
            {
                if (zip != null) throw new InvalidDataException("重复的安装包");
                name = file; zip = link;
                size = a.TryGetProperty("size", out var bytes) && bytes.TryGetInt64(out long length) ? length : null;
            }
            else if (sums == null) sums = link;
            else throw new InvalidDataException("重复的校验文件");
        }
        string? Field(string key) => json.TryGetProperty(key, out var value) ? value.GetString() : null;
        return new(version, tag!, Field("name") ?? tag!, Field("body") ?? "",
            DateTimeOffset.TryParse(Field("published_at"), out var at) ? at : null, page!, name, zip, size, sums);
    }

    public void Dispose() => Client.Dispose();
}
