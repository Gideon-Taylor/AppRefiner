using AppRefiner.Metadata;

/// <summary>Joins generated %Metadata programs into one live test program (one transaction, rolled back by PcRun),
/// logging each program's &result to a file.</summary>
static class Combine
{
    const string Decl = "Local string &result, &arLog, &arStep;\nLocal boolean &arPass = True;\n";

    public static string Programs(string outFile, string[] packages, string[] templates, params (string Label, string Program)[] programs)
    {
        var helpers = string.Concat(templates.Select(t => MetadataTemplates.FunctionText(t) + "\n"));
        var own = new System.Text.StringBuilder();
        var bodies = new System.Text.StringBuilder();
        bodies.Append(Decl);
        bodies.Append($"Local File &arOut = GetFile({MetadataTemplates.Str(outFile)}, \"W\", %FilePath_Absolute);\n");
        foreach (var (label, program) in programs)
        {
            int decl = program.IndexOf(Decl, StringComparison.Ordinal);
            if (decl < 0) throw new InvalidOperationException(label + ": no script body");
            string head = program[..decl];
            string script = program[(decl + Decl.Length)..];
            foreach (string t in templates)
            {
                string f = MetadataTemplates.FunctionText(t);
                int at = head.IndexOf(f, StringComparison.Ordinal);
                if (at >= 0) head = head[..at] + head[(at + f.Length)..];
            }
            head = string.Join("\n", head.Split('\n').Where(l => !l.StartsWith("import ")));
            own.Append(head.Trim()).Append("\n\n");
            bodies.Append($"&arLog = \"\";\n&arPass = True;\n{script}\n");
            bodies.Append($"&arOut.WriteLine(\"==== \" | {MetadataTemplates.Str(label)});\n&arOut.WriteLine(&result);\n\n");
        }
        bodies.Append("&arOut.Close();\n");
        return MetadataTemplates.BuildProgram(packages, templates, own + bodies.ToString());
    }
}
