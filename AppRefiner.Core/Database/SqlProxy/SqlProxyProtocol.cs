using System.Runtime.InteropServices;

namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Shared wire protocol with AppRefinerHook (SqlProxyProtocol.h). Keep values identical.
    /// </summary>
    public static class SqlProxyProtocol
    {
        public const uint Magic = 0x51535241; // 'ARSQ'
        public const uint Version = 1;
        public const int MaxFrameBytes = 16 * 1024 * 1024;

        /// <summary>Longest ExecPeopleCode program the hook reads (kMaxProgramChars): 4M characters.</summary>
        public const int MaxProgramChars = 4 * 1024 * 1024;

        /// <summary>What a hook built before kMaxProgramChars reads (kMaxSqlChars): a longer program is refused as "bad program text".</summary>
        public const int LegacyMaxProgramChars = 256 * 1024;
        public const int FrameHeaderSize = 24;
        public const int AttachInfoSize = 32;

        public const uint WM_USER = 0x0400;
        public const uint WM_AR_SQLPROXY_ATTACH = WM_USER + 1013;
        public const uint WM_AR_SQLPROXY_PUMP = WM_USER + 1014;
    }

    public enum SqlProxyMsgType : uint
    {
        Hello = 1,
        Ping = 2,
        Pong = 3,
        ExecSql = 4,
        ExecSqlResult = 5,
        Error = 6,
        /// <summary>Compile + run PeopleCode on App Designer's UI thread (hook PeopleCodeRunner.h).</summary>
        ExecPeopleCode = 7,
        ExecPeopleCodeResult = 8,
    }

    /// <summary>Flags for <see cref="SqlProxyMsgType.ExecPeopleCode"/> (hook kPcFlag*).</summary>
    [Flags]
    public enum PeopleCodeRunFlags : uint
    {
        None = 0,
        /// <summary>Commit the session if &amp;result starts with "OK", otherwise roll back.</summary>
        CommitOnOk = 0x1,
        /// <summary>
        /// Run with the definition managers in patch mode (what Change Assistant uses), restored afterwards.
        /// Needed for application package saves: in the normal mode a package save first deletes every row under
        /// its PACKAGEROOT, so saving one level loses the rest of the tree; in patch mode it replaces only its own rows.
        /// </summary>
        PatchMode = 0x2,
    }

    /// <summary>Where a PeopleCode run stopped (hook PcStage).</summary>
    public enum PeopleCodeRunStage : uint
    {
        None = 0,
        Resolve = 1,
        Compile = 2,
        Run = 3,
        Result = 4,
        Commit = 5,
        Done = 6,
        /// <summary>Patch mode was asked for but couldn't be set: nothing ran.</summary>
        Mode = 7,
    }

    public enum SqlProxyStatus : uint
    {
        Ok = 0,
        NotAttached = 1,
        NotSignedOn = 2,
        SamError = 3,
        Busy = 4,
        BadRequest = 5,
        Rejected = 6,
        Truncated = 7,
        VersionMismatch = 8,
        Disconnected = 9,
    }

    /// <summary>Bind / column / cell type codes (see SQL-Proxy-Type-Catalog.md).</summary>
    public enum SqlProxyValueType : uint
    {
        Null = 0,
        String = 1,
        Int32 = 2,
        LongRaw = 3,
        LongText = 4,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SqlProxyFrameHeader
    {
        public uint Magic;
        public uint Version;
        public uint MsgType;
        public uint RequestId;
        public uint Flags;
        public uint PayloadLen;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SqlProxyAttachInfo
    {
        public uint Magic;
        public uint Version;
        public uint StructSize;
        public uint Flags;
        public ulong RequestReadHandle;
        public ulong ResponseWriteHandle;
    }
}
