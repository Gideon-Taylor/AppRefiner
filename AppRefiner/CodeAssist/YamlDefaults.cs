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
        /// Except a key that keeps its stored value when left out (record.yaml <c>tablespace</c>), read back as the baseline had it.
        /// </summary>
        public static List<string>? FilledIn(string agent, string readBack, string? baseline = null, string? path = null)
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
            var omits = path == null ? Array.Empty<SyncOmit>() : SyncOmits.Where(o => o.File.IsMatch(path.Replace('\\', '/'))).ToArray();
            Func<string, YamlNode, bool> leftOutAtDefault = (key, value) => omits.Any(o => o.Key == key && o.Value switch
            {
                null => true,
                "[]" => value is YamlSequenceNode { Children.Count: 0 },
                _ => value is YamlScalarNode scalar && string.Equals(o.Value, scalar.Value ?? "", StringComparison.Ordinal),
            });
            if (!Covers(mine, theirs, new List<object>(), added, leftOutAtDefault)) return null;
            if (before != null && added.Any(key => At(before, key) is { } was && !KeptWhenLeftOut(path, key, was, theirs))) return null;
            return added.Select(Display).Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Top-level keys that keep their stored value when the agent leaves them out, or leaves out a key inside them (record.yaml
        /// <c>tablespace</c>: a record keeps its tablespace; component.yaml <c>processing_mode</c>, <c>toolbar</c>, <c>pagebar</c>,
        /// <c>multi_page_navigation</c>: an update keeps the stored bits). Read back exactly as the baseline had it (compared in
        /// depth), such a key is filled in, not a difference.
        /// </summary>
        private static readonly (System.Text.RegularExpressions.Regex File, string Key)[] KeptKeys =
            new[] { (@"^records/[^/]+/record\.yaml$", "tablespace"), (@"^components/[^/]+/component\.yaml$", "processing_mode"),
                    (@"^components/[^/]+/component\.yaml$", "toolbar"), (@"^components/[^/]+/component\.yaml$", "pagebar"),
                    (@"^components/[^/]+/component\.yaml$", "multi_page_navigation") }
            .Select(k => (new System.Text.RegularExpressions.Regex(k.Item1, System.Text.RegularExpressions.RegexOptions.IgnoreCase), k.Item2)).ToArray();

        private static bool KeptWhenLeftOut(string? file, List<object> added, YamlNode baselineValue, YamlNode readBack) =>
            file != null && added.Count >= 1 && added[0] is string key &&
            KeptKeys.Any(k => k.Key == key && k.File.IsMatch(file.Replace('\\', '/'))) &&
            At(readBack, added) is { } now && SameNode(baselineValue, now);

        /// <summary>Two YAML nodes with the same scalars, sequences (in order) and mappings (any order).</summary>
        private static bool SameNode(YamlNode a, YamlNode b) => (a, b) switch
        {
            (YamlScalarNode x, YamlScalarNode y) => string.Equals(x.Value ?? "", y.Value ?? "", StringComparison.Ordinal),
            (YamlSequenceNode x, YamlSequenceNode y) => x.Children.Count == y.Children.Count && x.Children.Zip(y.Children).All(p => SameNode(p.First, p.Second)),
            (YamlMappingNode x, YamlMappingNode y) => x.Children.Count == y.Children.Count &&
                x.Children.All(c => y.Children.TryGetValue(c.Key, out var other) && SameNode(c.Value, other)),
            _ => false,
        };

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

        /// <summary>
        /// A key sync leaves out of files matching <see cref="File"/> when it has <see cref="Value"/> (its default; <c>[]</c> an
        /// empty list). A null <see cref="Value"/> is an old key sync no longer writes (it writes the same thing under new keys).
        /// </summary>
        private sealed record SyncOmit(System.Text.RegularExpressions.Regex File, string Key, string? Value);

        private static SyncOmit[] Omit(string filePattern, string? value, params string[] keys)
        {
            var file = new System.Text.RegularExpressions.Regex(filePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return keys.Select(k => new SyncOmit(file, k, value)).ToArray();
        }

        /// <summary>
        /// The keys the sync handlers of the kinds applied from files leave out at their default value (PageSyncHandler,
        /// RecordSyncHandler, FieldSyncHandler, ComponentSyncHandler: <c>SyncYaml.Flag</c> / <c>? true : null</c> booleans,
        /// <c>NullIfZero</c> numbers, <c>NullIfEmpty</c> texts, and a push button's <c>style: button</c>). An agent key with that
        /// value that the read-back doesn't have is the default written out, not a difference. Per file kind: other handlers
        /// omit other values (a tree's <c>valid</c> is left out when true). component.yaml's old keys (<c>deferred_processing</c>,
        /// <c>toolbar.show_code</c> / <c>buttons_code</c>) are still applied, and read back as <c>processing_mode</c> / named keys.
        /// </summary>
        private static readonly SyncOmit[] SyncOmits = new[]
        {
            Omit(@"^pages/[^/]+/page\.yaml$", "button", "style"),
            Omit(@"^pages/[^/]+/page\.yaml$", "false", "display_only", "invisible", "display_control", "deferred_processing", "dynamic_url"),
            Omit(@"^records/[^/]+/record\.yaml$", "false", "unique", "clustered", "subrecord", "key", "duplicate_order_key", "descending_key",
                "search_key", "alternate_search_key", "list_box_item", "required", "system_maintained", "auto_update", "translate_table_edit",
                "yes_no_table_edit", "prompt_table_edit", "reasonable_date", "audit_add", "audit_change", "audit_delete"),
            Omit(@"^records/[^/]+/record\.yaml$", "0", "use_edit"),
            Omit(@"^records/[^/]+/record\.yaml$", "", "description", "long_description", "sql_table_name", "parent_record", "related_language_record",
                "query_security_record", "audit_record", "set_control_field", "owner_id", "prompt_table", "label_id"),
            Omit(@"^fields/[^/]+\.yaml$", "0", "format_length", "use_edit", "use_edit2"),
            Omit(@"^fields/[^/]+\.yaml$", "", "display_format", "description", "owner_id"),
            Omit(@"^components/[^/]+/component\.yaml$", "0", "default_search_type_code", "other_buttons_code", "other_code"),
            Omit(@"^components/[^/]+/component\.yaml$", "false", "page_navigation_in_history", "return_to_last_page_in_history"),
            Omit(@"^components/[^/]+/component\.yaml$", "[]", "fluid_header"),
            Omit(@"^components/[^/]+/component\.yaml$", null, "deferred_processing", "show_code", "buttons_code"),
        }.SelectMany(x => x).ToArray();

        private static bool Covers(YamlNode mine, YamlNode theirs, List<object> path, List<List<object>> added, Func<string, YamlNode, bool> leftOutAtDefault)
        {
            switch (mine)
            {
                case YamlScalarNode scalar:
                    return theirs is YamlScalarNode other && string.Equals(scalar.Value ?? "", other.Value ?? "", StringComparison.Ordinal);
                case YamlSequenceNode sa:
                {
                    if (theirs is not YamlSequenceNode sb || sa.Children.Count != sb.Children.Count) return false;
                    for (int i = 0; i < sa.Children.Count; i++)
                        if (!Covers(sa.Children[i], sb.Children[i], new List<object>(path) { i }, added, leftOutAtDefault)) return false;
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
                        else if (!Covers(agentValue, value, keyPath, added, leftOutAtDefault)) return false;
                    }
                    // An agent key the read-back doesn't have: a difference, unless it was left empty or is a default sync leaves out.
                    return mineKeys.All(m => seen.Contains(m.Key) || Omitted(m.Value) || leftOutAtDefault(m.Key, m.Value));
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
