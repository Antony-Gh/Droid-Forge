using System.Text;

namespace DroidForge.Application.Services;

/// <summary>
/// Shared RFC 4180 CSV formatting helper for Fleet batch reports and USB PIM exports.
/// </summary>
internal static class CsvWriterHelper
{
    public static string FormatCsvRow(params string?[] fields)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            AppendEscapedField(sb, fields[i]);
        }

        return sb.ToString();
    }

    public static void AppendCsvRow(StringBuilder sb, params string?[] fields)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            AppendEscapedField(sb, fields[i]);
        }

        sb.AppendLine();
    }

    private static void AppendEscapedField(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        foreach (var ch in value)
        {
            if (ch == '"')
            {
                sb.Append("\"\"");
            }
            else
            {
                sb.Append(ch);
            }
        }

        sb.Append('"');
    }
}
