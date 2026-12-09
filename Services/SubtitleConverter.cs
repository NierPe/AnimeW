using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AnimeW.Services;

/// <summary>
/// Convierte subtítulos SRT/ASS/SSA a WebVTT. El reproductor web y LibVLC
/// consumen VTT; los archivos de los torrents vienen en cualquier formato.
/// </summary>
public static class SubtitleConverter
{
    private static readonly Regex SrtTimestampRegex = new(
        @"(?<h>\d{1,2}):(?<m>\d{2}):(?<s>\d{2}),(?<ms>\d{3})",
        RegexOptions.Compiled);

    private static readonly Regex AssOverrideRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex FontTagRegex = new(@"</?font[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OtherVttTagRegex = new(@"</?c(?:\.[^>]*)?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string ToWebVtt(byte[] bytes, string extension)
    {
        var text = Decode(bytes);
        return ToWebVtt(text, extension);
    }

    public static string ToWebVtt(string text, string extension)
    {
        text = (text ?? string.Empty).TrimStart('\uFEFF');
        if (text.Length == 0)
        {
            return "WEBVTT\n\n";
        }

        var ext = (extension ?? string.Empty).Trim().ToLowerInvariant();
        return ext switch
        {
            ".vtt" => NormalizeVtt(text),
            ".ass" or ".ssa" => ConvertAss(text),
            _ => ConvertSrt(text)
        };
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Muchos subtítulos viejos vienen en ISO-8859-1/Windows-1252.
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string NormalizeVtt(string text)
    {
        var body = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return body.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
            ? body
            : "WEBVTT\n\n" + body.TrimStart('\n');
    }

    private static string ConvertSrt(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder("WEBVTT\n\n");

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            // El índice numérico de SRT no aporta nada en VTT.
            if (IsCueIndex(line) && i + 1 < lines.Length && lines[i + 1].Contains("-->", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.Contains("-->", StringComparison.Ordinal))
            {
                sb.Append(SrtTimestampRegex.Replace(line, m =>
                    $"{m.Groups["h"].Value.PadLeft(2, '0')}:{m.Groups["m"].Value}:{m.Groups["s"].Value}.{m.Groups["ms"].Value}"));
            }
            else
            {
                sb.Append(CleanCueText(line));
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static bool IsCueIndex(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 9)
        {
            return false;
        }

        foreach (var c in trimmed)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string ConvertAss(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder("WEBVTT\n\n");
        var inEvents = false;
        string[]? fields = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents)
            {
                continue;
            }

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                fields = line[7..]
                    .Split(',', StringSplitOptions.TrimEntries)
                    .Select(f => f.ToLowerInvariant())
                    .ToArray();
                continue;
            }

            if (fields is null || !line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line[9..].Split(',', fields.Length);
            if (parts.Length < fields.Length)
            {
                continue;
            }

            var startIdx = Array.IndexOf(fields, "start");
            var endIdx = Array.IndexOf(fields, "end");
            var textIdx = Array.IndexOf(fields, "text");
            if (startIdx < 0 || endIdx < 0 || textIdx < 0)
            {
                continue;
            }

            if (!TryParseAssTime(parts[startIdx], out var start) ||
                !TryParseAssTime(parts[endIdx], out var end))
            {
                continue;
            }

            var cue = CleanCueText(parts[textIdx]);
            if (string.IsNullOrWhiteSpace(cue))
            {
                continue;
            }

            sb.Append(FormatVttTime(start))
                .Append(" --> ")
                .Append(FormatVttTime(end))
                .Append('\n')
                .Append(cue)
                .Append("\n\n");
        }

        return sb.ToString();
    }

    private static bool TryParseAssTime(string value, out TimeSpan result)
    {
        // ASS usa H:MM:SS.cc (centésimas), pero hay fansubs con variantes.
        var trimmed = value.Trim();
        var match = Regex.Match(trimmed, @"^(?<h>\d+):(?<m>\d{1,2}):(?<s>\d{1,2})(?:[.,](?<f>\d{1,3}))?$");
        if (!match.Success)
        {
            result = TimeSpan.Zero;
            return false;
        }

        var hours = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture);
        var fraction = match.Groups["f"].Value;
        var milliseconds = fraction.Length switch
        {
            0 => 0,
            1 => int.Parse(fraction, CultureInfo.InvariantCulture) * 100,
            2 => int.Parse(fraction, CultureInfo.InvariantCulture) * 10,
            _ => int.Parse(fraction[..3], CultureInfo.InvariantCulture)
        };

        result = new TimeSpan(0, hours, minutes, seconds, milliseconds);
        return true;
    }

    private static string FormatVttTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        var hours = (int)value.TotalHours;
        return $"{hours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}";
    }

    private static string CleanCueText(string text)
    {
        var cleaned = AssOverrideRegex.Replace(text, string.Empty);
        cleaned = FontTagRegex.Replace(cleaned, string.Empty);
        cleaned = OtherVttTagRegex.Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace("\\N", "\n", StringComparison.Ordinal)
                         .Replace("\\n", "\n", StringComparison.Ordinal)
                         .Replace("\\h", " ", StringComparison.Ordinal);
        return cleaned.Trim();
    }
}
