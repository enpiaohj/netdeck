using System.IO;
using System.Text;

namespace NetDeck.Application;

/// <summary>目标清单：一组常用的主机 / 地址，可带名称、说明与标签，一键加入目标。</summary>
public sealed record TargetList
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string Description { get; init; } = "";

    public IReadOnlyList<string> Tags { get; init; } = [];

    public required IReadOnlyList<string> Hosts { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>列表项说明，如“6 个目标 · 域控、生产”。</summary>
    public string Summary => $"{Hosts.Count} 个目标" + (Tags.Count > 0 ? $" · {string.Join("、", Tags)}" : "");

    public override string ToString() => Name;
}

public sealed record TargetListParseResult(IReadOnlyList<string> Hosts, IReadOnlyList<string> Errors);

/// <summary>导入文件的读取结果；<see cref="ReadError"/> 非空表示文件本身读不了。</summary>
public sealed record TargetListImport(
    IReadOnlyList<string> Hosts, IReadOnlyList<string> Errors, string? ReadError);

/// <summary>
/// 目标清单文本格式：一行一个地址，<c>#</c> 之后为注释；行内第一个空格之后的文字视为说明，不参与测试。
/// 纯文本文件，可直接用记事本编辑。
/// </summary>
public static class TargetListText
{
    public const int MaxTargets = 500;
    public const int MaxTags = 5;
    public const int MaxTagLength = 12;
    private const long MaxFileBytes = 1024 * 1024;

    private static readonly char[] TagSeparators = [',', '、', ';', '；', ' ', '\t'];

    public static TargetListParseResult Parse(string? text)
    {
        var hosts = new List<string>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var lineNo = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            lineNo++;
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            line = line.Trim();
            if (line.Length == 0) continue;

            // 行内第一个空格之后视为说明（旧清单里常带备注）
            var token = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries)[0];
            var parsed = TargetTokens.Parse(token);
            if (!parsed.IsValid)
            {
                errors.Add($"第 {lineNo} 行无法识别：{token}（{parsed.Error}）");
                continue;
            }
            if (seen.Add(parsed.Text)) hosts.Add(parsed.Text);
        }

        if (hosts.Count > MaxTargets)
        {
            errors.Add($"目标过多（{hosts.Count}），一个清单最多 {MaxTargets} 个");
            hosts = hosts.Take(MaxTargets).ToList();
        }
        return new TargetListParseResult(hosts, errors);
    }

    /// <summary>标签：逗号、顿号、分号或空格分隔，去重后最多 <see cref="MaxTags"/> 个。</summary>
    public static IReadOnlyList<string> ParseTags(string? text)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Split(TagSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tag = raw.Length > MaxTagLength ? raw[..MaxTagLength] : raw;
            if (seen.Add(tag)) tags.Add(tag);
            if (tags.Count == MaxTags) break;
        }
        return tags;
    }

    public static string Format(IEnumerable<string> hosts) => string.Join("\n", hosts);

    public static string FormatTags(IEnumerable<string> tags) => string.Join(", ", tags);

    /// <summary>读取清单文件；只读，不修改原文件。</summary>
    public static TargetListImport ImportFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new TargetListImport([], [], "文件不存在");
            if (info.Length > MaxFileBytes) return new TargetListImport([], [], "文件超过 1 MB，不是目标清单");
            var parsed = Parse(File.ReadAllText(path, Encoding.UTF8));
            return new TargetListImport(parsed.Hosts, parsed.Errors, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new TargetListImport([], [], $"无法读取文件：{ex.Message}");
        }
    }
}
