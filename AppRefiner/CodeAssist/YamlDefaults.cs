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
        /// The keys the read-back adds (distinct names, in document order; empty when only the formatting differs), or null
        /// when an agent value changed or went away, a list's length differs, or either text isn't YAML. Mappings compare key
        /// by key (the agent's keys must all be there); lists by position (each agent item against the read-back's item at the
        /// same index, the lengths equal); scalars as text (quoting and flow or block style don't count). An agent key with an
        /// empty value is like one left out: the read-back may drop it or fill it in.
        /// </summary>
        public static List<string>? FilledIn(string agent, string readBack)
        {
            YamlNode? mine, theirs;
            try
            {
                mine = Root(agent);
                theirs = Root(readBack);
            }
            catch (Exception ex)
            {
                Debug.Log($"YamlDefaults: couldn't parse the YAML to compare ({ex.Message})");
                return null;
            }
            if (mine == null || theirs == null) return null;
            var added = new List<string>();
            return Covers(mine, theirs, added) ? added.Distinct(StringComparer.Ordinal).ToList() : null;
        }

        private static YamlNode? Root(string text)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            return stream.Documents.Count == 1 ? stream.Documents[0].RootNode : null;
        }

        private static bool Covers(YamlNode mine, YamlNode theirs, List<string> added)
        {
            switch (mine)
            {
                case YamlScalarNode scalar:
                    return theirs is YamlScalarNode bs && string.Equals(scalar.Value ?? "", bs.Value ?? "", StringComparison.Ordinal);
                case YamlSequenceNode sa:
                {
                    if (theirs is not YamlSequenceNode sb || sa.Children.Count != sb.Children.Count) return false;
                    for (int i = 0; i < sa.Children.Count; i++)
                        if (!Covers(sa.Children[i], sb.Children[i], added)) return false;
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
                        if (!mineKeys.TryGetValue(name, out var agentValue)) added.Add(name);
                        else if (agentValue is YamlScalarNode { Value: null or "" } && value is not YamlScalarNode { Value: null or "" }) added.Add(name);
                        else if (!Covers(agentValue, value, added)) return false;
                    }
                    // An agent key the read-back doesn't have: a difference, unless it was empty.
                    return mineKeys.All(m => seen.Contains(m.Key) || m.Value is YamlScalarNode { Value: null or "" });
                }
                default:
                    return false;
            }
        }
    }
}
