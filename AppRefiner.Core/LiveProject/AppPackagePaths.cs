namespace AppRefiner.LiveProject
{
    /// <summary>
    /// The application packages an app class lives in, as project items: their keys (mirroring PSPACKAGEDEFN:
    /// APPLICATION_PACKAGE, PACKAGEROOT, PACKAGEQUALIFYPATH) and which of them a project lacks. App Designer adds an
    /// app class to a project without its packages; Improved Insert (<see cref="RequiredItems"/>) and code assist add them.
    /// </summary>
    public static class AppPackagePaths
    {
        public const int AppPackageType = 57;
        public const int AppPackagePeopleCodeType = 58;

        private const int ClassMethod = 12;
        private const int ClassApplicationPackage = 104;
        private const int ClassApplicationClass = 107;
        private const int ClassPackageRoot = 116;
        private const int ClassPackageQualifyPath = 117;

        /// <summary>
        /// Packages (outermost first) that added, unsaved app classes live in but the project
        /// lacks. A package the user removed (status 1) counts as present: that was deliberate.
        /// </summary>
        public static List<(string Path, IReadOnlyList<LiveProjectKey> Keys)> FindMissingPackages(LiveProjectState snap)
        {
            var result = new List<(string, IReadOnlyList<LiveProjectKey>)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in snap.Items)
            {
                if (item.ObjectType != AppPackagePeopleCodeType || item.Status != LiveProjectItemStatus.AddedUnsaved)
                    continue;

                var segments = PackageSegments(item.Keys);
                if (segments == null)
                {
                    Debug.Log($"AppPackagePaths: unrecognised app class keys [{LiveProjectKeyText.Format(item.Keys)}]");
                    continue;
                }

                foreach (var missing in MissingPackagesFor(snap, segments))
                    if (seen.Add(missing.Path)) result.Add(missing);
            }
            return result;
        }

        /// <summary>
        /// The packages of a class in <paramref name="packages"/> (root, then each subpackage) the project lacks,
        /// root first. Any type-57 item with the package's keys counts as present, whatever its status.
        /// </summary>
        public static List<(string Path, IReadOnlyList<LiveProjectKey> Keys)> MissingPackagesFor(
            LiveProjectState snap, IReadOnlyList<string> packages)
        {
            var present = snap.Items.Where(i => i.ObjectType == AppPackageType).ToList();
            var result = new List<(string, IReadOnlyList<LiveProjectKey>)>();
            for (int depth = 0; depth < packages.Count; depth++)
            {
                var keys = PackageKeys(packages, depth);
                if (!present.Any(p => p.HasKeys(keys)))
                    result.Add((string.Join(":", packages.Take(depth + 1)), keys));
            }
            return result;
        }

        // An app class item's keys are the package path (root, then each subpackage) followed by
        // APPLICATION_CLASS, with METHOD=OnExecute usually implicit.
        internal static List<string>? PackageSegments(IReadOnlyList<LiveProjectKey> keys)
        {
            int classIndex = -1;
            for (int i = 0; i < keys.Count; i++)
                if (keys[i].ClassId == ClassApplicationClass) { classIndex = i; break; }
            if (classIndex < 1) return null;
            if (keys[0].ClassId != ClassApplicationPackage) return null;

            var segments = new List<string>();
            for (int i = 0; i < classIndex; i++)
            {
                if (keys[i].ClassId == ClassMethod || string.IsNullOrWhiteSpace(keys[i].Value)) return null;
                segments.Add(keys[i].Value.Trim());
            }
            return segments;
        }

        public static IReadOnlyList<LiveProjectKey> PackageKeys(IReadOnlyList<string> segments, int depth) => new[]
        {
            new LiveProjectKey(ClassApplicationPackage, segments[depth]),
            new LiveProjectKey(ClassPackageRoot, segments[0]),
            new LiveProjectKey(ClassPackageQualifyPath, QualifyPath(segments, depth)),
        };

        /// <summary>
        /// The qualify path of the package at <paramref name="depth"/> (0 = root) of a package path given root first:
        /// "." for the root, ":" for its direct subpackages, else the path between the root and the package, without
        /// either (R:A:B -> "A"). The one rule for both PSPACKAGEDEFN.QUALIFYPATH (live-checked on delivered
        /// packages, 8.63) and a project item's Qualify Path key.
        /// </summary>
        /// <remarks>
        /// As a project key, the root (".") and a direct subpackage (":") are confirmed in a live project. Depth 2
        /// and deeper is assumed to match PSPACKAGEDEFN and isn't confirmed live yet.
        /// </remarks>
        public static string QualifyPath(IReadOnlyList<string> segments, int depth) =>
            depth == 0 ? "." : depth == 1 ? ":" : string.Join(":", segments.Skip(1).Take(depth - 1));
    }
}
