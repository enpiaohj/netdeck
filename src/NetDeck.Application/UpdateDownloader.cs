using System.IO.Compression;
using System.Security.Cryptography;

namespace NetDeck.Application;

/// <summary>更新包未通过完整性校验。</summary>
public sealed class UpdateVerificationException(string message) : Exception(message);

/// <summary>
/// 下载更新产物并校验大小与 SHA-256；通过后返回可执行文件的本地路径（ZIP 会解出其中同名 exe）。
/// 下载地址必须是 github.com 的 https 地址；不通过校验的文件一律删除。
/// </summary>
public static class UpdateDownloader
{
    private const long MaxExtractedBytes = 600L * 1024 * 1024;

    public static string StagingDirectory => Path.Combine(Path.GetTempPath(), "NetDeck-update");

    public static async Task<string> DownloadAsync(
        UpdateAsset asset, IProgress<double>? progress, CancellationToken ct,
        HttpMessageHandler? handler = null, string? directory = null, TimeSpan? stallTimeout = null)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new UpdateVerificationException("更新包的下载地址不是预期的 GitHub 地址，已取消。");

        directory ??= StagingDirectory;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, asset.Name + ".download");
        var stall = stallTimeout ?? TimeSpan.FromSeconds(45);

        using var client = handler is null
            ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NetDeck-update-check");

        // 停滞看门狗：每收到一块数据就把超时往后推；用户取消与停滞共用一个令牌，事后靠原令牌区分
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(stall);
        var token = watchdog.Token;
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = asset.Size > 0 ? asset.Size : response.Content.Headers.ContentLength ?? 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    watchdog.CancelAfter(stall);
                    await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    if (total > 0) progress?.Report(Math.Min(100d, received * 100d / total));
                }
            }

            if (asset.Size > 0 && received != asset.Size)
                throw new UpdateVerificationException("下载的更新包大小与发布记录不一致，已丢弃。");
            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, asset.Sha256, StringComparison.Ordinal))
                throw new UpdateVerificationException("下载的更新包未通过 SHA-256 校验，已丢弃。");

            return asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? await ExtractAsync(path, directory, asset.Name, ct).ConfigureAwait(false)
                : path;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(path);
            throw new TimeoutException("下载连接长时间没有数据。");
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>只取名字与产物完全一致的 exe，写到指定路径，不按压缩包内路径落盘，避免路径穿越。</summary>
    private static async Task<string> ExtractAsync(string archivePath, string directory, string archiveName, CancellationToken ct)
    {
        var exeName = Path.ChangeExtension(Path.GetFileName(archiveName), ".exe");
        var target = Path.Combine(directory, exeName + ".download");
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var matches = archive.Entries
                .Where(e => string.Equals(e.FullName, exeName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1 || matches[0].Length is <= 0 or > MaxExtractedBytes)
                throw new UpdateVerificationException("更新压缩包的内容与预期不符，已丢弃。");
            await using var source = matches[0].Open();
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(output, ct).ConfigureAwait(false);
            return target;
        }
        catch (InvalidDataException)
        {
            TryDelete(target);
            throw new UpdateVerificationException("更新压缩包已损坏，已丢弃。");
        }
        catch
        {
            TryDelete(target);
            throw;
        }
        finally
        {
            TryDelete(archivePath);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }
}
