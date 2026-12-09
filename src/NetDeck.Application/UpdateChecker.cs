using System.Net.Http;
using System.Text.Json;
using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>可下载的更新产物；SHA-256 来自 GitHub 登记的摘要，下载后必须逐位一致。</summary>
public sealed record UpdateAsset(string Name, string DownloadUrl, long Size, string Sha256);

/// <summary>更新检查结果。Asset 为 null 表示发布页没有可校验的产物，只能手动下载。</summary>
public sealed record UpdateCheckResult(
    bool IsNewer, string LatestVersion, string ReleaseUrl, UpdateAsset? Asset = null);

/// <summary>
/// 手动更新检查：仅在用户点击“检查更新”时向 GitHub Releases 发起一次只读请求，
/// 不发送任何用户数据，不自动下载或安装。
/// </summary>
public static class UpdateChecker
{
    public const string LatestReleaseApi = "https://api.github.com/repos/enpiaohj/netdeck/releases/latest";

    /// <summary>解析“v0.2.0”“0.2.0-rc.1”形式的版本号；无法解析时返回 null。</summary>
    public static (int Major, int Minor, int Patch, bool IsPrerelease)? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-');
        var pre = dash >= 0;
        var core = pre ? s[..dash] : s;
        var parts = core.Split('.');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out var major) ||
            !int.TryParse(parts[1], out var minor) ||
            !int.TryParse(parts[2], out var patch))
            return null;
        return (major, minor, patch, pre);
    }

    /// <summary>latest 是否比 current 新；同一 X.Y.Z 时，正式版新于候选版 / 开发构建。</summary>
    public static bool IsNewer(string current, string latest)
    {
        if (ParseVersion(current) is not { } c || ParseVersion(latest) is not { } l) return false;
        var cmp = (l.Major, l.Minor, l.Patch).CompareTo((c.Major, c.Minor, c.Patch));
        if (cmp != 0) return cmp > 0;
        return c.IsPrerelease && !l.IsPrerelease;
    }

    /// <summary>解析 GitHub “latest release” 响应。</summary>
    public static UpdateCheckResult Parse(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (ParseVersion(tag) is null)
            throw new InvalidOperationException("响应中没有有效的版本号。");
        var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
        if (url is null || !url.StartsWith(NetDeckInfo.RepositoryUrl + "/", StringComparison.OrdinalIgnoreCase))
            url = NetDeckInfo.RepositoryUrl + "/releases";
        var version = tag!.TrimStart('v', 'V');
        var asset = root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            ? PickAsset(assets, version)
            : null;
        return new UpdateCheckResult(IsNewer(currentVersion, tag), version, url, asset);
    }

    /// <summary>优先带摘要的便携 ZIP（体积小得多），否则单文件 exe；都没有摘要则不提供自动更新。</summary>
    private static UpdateAsset? PickAsset(JsonElement assets, string version)
    {
        foreach (var suffix in new[] { "win-x64.zip", "win-x64.exe" })
        {
            var name = $"{NetDeckInfo.ProductName}-v{version}-{suffix}";
            foreach (var a in assets.EnumerateArray())
            {
                if (!string.Equals(Str(a, "name"), name, StringComparison.OrdinalIgnoreCase)) continue;
                var url = Str(a, "browser_download_url");
                var digest = Str(a, "digest");
                const string prefix = "sha256:";
                if (url.Length == 0 || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var hex = digest[prefix.Length..].Trim().ToLowerInvariant();
                if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) continue;
                var size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var n) ? n : 0;
                return new UpdateAsset(name, url, size, hex);
            }
        }
        return null;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>把检查失败的原因转为面向用户的说明（先说明发生了什么，再给下一步）。</summary>
    public static string DescribeFailure(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests } =>
            "无法检查更新：GitHub 限制了请求频率。请稍后重试。",
        HttpRequestException { StatusCode: not null } =>
            "无法检查更新：GitHub 返回了错误。请稍后重试。",
        TaskCanceledException or TimeoutException =>
            "无法检查更新：连接超时。请确认本机可以访问 github.com 后重试。",
        HttpRequestException =>
            "无法检查更新。请确认本机可以访问 github.com 后重试。",
        _ => "无法检查更新：未能识别 GitHub 的响应。请稍后重试。",
    };

    public static async Task<UpdateCheckResult> CheckAsync(
        string currentVersion, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.UserAgent.ParseAdd("NetDeck-update-check");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Parse(json, currentVersion);
    }
}
