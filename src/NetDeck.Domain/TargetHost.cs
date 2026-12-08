namespace NetDeck.Domain;

/// <summary>从目标文本中取出主机部分，用于报告分组与命名（“host:port”“[IPv6]:port”“https://host/path”）。</summary>
public static class TargetHost
{
    public static string Of(string target)
    {
        var t = target.Trim();
        if (t.Length == 0) return "未知目标";

        if (t.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            return uri.Host;

        if (t.StartsWith('['))
        {
            var end = t.IndexOf(']');
            if (end > 1) return t[1..end];
        }

        // 恰好一个冒号且冒号后全是数字 → host:port；多个冒号视为不带端口的 IPv6
        var colon = t.IndexOf(':');
        if (colon > 0 && colon == t.LastIndexOf(':') && t[(colon + 1)..].All(char.IsAsciiDigit))
            return t[..colon];
        return t;
    }
}
