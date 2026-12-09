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
        InvalidArgument = 5,
        /// <summary>A project operation (insert/open) is running; try again shortly.</summary>
        Busy = 6,
        /// <summary>Restore: App Designer returned, but the item isn't added or saved afterwards.</summary>
        NotApplied = 7,
    }

    /// <summary>Per-item status in App Designer's project tree (confirmed on 8.61).</summary>
    public static class LiveProjectItemStatus
    {
        /// <summary>Removed from the project; the removal isn't saved yet.</summary>
        public const int RemovedUnsaved = 1;

        /// <summary>Added to the project; the addition isn't saved yet.</summary>
        public const int AddedUnsaved = 2;

        /// <summary>In the project and saved.</summary>
        public const int Saved = 3;

        public static string Describe(int status) => status switch
        {
            RemovedUnsaved => "removed (unsaved)",
            AddedUnsaved => "added (unsaved)",
            Saved => "saved",
            _ => $"status {status}",
        };
    }

    /// <summary>One key of a project item (PSCLASSID + value).</summary>
    public readonly record struct LiveProjectKey(int ClassId, string Value);

    /// <summary>
    /// An item in App Designer's in-memory project, including items added but not yet saved.
    /// </summary>
    /// <summary>
    /// An item's Upgrade-tab values, raw from App Designer's project tree. App Designer's save
    /// writes them to PSPROJECTITEM. Several fields aren't identified yet, so all of them are
    /// recorded and put back as they were.
    /// </summary>
    public readonly record struct LiveProjectItemAttrs(
        bool Valid,
        int SourceStatus,
        int TargetStatus,
        int UpgradeAction,
        int TakeAction,
        int CopyDone,
        int Attr5,
        ushort Flag0,
        ushort Flag1,
        ushort Flag2,
        ushort Flag3)
    {
        public const int WireSize = 36;

        public static string ActionName(int action) => action switch
        {
            0 => "Copy",
            1 => "Delete",
            2 => "None",
            3 => "CopyProp",
            _ => $"action {action}",
        };

        /// <summary>Short form for display, e.g. "Copy/Yes".</summary>
        public string Describe() => !Valid
            ? "no upgrade values"
            : $"{ActionName(UpgradeAction)}/{(TakeAction == 1 ? "Yes" : TakeAction == 0 ? "No" : TakeAction.ToString())}";

        /// <summary>Every field, for diagnosing a restore whose values didn't stick.</summary>
        public string DescribeAll() => !Valid
            ? "no upgrade values"
            : $"source={SourceStatus} target={TargetStatus} action={UpgradeAction} take={TakeAction} " +
              $"copyDone={CopyDone} attr5={Attr5} flags={Flag0},{Flag1},{Flag2},{Flag3}";
    }

    public sealed class LiveProjectItem
    {
        /// <summary>App Designer's object type; the same numbering as PSPROJECTITEM.OBJECTTYPE.</summary>
        public int ObjectType { get; init; }

        /// <summary>App Designer's localized display name for the object type. May be empty.</summary>
        public string ObjectTypeName { get; init; } = string.Empty;

        /// <summary>Per-item status; see <see cref="LiveProjectItemStatus"/>.</summary>
        public int Status { get; init; }

        /// <summary>Upgrade-tab values. Record these to restore the item exactly.</summary>
        public LiveProjectItemAttrs Attrs { get; init; }

        public IReadOnlyList<LiveProjectKey> Keys { get; init; } = Array.Empty<LiveProjectKey>();

        /// <summary>Whether the item has an unsaved addition or removal.</summary>
        public bool IsPending => Status == LiveProjectItemStatus.RemovedUnsaved || Status == LiveProjectItemStatus.AddedUnsaved;

        /// <summary>
        /// Same definition: same object type and the same (classId, value) key sequence.
        /// Values are compared exactly, as stored.
        /// </summary>
        public bool SameDefinition(int objectType, IReadOnlyList<LiveProjectKey> keys) =>
            ObjectType == objectType && Keys.SequenceEqual(keys);

        /// <summary>Same key sequence, ignoring object type (keys identify the definition).</summary>
        /// <summary>
        /// Same keys, ignoring trailing empty slots (class 0, blank value): App Designer keeps one on a
        /// root-level App Package PeopleCode item it inserted, not on one loaded from a saved project.
        /// Matches the hook's SameItem.
        /// </summary>
        public bool HasKeys(IReadOnlyList<LiveProjectKey> keys) =>
            Keys.Take(SignificantKeyCount(Keys)).SequenceEqual(keys.Take(SignificantKeyCount(keys)));

        public static int SignificantKeyCount(IReadOnlyList<LiveProjectKey> keys)
        {
            int n = keys.Count;
            while (n > 0 && keys[n - 1].ClassId == 0 && string.IsNullOrWhiteSpace(keys[n - 1].Value)) n--;
            return n;
        }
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
        public const uint SupportedVersion = 4;
        public const int HeaderSize = 96;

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

        /// <summary>Project-name buffer offset derived from App Designer's code (0 if not derived yet).</summary>
        public int NameOffset { get; init; }

        public ModuleFingerprint PsprjFingerprint { get; init; }

        public ModuleFingerprint PsideFingerprint { get; init; }

        public ModuleFingerprint PscmnutilsFingerprint { get; init; }

        /// <summary>One-line summary of the build and derived layout, for logs.</summary>
        public string DescribeEnvironment() =>
            $"pside {PsideFingerprint}; psprj {PsprjFingerprint}; pscmnutils64 {PscmnutilsFingerprint}; " +
            $"treeOffset=0x{TreeOffset:X} statusOffset=0x{StatusOffset:X} nameOffset=0x{NameOffset:X} " +
            $"objectTypeCount=0x{ObjectTypeCount:X}";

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

            var reader = new LiveProjectWireReader(data, total);
            reader.Skip(12); // magic, version, totalSize
            var status = (LiveProjectStatus)reader.I32();
            uint itemCount = reader.U32();
            uint nameChars = reader.U32();
            uint errorChars = reader.U32();
            reader.Skip(4);
            int treeOffset = reader.I32();
            int statusOffset = reader.I32();
            int objectTypeCount = reader.I32();
            int nameOffset = reader.I32();
            var psprj = reader.Fingerprint();
            var pside = reader.Fingerprint();
            var pscmnutils = reader.Fingerprint();

            string name = reader.Chars(nameChars);
            string error = reader.Chars(errorChars);

            var items = reader.Items(itemCount);

            return new LiveProjectState
            {
                Status = status,
                Name = name,
                Error = error,
                Items = items,
                TreeOffset = treeOffset,
                StatusOffset = statusOffset,
                ObjectTypeCount = objectTypeCount,
                NameOffset = nameOffset,
                PsprjFingerprint = psprj,
                PsideFingerprint = pside,
                PscmnutilsFingerprint = pscmnutils,
            };
        }

    }

    /// <summary>
    /// Bounds-checked reader for the hook's wire formats (snapshot and op result).
    /// Throws <see cref="FormatException"/> on truncated data.
    /// </summary>
    internal sealed class LiveProjectWireReader
    {
        private readonly byte[] data;
        private readonly int end;
        private int pos;

        public LiveProjectWireReader(byte[] data, int end)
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

        public LiveProjectItemAttrs Attrs() =>
            new(U32() != 0, I32(), I32(), I32(), I32(), I32(), I32(), U16(), U16(), U16(), U16());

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

        /// <summary>Reads a key count followed by that many keys (classId, value).</summary>
        public List<LiveProjectKey> Keys()
        {
            uint keyCount = U32();
            var keys = new List<LiveProjectKey>((int)Math.Min(keyCount, 16));
            for (uint k = 0; k < keyCount; k++)
            {
                int classId = I32();
                string value = Chars(U32());
                keys.Add(new LiveProjectKey(classId, value));
            }
            return keys;
        }

        /// <summary>Reads items in the layout shared by the snapshot and the op result.</summary>
        public List<LiveProjectItem> Items(uint count)
        {
            var items = new List<LiveProjectItem>((int)Math.Min(count, 4096));
            for (uint i = 0; i < count; i++)
            {
                int objectType = I32();
                int status = I32();
                var attrs = Attrs();
                string typeName = Chars(U32());
                var keys = Keys();
                items.Add(new LiveProjectItem
                {
                    ObjectType = objectType,
                    ObjectTypeName = typeName,
                    Status = status,
                    Attrs = attrs,
                    Keys = keys,
                });
            }
            return items;
        }
    }
}
