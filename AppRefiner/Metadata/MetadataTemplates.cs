using System.Reflection;
using System.Text;

namespace AppRefiner.Metadata
{
    /// <summary>
    /// %Metadata PeopleCode templates (Metadata/Templates/*.pcode, embedded) and helpers to build a
    /// runnable program from them for <see cref="Database.SqlProxy.SqlProxy.ExecPeopleCode"/>.
    /// </summary>
    /// <remarks>
    /// Each template file is: a header comment, <c>import</c> lines, one
    /// <c>Function X(...) Returns string</c>, then a <c>/* ---- call ---- */</c> section with a
    /// placeholder call. <see cref="FunctionText"/> returns just the function, so several can be
    /// combined into one program with calls written by the caller. The hook returns whatever the
    /// program leaves in <c>&amp;result</c>.
    /// </remarks>
    public static class MetadataTemplates
    {
        public const string FieldCreate = "field-create";
        public const string FieldUpdate = "field-update";
        public const string FieldLabelUpsert = "field-label-upsert";
        public const string FieldLabelDelete = "field-label-delete";
        public const string FieldGet = "field-get";
        public const string FieldDelete = "field-delete";
        public const string RecordHelpers = "record-helpers";
        public const string AppPackageHelpers = "apppackage-helpers";
        public const string SecurityHelpers = "security-helpers";

        private const string ResourcePrefix = "MetadataTemplates.";
        private const string CallMarker = "/* ---- call ---- */";

        /// <summary>Full template text, placeholders included.</summary>
        public static string Load(string name)
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(ResourcePrefix + name + ".pcode")
                ?? throw new InvalidOperationException($"Metadata template '{name}' is not embedded");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        /// <summary>The template's function definition only: no imports, no call section.</summary>
        public static string FunctionText(string name)
        {
            string text = Load(name).Replace("\r\n", "\n");
            int call = text.IndexOf(CallMarker, StringComparison.Ordinal);
            if (call >= 0) text = text[..call];
            var lines = text.Split('\n').Where(l => !l.TrimStart().StartsWith("import ", StringComparison.OrdinalIgnoreCase));
            return string.Join("\n", lines).Trim() + "\n";
        }

        /// <summary>
        /// A program: the imports the field templates need, the named functions, then
        /// <paramref name="body"/> (which must set <c>&amp;result</c>).
        /// </summary>
        public static string BuildProgram(IEnumerable<string> templateNames, string body) =>
            BuildProgram(new[] { "RecordFieldDefn" }, templateNames, body);

        /// <summary>As <see cref="BuildProgram(IEnumerable{string}, string)"/>, importing the given %metadata packages (e.g. RecordDefn).</summary>
        public static string BuildProgram(IEnumerable<string> packages, IEnumerable<string> templateNames, string body)
        {
            var sb = new StringBuilder();
            sb.Append("import %metadata:*;\n");
            foreach (string package in packages.Distinct()) sb.Append($"import %metadata:{package}:*;\n");
            sb.Append('\n');
            foreach (string name in templateNames.Distinct())
            {
                sb.Append(FunctionText(name)).Append('\n');
            }
            sb.Append(body);
            if (!body.EndsWith('\n')) sb.Append('\n');
            return sb.ToString();
        }

        /// <summary>
        /// A PeopleCode string expression for <paramref name="value"/>: embedded quotes doubled, line breaks
        /// as <c>Char(10)</c>, and long text split into concatenated pieces, so no literal holds a raw line
        /// break or runs long. Other control characters are dropped.
        /// </summary>
        public static string Str(string value)
        {
            const int piece = 200;
            var parts = new List<string>();
            foreach (string line in value.Replace("\r\n", "\n").Split('\n'))
            {
                if (parts.Count > 0) parts.Add("Char(10)");
                string clean = new string(line.Where(c => !char.IsControl(c)).ToArray());
                if (clean.Length == 0) { parts.Add("\"\""); continue; }
                for (int i = 0; i < clean.Length; i += piece)
                    parts.Add("\"" + clean.Substring(i, Math.Min(piece, clean.Length - i)).Replace("\"", "\"\"") + "\"");
            }
            return string.Join(" | ", parts);
        }

        /// <summary>
        /// As <see cref="Str"/>, but keeps every character: text is normalised to LF (CRLF and CR become LF),
        /// <c>\n</c> becomes <c>Char(10)</c>, <c>\t</c> <c>Char(9)</c>, and any other control character
        /// <c>Char(n)</c>. Quotes are doubled and long runs split into pieces of at most 200 characters.
        /// </summary>
        public static string StrExact(string value)
        {
            const int piece = 200;
            string text = value.Replace("\r\n", "\n").Replace('\r', '\n');
            var parts = new List<string>();
            var run = new StringBuilder();
            int runLength = 0;
            void Flush()
            {
                if (runLength == 0) return;
                parts.Add("\"" + run.ToString().Replace("\"", "\"\"") + "\"");
                run.Clear();
                runLength = 0;
            }
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsControl(c))
                {
                    Flush();
                    parts.Add($"Char({(int)c})");
                    continue;
                }
                // Keep a surrogate pair in one piece.
                int take = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                if (runLength + take > piece) Flush();
                run.Append(text, i, take);
                runLength += take;
                i += take - 1;
            }
            Flush();
            return parts.Count == 0 ? "\"\"" : string.Join(" | ", parts);
        }

        /// <summary>
        /// Builds a self-checking script body: runs each step, records "n label: result" lines, and
        /// sets <c>&amp;result</c> to <c>"OK"</c> plus the log only if every step's result matched its
        /// expectation (OK or ERR). Use with <c>CommitOnOk</c> so a partial run is rolled back.
        /// </summary>
        public sealed class ScriptBuilder
        {
            private readonly StringBuilder body = new();
            private int step;

            public ScriptBuilder()
            {
                body.Append("Local string &result, &arLog, &arStep;\n");
                body.Append("Local boolean &arPass = True;\n\n");
            }

            /// <param name="label">Shown in the log.</param>
            /// <param name="call">A PeopleCode expression returning string, e.g. <c>CreateField(...)</c>.</param>
            /// <param name="expectOk">True if the step should return "OK...", false if it should return "ERR...".</param>
            public ScriptBuilder Step(string label, string call, bool expectOk = true)
            {
                step++;
                string prefix = expectOk ? "OK" : "ERR";
                body.Append($"&arStep = {call};\n");
                body.Append($"&arLog = &arLog | \"{step} {label.Replace("\"", "\"\"")} (expect {prefix}): \" | &arStep | Char(10);\n");
                body.Append($"If Left(&arStep, {prefix.Length}) <> \"{prefix}\" Then\n   &arPass = False;\nEnd-If;\n\n");
                return this;
            }

            public string Build()
            {
                var sb = new StringBuilder(body.ToString());
                sb.Append("If &arPass Then\n");
                sb.Append("   &result = \"OK: all steps as expected\" | Char(10) | &arLog;\n");
                sb.Append("Else\n");
                sb.Append("   &result = \"ERR: a step did not return what was expected\" | Char(10) | &arLog;\n");
                sb.Append("End-If;\n");
                return sb.ToString();
            }
        }
    }
}
