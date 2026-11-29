using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using PeopleCodeParser.SelfHosted.Nodes;

namespace AppRefiner.Stylers;

/// <summary>
/// Highlights the lines a code assist apply changed: the editor's text compared with what it held
/// before the agent's version went in (<see cref="ScintillaEditor.CodeAssistBaselines"/>), so the
/// highlight follows later edits and shows on the minimap. Does nothing in editors without an apply.
/// </summary>
public class CodeAssistAppliedStyler : BaseStyler
{
    private const uint AppliedColor = 0x30C03050; // light green (BGR + alpha)
    private const int MaxLines = 20000;

    public CodeAssistAppliedStyler()
    {
        Active = true;
    }

    public override string Description => "Code assist: lines put in by an agent's change";

    public override void VisitProgram(ProgramNode node)
    {
        var editor = Editor;
        if (editor == null || editor.CodeAssistBaselines.IsEmpty) return;
        if (!editor.CodeAssistBaselines.TryGetValue(ScintillaEditor.CodeAssistKey(editor.Caption), out var before)) return;
        string? text = editor.ContentString;
        if (text == null) return;

        var lines = SplitWithOffsets(text);
        if (lines.Count > MaxLines) return;
        var diff = new InlineDiffBuilder(new Differ()).BuildDiffModel(before, text, ignoreWhitespace: false);

        // New-side lines in order: inserted ones are the applied change.
        int index = 0;
        int runStart = -1, runEnd = -1;
        foreach (var line in diff.Lines)
        {
            if (line.Type == ChangeType.Deleted || line.Type == ChangeType.Imaginary) continue;
            if (index >= lines.Count) break;
            if (line.Type == ChangeType.Inserted || line.Type == ChangeType.Modified)
            {
                if (runStart < 0) runStart = lines[index].Start;
                runEnd = lines[index].End;
            }
            else Flush(ref runStart, ref runEnd);
            index++;
        }
        Flush(ref runStart, ref runEnd);
    }

    private void Flush(ref int start, ref int end)
    {
        if (start >= 0 && end > start)
            AddIndicator((start, end), IndicatorType.HIGHLIGHTER, AppliedColor, "Applied from the code assist session");
        start = end = -1;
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
