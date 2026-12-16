using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist
{
    /// <summary>A PeopleCode program a synced file holds: its PSPCMPROG keys (non-blank pairs only).</summary>
    public sealed class ProgramKeys : IEditorTarget
    {
        public ProgramKeys(IReadOnlyList<(PSCLASSID Id, string Value)> pairs)
        {
            Pairs = pairs;
        }

        public IReadOnlyList<(PSCLASSID Id, string Value)> Pairs { get; }

        public PSCLASSID Root => Pairs[0].Id;

        public string Value(PSCLASSID id) => Pairs.FirstOrDefault(p => p.Id == id).Value ?? string.Empty;

        /// <summary>What App Designer's Results list opens: "RECORD.X.FIELD.Y.METHOD.Z".</summary>
        public string OpenTarget => string.Join(".", Pairs.Select(p => $"{Enum.GetName(p.Id)}.{p.Value}"));

        /// <summary>
        /// The PeopleCode window that shows the program: one per definition, with drop-downs for its
        /// fields (or records) and events, so opening another program of the same definition switches it.
        /// App classes have a window each.
        /// </summary>
        public string WindowKey
        {
            get
            {
                var ids = Root switch
                {
                    PSCLASSID.RECORD => new[] { PSCLASSID.RECORD },
                    PSCLASSID.COMPONENT => new[] { PSCLASSID.COMPONENT, PSCLASSID.MARKET },
                    PSCLASSID.APPLICATION_PACKAGE => Pairs.Select(p => p.Id).Where(id => id != PSCLASSID.METHOD).ToArray(),
                    _ => new[] { Root },
                };
                return string.Join(".", ids.Select(id => $"{(int)id}={Value(id).ToUpperInvariant()}"));
            }
        }

        /// <summary>"REC.FIELD.FieldChange", "PKG:SUB:Class" and so on, for display.</summary>
        public string Display => Root switch
        {
            PSCLASSID.APPLICATION_PACKAGE => string.Join(":", Pairs.Where(p => p.Id != PSCLASSID.METHOD).Select(p => p.Value)),
            _ => string.Join(".", Pairs.Select(p => p.Value)),
        };

        /// <summary>Same program as an editor's caption describes (values compared case-insensitively).</summary>
        public bool Matches(Database.Models.OpenTarget? target)
        {
            if (target == null) return false;
            var values = target.ObjectValues.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!.Trim()).ToList();
            var mine = Pairs.Select(p => p.Value).ToList();
            // App class captions may leave the implicit OnExecute off.
            if (Root == PSCLASSID.APPLICATION_PACKAGE && values.Count == mine.Count - 1) mine.RemoveAt(mine.Count - 1);
            return values.Count == mine.Count && values.Zip(mine).All(z => string.Equals(z.First, z.Second, StringComparison.OrdinalIgnoreCase));
        }

        public bool MatchesCaption(string caption) => Matches(OpenTargetBuilder.CreateFromCaption(caption));

        /// <summary>Same program as an open definition's keys (project item keys; OnExecute implicit for app classes).</summary>
        public bool Matches(IReadOnlyList<LiveProjectKey> keys)
        {
            var theirs = keys.Where(k => k.ClassId != 0).Select(k => (k.Value ?? string.Empty).Trim()).ToList();
            var mine = Pairs.Select(p => p.Value).ToList();
            if (Root == PSCLASSID.APPLICATION_PACKAGE && theirs.Count == mine.Count - 1) mine.RemoveAt(mine.Count - 1);
            return theirs.Count == mine.Count && theirs.Zip(mine).All(z => string.Equals(z.First, z.Second, StringComparison.OrdinalIgnoreCase));
        }

        public static ProgramKeys FromFields(IEnumerable<Tuple<int, string>> fields) =>
            new(fields.Where(f => f.Item1 != 0).Select(f => ((PSCLASSID)f.Item1, f.Item2.Trim())).ToList());
    }

    /// <summary>
    /// Which PeopleCode program a file in the sync folder is. Files sync wrote are looked up in the
    /// manifest (exact keys); files the agent created are read from the path, following
    /// <see cref="PeopleCodeSyncHandler"/>'s layout, and accepted only if the path round-trips.
    /// References (.refs/...) use the same layout below their folder.
    /// </summary>
    public sealed class ProgramPaths
    {
        private readonly Dictionary<string, ProgramKeys> known = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, LiveProjectItem> items = new(StringComparer.OrdinalIgnoreCase);

        public ProgramPaths(string root)
        {
            var manifest = SyncManifest.Load(root, out _);
            if (manifest == null) return;
            foreach (var definition in manifest.Definitions)
            {
                var item = new LiveProjectItem
                {
                    ObjectType = definition.ObjectType,
                    Keys = definition.Keys.Select(k => new LiveProjectKey(k.ClassId, k.Value)).ToList(),
                };
                if (!new PeopleCodeSyncHandler().CanHandle(item)) continue;
                ProgramKeys keys;
                try
                {
                    keys = ProgramKeys.FromFields(PeopleCodeSyncHandler.ToProgramFields(item));
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: couldn't read program keys of {definition.Identity}: {ex.Message}");
                    continue;
                }
                foreach (var file in definition.Files)
                {
                    known[file.Path] = keys;
                    items[file.Path] = item;
                }
            }
        }

        /// <summary>Program files sync wrote for project items (not .refs/, not files the agent added).</summary>
        public IEnumerable<(string Path, ProgramKeys Program)> Synced =>
            known.Select(k => (k.Key, k.Value));

        /// <summary>The project item a synced file was written for, or null (agent-added file, reference).</summary>
        public LiveProjectItem? ItemFor(string relativePath) =>
            items.TryGetValue(relativePath.Replace('\\', '/'), out var item) ? item : null;

        /// <summary>The program in <paramref name="relativePath"/>, or null if it isn't a PeopleCode program file.</summary>
        public ProgramKeys? Find(string relativePath, out bool isReference)
        {
            string path = relativePath.Replace('\\', '/');
            isReference = false;
            if (known.TryGetValue(path, out var keys)) return keys;
            if (path.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase))
            {
                isReference = true;
                path = path[(SyncPaths.ReferencesDir.Length + 1)..];
            }
            if (!path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase)) return null;
            var parsed = Parse(path);
            if (parsed == null) return null;
            // Only a path sync would have written for these keys.
            string expected = PeopleCodeSyncHandler.PathFor(parsed.Pairs.Select(p => Tuple.Create((int)p.Id, p.Value)).ToList());
            return string.Equals(expected, path, StringComparison.OrdinalIgnoreCase) ? parsed : null;
        }

        private static ProgramKeys? Parse(string path)
        {
            var segments = path.Split('/');
            string stem = segments[^1][..^".pcode".Length];
            var pairs = new List<(PSCLASSID, string)>();
            switch (segments[0].ToLowerInvariant())
            {
                case "app_packages" when segments.Length >= 3 && segments.Length <= 5:
                    return ProgramKeys.FromFields(PeopleCodeSyncHandler.AppClassFields(
                        string.Join(":", segments.Skip(1).Take(segments.Length - 2).Append(stem))));

                case "records" when segments.Length == 3:
                {
                    var parts = stem.Split('.');
                    if (parts.Length != 2) return null;
                    return ProgramKeys.FromFields(PeopleCodeSyncHandler.RecordFieldFields(segments[1], parts[0], parts[1]));
                }
                case "pages" when segments.Length == 3:
                    pairs.Add((PSCLASSID.PAGE, segments[1]));
                    pairs.Add((PSCLASSID.METHOD, stem));
                    break;

                case "components" when segments.Length >= 3 && segments.Length <= 4:
                {
                    int dot = segments[1].LastIndexOf('.');
                    if (dot <= 0) return null;
                    pairs.Add((PSCLASSID.COMPONENT, segments[1][..dot]));
                    pairs.Add((PSCLASSID.MARKET, segments[1][(dot + 1)..]));
                    var parts = stem.Split('.');
                    if (segments.Length == 4)
                    {
                        pairs.Add((PSCLASSID.RECORD, segments[2]));
                        if (parts.Length == 2) pairs.Add((PSCLASSID.FIELD, parts[0]));
                        else if (parts.Length != 1) return null;
                    }
                    else if (parts.Length != 1) return null;
                    pairs.Add((PSCLASSID.METHOD, parts[^1]));
                    break;
                }
                case "menus" when segments.Length == 3:
                {
                    var parts = stem.Split('.');
                    if (parts.Length != 3) return null;
                    pairs.Add((PSCLASSID.MENU, segments[1]));
                    pairs.Add((PSCLASSID.MENUBAR, parts[0]));
                    pairs.Add((PSCLASSID.MENUITEM, parts[1]));
                    pairs.Add((PSCLASSID.METHOD, parts[2]));
                    break;
                }
                case "component_interfaces" when segments.Length == 3:
                    pairs.Add((PSCLASSID.COMPONENTINTERFACE, segments[1]));
                    pairs.Add((PSCLASSID.METHOD, stem));
                    break;

                case "messages" when segments.Length == 3:
                    pairs.Add((PSCLASSID.MESSAGE, segments[1]));
                    pairs.Add((PSCLASSID.METHOD, stem));
                    break;

                case "messages" when segments.Length == 4 && segments[2].Equals("subscriptions", StringComparison.OrdinalIgnoreCase):
                {
                    var parts = stem.Split('.');
                    if (parts.Length != 2) return null;
                    pairs.Add((PSCLASSID.MESSAGE, segments[1]));
                    pairs.Add((PSCLASSID.SUBSCRIPTION, parts[0]));
                    pairs.Add((PSCLASSID.METHOD, parts[1]));
                    break;
                }
                default:
                    // App Engine PeopleCode needs keys the path doesn't fully carry (EFFDT); only synced ones are known.
                    return null;
            }
            return new ProgramKeys(pairs);
        }
    }
}
