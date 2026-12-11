using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// Compares the agent's YAML definition file with what the database has after a save (the file sync writes): when every
    /// key the agent wrote is there with the same value and the read-back only adds keys (defaults the agent left out, such as
    /// use_edit, toolbar, sequence or role_type), the agent's version was saved as written.
    /// </summary>
    public static class YamlDefaults
    {
        /// <summary>
        /// The keys the read-back adds, as paths (<c>type</c>, <c>controls[1].size</c>; list indexes from 0; in read-back
        /// order; empty when only the formatting differs), or null when an agent value changed or went away, a list's length
        /// differs, or a text isn't YAML. Mappings compare key by key (the agent's keys must all be there); lists by position
        /// (each agent item against the read-back's item at the same index, the lengths equal); scalars as text (quoting and
        /// flow or block style don't count). A key the agent wrote with nothing after it (<c>key:</c>, a plain empty value) is
        /// like one left out: the read-back may drop it or fill it in; an explicit <c>""</c> is a value.
        /// <paramref name="baseline"/>: the file as synced before the agent's change (null for a new definition). A key the
        /// read-back adds that the baseline already had at that path isn't a default: the agent removed it and it came back
        /// (or the developer kept it), so that's a difference (null).
        /// </summary>
        public static List<string>? FilledIn(string agent, string readBack, string? baseline = null)
        {
            YamlNode? mine, theirs, before = null;
            try
            {
                mine = Root(agent);
                theirs = Root(readBack);
                if (baseline != null) before = Root(baseline);
            }
            catch (Exception ex)
            {
                Debug.Log($"YamlDefaults: couldn't parse the YAML to compare ({ex.Message})");
                return null;
            }
            if (mine == null || theirs == null) return null;
            var added = new List<List<object>>();
            if (!Covers(mine, theirs, new List<object>(), added)) return null;
            if (before != null && added.Any(path => At(before, path) != null)) return null;
            return added.Select(Display).Distinct(StringComparer.Ordinal).ToList();
        }

        private static YamlNode? Root(string text)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            return stream.Documents.Count == 1 ? stream.Documents[0].RootNode : null;
        }

        /// <summary>A key written with nothing after it (<c>key:</c>), or <c>~</c> / <c>null</c>: as if left out.</summary>
        private static bool Omitted(YamlNode node) =>
            node is YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any } scalar &&
            (string.IsNullOrEmpty(scalar.Value) || scalar.Value == "~" || scalar.Value == "null");

        private static bool Covers(YamlNode mine, YamlNode theirs, List<object> path, List<List<object>> added)
        {
            switch (mine)
            {
                case YamlScalarNode scalar:
                    return theirs is YamlScalarNode other && string.Equals(scalar.Value ?? "", other.Value ?? "", StringComparison.Ordinal);
                case YamlSequenceNode sa:
                {
                    if (theirs is not YamlSequenceNode sb || sa.Children.Count != sb.Children.Count) return false;
                    for (int i = 0; i < sa.Children.Count; i++)
                        if (!Covers(sa.Children[i], sb.Children[i], new List<object>(path) { i }, added)) return false;
                    return true;
                }
                case YamlMappingNode ma:
                {
                    if (theirs is not YamlMappingNode mb) return false;
                    var mineKeys = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
                    foreach (var (key, value) in ma.Children)
                    {
                        if (key is not YamlScalarNode k) return false;
                        mineKeys[k.Value ?? ""] = value;
                    }
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    // The read-back's order, so the added keys are listed as the file has them.
                    foreach (var (key, value) in mb.Children)
                    {
                        string name = (key as YamlScalarNode)?.Value ?? "";
                        seen.Add(name);
                        var keyPath = new List<object>(path) { name };
                        if (!mineKeys.TryGetValue(name, out var agentValue)) added.Add(keyPath);
                        else if (Omitted(agentValue)) { if (!Omitted(value)) added.Add(keyPath); }
                        else if (!Covers(agentValue, value, keyPath, added)) return false;
                    }
                    // An agent key the read-back doesn't have: a difference, unless it was left empty.
                    return mineKeys.All(m => seen.Contains(m.Key) || Omitted(m.Value));
                }
                default:
                    return false;
            }
        }

        /// <summary>The node at <paramref name="path"/> (keys and list indexes), or null; an omitted value counts as none.</summary>
        private static YamlNode? At(YamlNode root, List<object> path)
        {
            YamlNode? node = root;
            foreach (object step in path)
            {
                node = (step, node) switch
                {
                    (string key, YamlMappingNode map) => map.Children.FirstOrDefault(c => (c.Key as YamlScalarNode)?.Value == key).Value,
                    (int index, YamlSequenceNode list) => index < list.Children.Count ? list.Children[index] : null,
                    _ => null,
                };
                if (node == null) return null;
            }
            return node != null && Omitted(node) ? null : node;
        }

        private static string Display(List<object> path)
        {
            var text = new System.Text.StringBuilder();
            foreach (object step in path)
            {
                if (step is int index) text.Append('[').Append(index).Append(']');
                else
                {
                    if (text.Length > 0) text.Append('.');
                    text.Append(step);
                }
            }
            return text.ToString();
        }
    }
}
