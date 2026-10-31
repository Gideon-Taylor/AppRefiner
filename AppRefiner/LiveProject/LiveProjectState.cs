using System.Text;

namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Mirrors ArProjectState::Status in AppRefinerHook/ProjectState.h.
    /// </summary>
    public enum LiveProjectStatus
    {
        Ok = 0,
        NotInitialized = 1,
        NoProject = 2,
        Unsupported = 3,
        Fault = 4,
    }

    /// <summary>One key of a project item (PSCLASSID + value).</summary>
    public readonly record struct LiveProjectKey(int ClassId, string Value);

    /// <summary>
    /// An item in App Designer's in-memory project, including items added but not yet saved.
    /// </summary>
    public sealed class LiveProjectItem
    {
        /// <summary>App Designer's object type; the same numbering as PSPROJECTITEM.OBJECTTYPE.</summary>
        public int ObjectType { get; init; }

        /// <summary>App Designer's localized display name for the object type. May be empty.</summary>
        public string ObjectTypeName { get; init; } = string.Empty;

        /// <summary>
        /// Raw per-item status from App Designer. Not yet understood: App Designer's own lookup
        /// hides 1 and save drops 3, so removed-but-unsaved items probably carry one of those.
        /// </summary>
        public int Status { get; init; }

        public IReadOnlyList<LiveProjectKey> Keys { get; init; } = Array.Empty<LiveProjectKey>();
    }

    /// <summary>Identifies a loaded PeopleTools module build.</summary>
    public readonly record struct ModuleFingerprint(ushort V1, ushort V2, ushort V3, ushort V4, uint TimeDateStamp, uint SizeOfImage)
    {
        public bool Loaded => TimeDateStamp != 0 || SizeOfImage != 0;

        public override string ToString() => Loaded
            ? $"{V1}.{V2}.{V3}.{V4} ts=0x{TimeDateStamp:X8} size=0x{SizeOfImage:X}"
            : "not loaded";
    }

    /// <summary>
    /// Snapshot of the project open in App Designer, read from the hook DLL
    /// (WM_AR_GET_PROJECT_STATE). Wire format: AppRefinerHook/ProjectState.h.
    /// </summary>
    public sealed class LiveProjectState
    {
        public const uint Magic = 0x53505241; // 'ARPS'
        public const uint SupportedVersion = 2;
        public const int HeaderSize = 80;

        public LiveProjectStatus Status { get; init; }

        /// <summary>Project name. Empty for a new project that has never been saved.</summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>The hook's diagnostic when <see cref="Status"/> isn't Ok.</summary>
        public string Error { get; init; } = string.Empty;

        /// <summary>Items in App Designer's tree order (sorted by object type).</summary>
        public IReadOnlyList<LiveProjectItem> Items { get; init; } = Array.Empty<LiveProjectItem>();

        /// <summary>Item-tree offset derived from App Designer's code (0 if not derived yet).</summary>
        public int TreeOffset { get; init; }

        /// <summary>Item status offset derived from App Designer's code (0 if not derived yet).</summary>
        public int StatusOffset { get; init; }

        /// <summary>Number of object types derived from App Designer's code (0 if not derived yet).</summary>
        public int ObjectTypeCount { get; init; }

        public ModuleFingerprint PsprjFingerprint { get; init; }

        public ModuleFingerprint PsideFingerprint { get; init; }

        /// <summary>One-line summary of the build and derived layout, for logs.</summary>
        public string DescribeEnvironment() =>
            $"pside {PsideFingerprint}; psprj {PsprjFingerprint}; " +
            $"treeOffset=0x{TreeOffset:X} statusOffset=0x{StatusOffset:X} objectTypeCount=0x{ObjectTypeCount:X}";

        /// <summary>
        /// Reads the total size from a region header, or null if the header isn't a
        /// supported project-state header.
        /// </summary>
        public static int? ReadTotalSize(byte[] header)
        {
            if (header.Length < HeaderSize) return null;
            if (BitConverter.ToUInt32(header, 0) != Magic) return null;
            if (BitConverter.ToUInt32(header, 4) != SupportedVersion) return null;
            uint total = BitConverter.ToUInt32(header, 8);
            if (total < HeaderSize || total > int.MaxValue) return null;
            return (int)total;
        }

        /// <summary>
        /// Parses a complete region (header included). Throws <see cref="FormatException"/>
        /// if the data is malformed.
        /// </summary>
        public static LiveProjectState Parse(byte[] data)
        {
            if (ReadTotalSize(data) is not int total || total > data.Length)
                throw new FormatException("Invalid project state header");

            var reader = new Reader(data, total);
            reader.Skip(12); // magic, version, totalSize
            var status = (LiveProjectStatus)reader.I32();
            uint itemCount = reader.U32();
            uint nameChars = reader.U32();
            uint errorChars = reader.U32();
            reader.Skip(4);
            int treeOffset = reader.I32();
            int statusOffset = reader.I32();
            int objectTypeCount = reader.I32();
            reader.Skip(4);
            var psprj = reader.Fingerprint();
            var pside = reader.Fingerprint();

            string name = reader.Chars(nameChars);
            string error = reader.Chars(errorChars);

            var items = new List<LiveProjectItem>((int)Math.Min(itemCount, 4096));
            for (uint i = 0; i < itemCount; i++)
            {
                int objectType = reader.I32();
                int itemStatus = reader.I32();
                string typeName = reader.Chars(reader.U32());
                uint keyCount = reader.U32();
                var keys = new List<LiveProjectKey>((int)Math.Min(keyCount, 16));
                for (uint k = 0; k < keyCount; k++)
                {
                    int classId = reader.I32();
                    string value = reader.Chars(reader.U32());
                    keys.Add(new LiveProjectKey(classId, value));
                }
                items.Add(new LiveProjectItem
                {
                    ObjectType = objectType,
                    ObjectTypeName = typeName,
                    Status = itemStatus,
                    Keys = keys,
                });
            }

            return new LiveProjectState
            {
                Status = status,
                Name = name,
                Error = error,
                Items = items,
                TreeOffset = treeOffset,
                StatusOffset = statusOffset,
                ObjectTypeCount = objectTypeCount,
                PsprjFingerprint = psprj,
                PsideFingerprint = pside,
            };
        }

        private sealed class Reader
        {
            private readonly byte[] data;
            private readonly int end;
            private int pos;

            public Reader(byte[] data, int end)
            {
                this.data = data;
                this.end = end;
            }

            private void Need(long bytes)
            {
                if (bytes < 0 || pos + bytes > end)
                    throw new FormatException($"Project state truncated at offset {pos}");
            }

            public void Skip(int bytes) { Need(bytes); pos += bytes; }

            public ushort U16() { Need(2); ushort v = BitConverter.ToUInt16(data, pos); pos += 2; return v; }

            public int I32() { Need(4); int v = BitConverter.ToInt32(data, pos); pos += 4; return v; }

            public uint U32() { Need(4); uint v = BitConverter.ToUInt32(data, pos); pos += 4; return v; }

            public ModuleFingerprint Fingerprint() =>
                new(U16(), U16(), U16(), U16(), U32(), U32());

            public string Chars(uint count)
            {
                long bytes = (long)count * 2;
                Need(bytes);
                string s = Encoding.Unicode.GetString(data, pos, (int)bytes);
                pos += (int)bytes;
                return s;
            }
        }
    }
}
