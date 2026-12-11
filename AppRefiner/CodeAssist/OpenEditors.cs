using AppRefiner.Database;
using AppRefiner.LiveProject;

namespace AppRefiner.CodeAssist
{
    /// <summary>Which programs App Designer has open in an editor right now (saving under an open editor would be overwritten or refused).</summary>
    public static class OpenEditors
    {
        /// <summary>
        /// The definitions open in App Designer's editor windows, or null if they can't be read (no App Designer,
        /// hook not ready). Never throws.
        /// </summary>
        public static IReadOnlyList<OpenDefinition>? Read(AppDesignerProcess appDesigner)
        {
            try
            {
                var open = appDesigner.GetOpenDefinitions(false, out string? failure);
                if (open == null || open.Status != LiveProjectStatus.Ok)
                {
                    Debug.Log($"CodeAssist: open editors unknown ({failure ?? open?.Status.ToString() ?? "no answer"})");
                    return null;
                }
                return open.Definitions;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: reading open editors failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// True when some open definition's non-blank key values are a case-insensitive prefix of the program's
        /// (so an open record, component, class, package or the exact program all count). For app classes the
        /// program's trailing OnExecute is ignored. An open definition with no keys never matches.
        /// </summary>
        public static bool IsOpenIn(ProgramKeys program, IEnumerable<OpenDefinition> open) => Holder(program, open) != null;

        /// <summary>The open definition that holds <paramref name="program"/> (see <see cref="IsOpenIn"/>), or null.</summary>
        public static OpenDefinition? Holder(ProgramKeys program, IEnumerable<OpenDefinition> open)
        {
            var mine = program.Pairs.Select(p => ((int)p.Id, p.Value ?? string.Empty)).ToList();
            var withoutMethod = mine;
            if (program.Root == PSCLASSID.APPLICATION_PACKAGE && program.Pairs.Count > 1 && program.Pairs[^1].Id == PSCLASSID.METHOD &&
                string.Equals(program.Pairs[^1].Value, "OnExecute", StringComparison.OrdinalIgnoreCase))
                withoutMethod = mine.Take(mine.Count - 1).ToList();

            foreach (var definition in open)
            {
                // Keys end at the first class id 0; a blank value with a class id is a wildcard for that position.
                var theirs = definition.Keys.TakeWhile(k => k.ClassId != 0).ToList();
                if (theirs.Count == 0 || theirs.All(k => string.IsNullOrWhiteSpace(k.Value))) continue;
                if (IsPrefix(theirs, mine) || IsPrefix(theirs, withoutMethod)) return definition;
            }
            return null;
        }

        private static bool IsPrefix(List<LiveProjectKey> prefix, List<(int Id, string Value)> full) =>
            prefix.Count <= full.Count &&
            prefix.Zip(full).All(z => z.First.ClassId == z.Second.Id &&
                (string.IsNullOrWhiteSpace(z.First.Value) || string.Equals(z.First.Value.Trim(), z.Second.Value.Trim(), StringComparison.OrdinalIgnoreCase)));
    }
}
