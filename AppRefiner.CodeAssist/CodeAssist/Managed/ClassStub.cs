using PeopleCodeParser.SelfHosted;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// The stub of an application class, for applying classes that import each other (<see cref="CycleApplier"/>): the
    /// class's text with every method, get and set body emptied. Everything else (imports, the declaration section, each
    /// implementation's header, annotations and end keyword) stays byte-identical, so the stub declares exactly what the
    /// full class does and only needs the classes it refers to to exist, not their members.
    /// </summary>
    public static class ClassStub
    {
        /// <summary>
        /// The stub of <paramref name="classText"/>: each body's statements (from the first statement's first token to the
        /// last statement's last token) are cut out. Null if AppRefiner's parser reports errors or the text isn't a class.
        /// </summary>
        public static string? Build(string classText)
        {
            if (classText == null) return null;
            ProgramNode program;
            PeopleCodeParser.SelfHosted.PeopleCodeParser parser;
            try
            {
                var lexer = new PeopleCodeLexer(classText);
                parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(lexer.TokenizeAll());
                program = parser.ParseProgram();
            }
            catch (Exception ex)
            {
                Debug.Log($"ClassStub: parsing failed: {ex.Message}");
                return null;
            }
            if (parser.Errors.Count > 0 || program.AppClass is not { } appClass) return null;

            var bodies = new List<BlockNode?>();
            var methods = appClass.Methods.Select(m => m.Implementation).Concat(appClass.OrphanedMethodImpls).Distinct();
            foreach (var impl in methods) bodies.Add(impl?.Body);
            var properties = appClass.Properties.SelectMany(p => new[] { p.Getter, p.Setter }).Concat(appClass.OrphanedPropertyImpls).Distinct();
            foreach (var impl in properties) bodies.Add(impl?.Body);

            var cuts = new List<(int Start, int End)>();
            foreach (var body in bodies.Distinct())
            {
                // An empty body has no tokens (only an explicit, zero-length span): nothing to cut.
                if (body == null || body.Statements.Count == 0 || body.FirstToken == null || body.LastToken == null) continue;
                int start = body.FirstToken.SourceSpan.Start.Index;
                int end = body.LastToken.SourceSpan.End.Index;
                if (start < 0 || end > classText.Length || end <= start) return null;
                cuts.Add((start, end));
            }

            cuts.Sort((x, y) => x.Start.CompareTo(y.Start));
            var sb = new System.Text.StringBuilder(classText.Length);
            int at = 0;
            foreach (var (start, end) in cuts)
            {
                if (start < at) return null; // overlapping bodies: not something this understands
                sb.Append(classText, at, start - at);
                at = end;
            }
            sb.Append(classText, at, classText.Length - at);
            return sb.ToString();
        }
    }
}
