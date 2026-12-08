using System.Globalization;

namespace NetDeck.Desktop.Services;

internal static class TestInput
{
    internal const string TimeoutError = "超时应为 0.001–60 秒。";

    internal static bool TryParseTimeout(string text, out TimeSpan timeout)
    {
        var valid = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var seconds)
            && seconds is >= 0.001 and <= 60;
        timeout = valid ? TimeSpan.FromSeconds(seconds) : default;
        return valid;
    }
}
