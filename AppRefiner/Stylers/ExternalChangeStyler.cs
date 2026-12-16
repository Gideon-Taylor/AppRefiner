using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using PeopleCodeParser.SelfHosted.Nodes;

namespace AppRefiner.Stylers;

/// <summary>
/// Marks what a feature changed from outside the editor (a plugin applying a change): the editor's text compared
/// with what it held before (<see cref="ScintillaEditor.ExternalChangeBaselines"/>), so the marks follow
/// later edits. New and replaced lines are highlighted green (the tooltip shows what a replaced line
/// held); where lines were only removed, a red line under the line before the gap (or the line after,
/// at the top or on a blank line), with the removed lines in its tooltip. Does nothing in editors
/// whose text no feature replaced.
/// </summary>
public class ExternalChangeStyler : BaseStyler
{
    private const uint AppliedColor = 0x30C03050; // light green (BGR + alpha)
    private const uint RemovedColor = 0x2020E0FF; // red (BGR + alpha)
    private const int MaxLines = 20000;
    private const int MaxTooltipLines = 12;
    private const int MaxTooltipLineLength = 120;

    public ExternalChangeStyler()
    {
        Active = true;
    }

    public override string Description => "Changes made outside the editor: lines put in (green) or taken out (red)";

    public override void VisitProgram(ProgramNode node)
    {
        var editor = Editor;
        if (editor == null || editor.ExternalChangeBaselines.IsEmpty) return;
        if (editor.CurrentExternalChange() is not { } baseline) return;
        string before = baseline.Text, source = baseline.Source;
        string? text = editor.ContentString;
        if (text == null) return;

        var lines = SplitWithOffsets(text);
        if (lines.Count > MaxLines) return;
        var diff = new InlineDiffBuilder(new Differ()).BuildDiffModel(before, text, ignoreWhitespace: false);

        // Walk the diff in hunks: runs of changed lines between unchanged ones. index counts new-side lines.
        int index = 0;
        int firstInserted = -1, lastInserted = -1;
        var removed = new List<string>();
        foreach (var line in diff.Lines)
        {
            switch (line.Type)
            {
                case ChangeType.Imaginary:
                    continue;
                case ChangeType.Deleted:
                    removed.Add(line.Text ?? string.Empty);
                    continue;
                case ChangeType.Inserted:
                case ChangeType.Modified:
                    if (index < lines.Count)
                    {
                        if (firstInserted < 0) firstInserted = index;
                        lastInserted = index;
                    }
                    index++;
                    continue;
                default:
                    Flush(lines, index, ref firstInserted, ref lastInserted, removed, source);
                    index++;
                    continue;
            }
        }
        Flush(lines, index, ref firstInserted, ref lastInserted, removed, source);
    }

    /// <summary>Marks one hunk; <paramref name="nextLine"/> is the first new-side line after it.</summary>
    private void Flush(List<(int Start, int End)> lines, int nextLine, ref int firstInserted, ref int lastInserted, List<string> removed, string source)
    {
        if (firstInserted >= 0)
        {
            int start = lines[firstInserted].Start, end = lines[lastInserted].End;
            string tooltip = $"Applied from {source}";
            if (removed.Count > 0) tooltip += $"\nIt replaced {Lines(removed.Count)}:\n{Preview(removed)}";
            // An empty line has nothing to highlight; App Designer still shows the lines around it.
            if (end > start) AddIndicator((start, end), IndicatorType.HIGHLIGHTER, AppliedColor, tooltip);
        }
        else if (removed.Count > 0 && lines.Count > 0)
        {
            // Under the line before the gap; at the top, or when that line is blank, under the line after it.
            int above = nextLine - 1, below = Math.Min(nextLine, lines.Count - 1);
            int target = above >= 0 && lines[above].End > lines[above].Start ? above
                : lines[below].End > lines[below].Start ? below
                : above >= 0 ? above : below;
            var (start, end) = lines[target];
            if (end <= start) end = start + 1; // a blank line: mark its line ending
            string where = target == above ? "after" : "before";
            AddIndicator((start, end), IndicatorType.UNDERLINE, RemovedColor,
                $"The change from {source} removed {Lines(removed.Count)} {where} this line:\n{Preview(removed)}");
        }
        firstInserted = lastInserted = -1;
        removed.Clear();
    }

    private static string Lines(int count) => count == 1 ? "1 line" : $"{count} lines";

    private static string Preview(List<string> removed)
    {
        var shown = removed.Take(MaxTooltipLines)
            .Select(l => l.Length > MaxTooltipLineLength ? l[..MaxTooltipLineLength] + "..." : l);
        string text = string.Join("\n", shown);
        if (removed.Count > MaxTooltipLines) text += $"\n... and {removed.Count - MaxTooltipLines} more";
        return text;
    }

    /// <summary>Each line's UTF-8 byte range (Scintilla positions), without its line ending.</summary>
    private static List<(int Start, int End)> SplitWithOffsets(string text)
    {
        var result = new List<(int, int)>();
        int bytePos = 0, lineStart = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n')
            {
                result.Add((lineStart, bytePos));
                int width = 1;
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    width = 2;
                    i++;
                }
                bytePos += width;
                lineStart = bytePos;
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < text.Length)
            {
                bytePos += 4;
                i++;
            }
            else bytePos += c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
        }
        result.Add((lineStart, bytePos));
        return result;
    }
}
