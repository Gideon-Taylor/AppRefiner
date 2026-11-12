using AppRefiner.Database;
using System.Text;

namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Result of a project operation (insert item / open project) run by the hook DLL.
    /// </summary>
    /// <param name="Status">Hook status; Ok only means the call into App Designer was made.</param>
    /// <param name="AppResult">App Designer's raw return value. Its meaning is still being verified,
    /// so callers confirm the outcome with a fresh snapshot instead of trusting it.</param>
    /// <param name="Error">The hook's diagnostic when Status isn't Ok, or why the request failed.</param>
    public sealed record ProjectOperationResult(LiveProjectStatus Status, int AppResult, string Error)
    {
        public bool Succeeded => Status == LiveProjectStatus.Ok;

        /// <summary>
        /// Restore only: other items the insert added or changed, as they ended up. Inserting a
        /// view record always makes App Designer re-insert its SQL definition or query. Their
        /// Upgrade-tab values have already been put back; this is for telling the user. On
        /// NotApplied these are what App Designer added instead.
        /// </summary>
        public IReadOnlyList<LiveProjectItem> Collateral { get; init; } = Array.Empty<LiveProjectItem>();

        public static ProjectOperationResult Failed(string error) =>
            new(LiveProjectStatus.Fault, 0, error);
    }

    /// <summary>
    /// Wire format for WM_AR_PROJECT_OP requests and results; see AppRefinerHook/ProjectState.h.
    /// </summary>
    internal static class ProjectOperationWire
    {
        public const uint RequestMagic = 0x51505241; // 'ARPQ'
        public const uint RequestVersion = 3;
        public const uint ResultMagic = 0x52505241;  // 'ARPR'
        public const uint ResultVersion = 2;
        public const int ResultHeaderSize = 32;
        public const int MaxKeys = 7;

        public const uint OpInsertItem = 1;
        public const uint OpOpenProject = 2;
        public const uint OpRestoreItem = 3;
        public const uint OpRemoveItem = 4;

        public static byte[] BuildRequest(uint op, int flag, int objectType, LiveProjectItemAttrs attrs,
            string name, IReadOnlyList<LiveProjectKey> keys)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.Unicode);
            w.Write(RequestMagic);
            w.Write(RequestVersion);
            w.Write(op);
            w.Write(flag);
            w.Write(objectType);
            w.Write(attrs.Valid ? 1u : 0u);
            w.Write(attrs.SourceStatus);
            w.Write(attrs.TargetStatus);
            w.Write(attrs.UpgradeAction);
            w.Write(attrs.TakeAction);
            w.Write(attrs.CopyDone);
            w.Write(attrs.Attr5);
            w.Write(attrs.Flag0);
            w.Write(attrs.Flag1);
            w.Write(attrs.Flag2);
            w.Write(attrs.Flag3);
            w.Write((uint)name.Length);
            w.Write((uint)keys.Count);
            w.Write(Encoding.Unicode.GetBytes(name));
            foreach (var key in keys)
            {
                w.Write(key.ClassId);
                w.Write((uint)key.Value.Length);
                w.Write(Encoding.Unicode.GetBytes(key.Value));
            }
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>
        /// Reads the total size from an OpResult header, or null if it isn't a supported
        /// result for this op.
        /// </summary>
        public static int? ReadResultSize(byte[] header, uint opId)
        {
            if (header.Length < ResultHeaderSize) return null;
            if (BitConverter.ToUInt32(header, 0) != ResultMagic) return null;
            if (BitConverter.ToUInt32(header, 4) != ResultVersion) return null;
            if (BitConverter.ToUInt32(header, 12) != opId) return null;
            uint total = BitConverter.ToUInt32(header, 8);
            if (total < ResultHeaderSize || total > 16 * 1024 * 1024) return null;
            return (int)total;
        }

        /// <summary>Parses a complete OpResult block. Throws FormatException if malformed.</summary>
        public static ProjectOperationResult ParseResult(byte[] data, uint opId)
        {
            if (ReadResultSize(data, opId) is not int total || total > data.Length)
                throw new FormatException("Invalid operation result header");

            var r = new LiveProjectWireReader(data, total);
            r.Skip(16); // magic, version, totalSize, opId
            var status = (LiveProjectStatus)r.I32();
            int appResult = r.I32();
            uint errorChars = r.U32();
            uint collateralCount = r.U32();
            string error = r.Chars(errorChars);
            var collateral = r.Items(collateralCount);
            return new ProjectOperationResult(status, appResult, error) { Collateral = collateral };
        }
    }

    /// <summary>
    /// Text form of an item's keys: <c>CLASS=value; CLASS=value</c>, where CLASS is a
    /// <see cref="PSCLASSID"/> name or number. Used by the debug commands so a line copied
    /// from "List Project Items" can be pasted into "Insert Item".
    /// </summary>
    public static class LiveProjectKeyText
    {
        public static string Format(IEnumerable<LiveProjectKey> keys) =>
            string.Join("; ", keys.Select(k => $"{ClassName(k.ClassId)}={k.Value}"));

        public static string ClassName(int classId) =>
            Enum.IsDefined(typeof(PSCLASSID), classId) ? ((PSCLASSID)classId).ToString() : classId.ToString();

        /// <summary>
        /// Parses keys. Values are kept exactly as typed apart from surrounding whitespace.
        /// </summary>
        public static bool TryParse(string text, out List<LiveProjectKey> keys, out string? error)
        {
            keys = new List<LiveProjectKey>();
            error = null;
            foreach (var raw in text.Split(';'))
            {
                string part = raw.Trim();
                // A line pasted from "List Project Items" ends with a "[status]" marker.
                int marker = part.LastIndexOf(" [", StringComparison.Ordinal);
                if (part.EndsWith(']') && marker > 0) part = part[..marker].TrimEnd();
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    error = $"'{part}' isn't CLASS=value";
                    return false;
                }
                string cls = part[..eq].Trim();
                string value = part[(eq + 1)..].Trim();
                int classId;
                if (int.TryParse(cls, out int n)) classId = n;
                else if (Enum.TryParse(cls, true, out PSCLASSID named)) classId = (int)named;
                else
                {
                    error = $"Unknown class '{cls}'";
                    return false;
                }
                if (classId <= 0)
                {
                    error = $"Class '{cls}' is NONE";
                    return false;
                }
                keys.Add(new LiveProjectKey(classId, value));
            }
            if (keys.Count == 0 || keys.Count > ProjectOperationWire.MaxKeys)
            {
                error = $"Need 1 to {ProjectOperationWire.MaxKeys} keys, got {keys.Count}";
                return false;
            }
            return true;
        }
    }
}
