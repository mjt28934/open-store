using System.Text;
using System.Text.RegularExpressions;

namespace OpenStore.Core.Internal;

/// <summary>
/// Helpers for reading console programs: strip ANSI/VT sequences, redraws, and progress
/// bars so the output can be parsed and shown to the user.
/// </summary>
public static partial class TerminalText
{
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])", RegexOptions.Compiled)]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"\r(?!\n)", RegexOptions.Compiled)]
    private static partial Regex CarriageReturnRegex();

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var cleaned = AnsiRegex().Replace(text, string.Empty);
        cleaned = cleaned.Replace("\uFEFF", string.Empty);

        // Console programs redraw progress lines with \r. Keep only the final segment of each
        // logical line (split by \n) so parsing sees the settled text, not every frame.
        var builder = new System.Text.StringBuilder(cleaned.Length);
        var lines = cleaned.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Contains('\r'))
            {
                var last = line.Split('\r').LastOrDefault(segment => segment.Length > 0);
                line = last ?? string.Empty;
            }
            builder.Append(line);
            if (i < lines.Length - 1) builder.Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>Removes blank lines and leading/trailing whitespace from every line.</summary>
    public static IReadOnlyList<string> Lines(string? text)
    {
        var cleaned = Clean(text);
        return cleaned.Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Maps well-known WinGet / Chocolatey exit codes to an explanation.
    /// </summary>
    public static string DescribeExitCode(int exitCode, string source) => exitCode switch
    {
        0 => "Completed successfully.",
        unchecked((int)0x8A15002B) => "No applicable installer was found for this system architecture.",
        unchecked((int)0x8A150011) => "The package installer failed. Check the installer log for details.",
        unchecked((int)0x8A150014) => "No manifest found for the requested package.",
        unchecked((int)0x8A15003B) => "The package is already installed.",
        unchecked((int)0x8A150061) => "The installer hash did not match the manifest. The download may be corrupted.",
        unchecked((int)0x8A15010B) => "The package is not available from the configured source.",
        unchecked((int)0x8A150109) => "Elevation is required. Approve the Windows administrator prompt.",
        unchecked((int)0x8A150030) => "The package's uninstaller failed. An app installed for all users needs administrator rights.",
        unchecked((int)0x8A15005F) => "The installer could not be downloaded.",
        1223 => "The administrator prompt was cancelled.",
        1602 => "The user cancelled the installer.",
        1603 => "A fatal error occurred during installation.",
        1618 => "Another installation is already in progress. Wait for it to finish and retry.",
        3010 => "The install succeeded but a restart is required.",
        -2 => "The administrator prompt was cancelled.",
        _ => $"{source} exited with code {exitCode} (0x{exitCode:X}).",
    };

    /// <summary>Splits a fixed-width console table into cells using the header column positions.</summary>
    public static IReadOnlyList<string[]> ParseTable(string? text)
    {
        var rows = Clean(text)
            .Split('\n')
            .Select(l => l.TrimEnd('\r', ' '))
            .Where(l => l.Length > 0)
            .ToList();

        var separatorIndex = rows.FindIndex(l => l.Length > 4 && l.All(c => c is '-' or ' '));
        if (separatorIndex <= 0) return Array.Empty<string[]>();

        // WinGet paints a single continuous dash rule, so dash positions do not separate
        // columns. The header token starts do, and the data rows align to the header.
        var header = rows[separatorIndex - 1];
        var spans = ColumnSpans(header);
        if (spans.Count < 2) return Array.Empty<string[]>();

        var result = new List<string[]>();
        foreach (var row in rows.Skip(separatorIndex + 1))
        {
            if (row.Length > 4 && row.All(c => c is '-' or ' ')) continue;
            // WinGet also prints a Unicode box-drawing rule above and below the table.
            if (row.Length > 4 && row.All(c => c is '─' or '━' or '═' or '·' or ' ')) continue;

            var cells = new string[spans.Count];
            for (var i = 0; i < spans.Count; i++)
            {
                var (start, end) = spans[i];
                if (start >= row.Length) { cells[i] = string.Empty; continue; }
                var length = Math.Min(end, row.Length) - start;
                cells[i] = row.Substring(start, Math.Max(0, length)).Trim();
            }

            // A row where every cell is empty carries no data.
            if (cells.Any(c => c.Length > 0)) result.Add(cells);
        }
        return result;
    }

    private static List<(int Start, int End)> ColumnSpans(string header)
    {
        var starts = new List<int>();
        var i = 0;
        while (i < header.Length)
        {
            if (header[i] == ' ') { i++; continue; }
            starts.Add(i);
            while (i < header.Length && header[i] != ' ') i++;
        }

        var spans = new List<(int Start, int End)>();
        for (var index = 0; index < starts.Count; index++)
        {
            spans.Add((starts[index], index == starts.Count - 1 ? int.MaxValue : starts[index + 1]));
        }
        return spans;
    }
}
