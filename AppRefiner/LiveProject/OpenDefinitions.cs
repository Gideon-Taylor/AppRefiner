namespace AppRefiner.LiveProject
{
    /// <summary>One definition open in an App Designer editor window.</summary>
    public sealed class OpenDefinition
    {
        /// <summary>The definition's keys, as project items report them. A PeopleCode window
        /// reports the event selected in its drop-down (METHOD key).</summary>
        public IReadOnlyList<LiveProjectKey> Keys { get; init; } = Array.Empty<LiveProjectKey>();

        /// <summary>The window caption.</summary>
        public string Title { get; init; } = string.Empty;

        /// <summary>App Designer's document class (RTTI name), for diagnostics.</summary>
        public string DocClass { get; init; } = string.Empty;

        /// <summary>The window has unsaved edits.</summary>
        public bool Modified { get; init; }

        /// <summary>The project workspace window itself.</summary>
        public bool IsProject { get; init; }

        /// <summary>The document class without RTTI decoration (".?AVCPSRedDoc@@" -> "CPSRedDoc").</summary>
        public string DocClassName =>
            DocClass.StartsWith(".?AV", StringComparison.Ordinal) && DocClass.EndsWith("@@", StringComparison.Ordinal)
                ? DocClass[4..^2]
                : DocClass;

        /// <summary>
        /// The project item for this definition, if the project has one. App Package PeopleCode
        /// items keep METHOD=OnExecute implicit, so a trailing OnExecute key is ignored on both sides.
        /// </summary>
        public LiveProjectItem? FindIn(LiveProjectState project)
        {
            var mine = WithoutImplicitMethod(Keys);
            return project.Items.FirstOrDefault(i => WithoutImplicitMethod(i.Keys).SequenceEqual(mine));
        }

        private const int ClassMethod = 12;

        private static IReadOnlyList<LiveProjectKey> WithoutImplicitMethod(IReadOnlyList<LiveProjectKey> keys) =>
            keys.Count > 1 && keys[^1].ClassId == ClassMethod &&
            string.Equals(keys[^1].Value, "OnExecute", StringComparison.OrdinalIgnoreCase)
                ? keys.Take(keys.Count - 1).ToList()
                : keys;
    }

    /// <summary>
    /// The definitions open in App Designer's editor windows (WM_AR_GET_OPEN_DEFINITIONS),
    /// whether or not they are in the project. See AppRefinerHook/ProjectState.h for the format.
    /// </summary>
    public sealed class OpenDefinitions
    {
        public const uint Magic = 0x44505241; // 'ARPD'
        public const uint SupportedVersion = 1;
        public const int HeaderSize = 24;

        public LiveProjectStatus Status { get; init; }
        public string Error { get; init; } = string.Empty;
        public IReadOnlyList<OpenDefinition> Definitions { get; init; } = Array.Empty<OpenDefinition>();

        /// <summary>Total block size from a header, or null if the header isn't recognized.</summary>
        public static int? ReadTotalSize(byte[] header)
        {
            if (header.Length < HeaderSize) return null;
            if (BitConverter.ToUInt32(header, 0) != Magic) return null;
            if (BitConverter.ToUInt32(header, 4) != SupportedVersion) return null;
            uint total = BitConverter.ToUInt32(header, 8);
            return total >= HeaderSize && total <= 64 * 1024 * 1024 ? (int)total : null;
        }

        public static OpenDefinitions Parse(byte[] data)
        {
            var r = new LiveProjectWireReader(data, data.Length);
            if (r.U32() != Magic) throw new FormatException("Not an open-definitions block");
            uint version = r.U32();
            if (version != SupportedVersion)
                throw new FormatException($"Open-definitions version {version}; this AppRefiner reads {SupportedVersion}");
            r.U32(); // totalSize
            var status = (LiveProjectStatus)r.I32();
            uint count = r.U32();
            uint errorChars = r.U32();
            string error = r.Chars(errorChars);

            var defs = new List<OpenDefinition>((int)Math.Min(count, 1024));
            for (uint i = 0; i < count; i++)
            {
                uint flags = r.U32();
                string title = r.Chars(r.U32());
                string docClass = r.Chars(r.U32());
                var keys = r.Keys();
                defs.Add(new OpenDefinition
                {
                    Modified = (flags & 1) != 0,
                    IsProject = (flags & 2) != 0,
                    Title = title,
                    DocClass = docClass,
                    Keys = keys,
                });
            }
            return new OpenDefinitions { Status = status, Error = error, Definitions = defs };
        }
    }
}
