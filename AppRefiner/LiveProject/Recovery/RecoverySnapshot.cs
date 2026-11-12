using System.Text.Json.Serialization;

namespace AppRefiner.LiveProject.Recovery
{
    /// <summary>How the App Designer session a snapshot belongs to ended, as far as AppRefiner saw.</summary>
    public enum RecoverySessionEnd
    {
        /// <summary>
        /// Still running when last written. If that process is gone, AppRefiner didn't see it end
        /// (AppRefiner closed first, or the machine went down), so it may have crashed.
        /// </summary>
        Running,
        /// <summary>Exited with code 0: the user closed App Designer and chose not to save the project.</summary>
        Closed,
        /// <summary>Exited with a non-zero code (an exception or a kill).</summary>
        Crashed,
    }

    /// <summary>
    /// The unsaved changes to the project open in one App Designer session: what project recovery
    /// offers to put back after App Designer goes away without saving them.
    /// </summary>
    public sealed class RecoverySnapshot
    {
        public const int CurrentVersion = 1;

        public int Version { get; set; } = CurrentVersion;

        public string Database { get; set; } = string.Empty;

        public string Oprid { get; set; } = string.Empty;

        public int ProcessId { get; set; }

        /// <summary>The process start time (UTC); with the id it tells a recycled process id apart.</summary>
        public DateTime ProcessStartUtc { get; set; }

        /// <summary>The open project's name; empty for a project that was never saved.</summary>
        public string ProjectName { get; set; } = string.Empty;

        /// <summary>When the project last changed.</summary>
        public DateTime TakenUtc { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public RecoverySessionEnd End { get; set; } = RecoverySessionEnd.Running;

        public int? ExitCode { get; set; }

        /// <summary>Only the pending items: added (status 2) or removed (status 1), not saved.</summary>
        public List<RecoveryItem> Items { get; set; } = new();

        [JsonIgnore]
        public bool IsNamedProject => ProjectName.Length > 0;

        [JsonIgnore]
        public string ProjectDisplayName => IsNamedProject ? ProjectName : "(new project, never saved)";

        [JsonIgnore]
        public string SessionKey => $"{ProcessId}-{ProcessStartUtc:yyyyMMddHHmmssfff}";

        /// <summary>A few words on how the session ended, for lists.</summary>
        public string DescribeEndShort() => End switch
        {
            RecoverySessionEnd.Closed => "Closed normally",
            RecoverySessionEnd.Crashed => "Closed unexpectedly",
            _ => "Unknown (not seen)",
        };

        /// <summary>One sentence on how the session ended, for the recovery offer.</summary>
        public string DescribeEnd() => End switch
        {
            RecoverySessionEnd.Closed => "App Designer was closed normally without saving the project.",
            RecoverySessionEnd.Crashed => "App Designer closed unexpectedly before the project was saved" +
                (ExitCode is int code ? $" (exit code 0x{code:X8})." : "."),
            _ => "App Designer closed before the project was saved. AppRefiner didn't see it close, " +
                 "so it may have crashed or the computer restarted.",
        };
    }

    /// <summary>One pending project item, as a snapshot reported it.</summary>
    public sealed class RecoveryItem
    {
        public int ObjectType { get; set; }

        public string ObjectTypeName { get; set; } = string.Empty;

        /// <summary>1 = removed (unsaved), 2 = added (unsaved); see <see cref="LiveProjectItemStatus"/>.</summary>
        public int Status { get; set; }

        public List<RecoveryKey> Keys { get; set; } = new();

        public RecoveryAttrs? Attrs { get; set; }

        [JsonIgnore]
        public bool IsRemoval => Status == LiveProjectItemStatus.RemovedUnsaved;

        public IReadOnlyList<LiveProjectKey> LiveKeys() => Keys.Select(k => new LiveProjectKey(k.ClassId, k.Value)).ToList();

        public LiveProjectItemAttrs LiveAttrs() => Attrs?.ToLive() ?? default;

        public static RecoveryItem From(LiveProjectItem item) => new()
        {
            ObjectType = item.ObjectType,
            ObjectTypeName = item.ObjectTypeName,
            Status = item.Status,
            Keys = item.Keys.Select(k => new RecoveryKey { ClassId = k.ClassId, Value = k.Value }).ToList(),
            Attrs = item.Attrs.Valid ? RecoveryAttrs.From(item.Attrs) : null,
        };

        /// <summary>The definition, for display: the key values joined with dots.</summary>
        public string DisplayName() => string.Join(".", Keys.Select(k => k.Value));
    }

    public sealed class RecoveryKey
    {
        public int ClassId { get; set; }
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>The item's Upgrade-tab values; see <see cref="LiveProjectItemAttrs"/>.</summary>
    public sealed class RecoveryAttrs
    {
        public int SourceStatus { get; set; }
        public int TargetStatus { get; set; }
        public int UpgradeAction { get; set; }
        public int TakeAction { get; set; }
        public int CopyDone { get; set; }
        public int Attr5 { get; set; }
        public ushort[] Flags { get; set; } = new ushort[4];

        public static RecoveryAttrs From(LiveProjectItemAttrs a) => new()
        {
            SourceStatus = a.SourceStatus,
            TargetStatus = a.TargetStatus,
            UpgradeAction = a.UpgradeAction,
            TakeAction = a.TakeAction,
            CopyDone = a.CopyDone,
            Attr5 = a.Attr5,
            Flags = new[] { a.Flag0, a.Flag1, a.Flag2, a.Flag3 },
        };

        public LiveProjectItemAttrs ToLive()
        {
            ushort Flag(int i) => Flags != null && Flags.Length > i ? Flags[i] : (ushort)0;
            return new LiveProjectItemAttrs(true, SourceStatus, TargetStatus, UpgradeAction, TakeAction,
                CopyDone, Attr5, Flag(0), Flag(1), Flag(2), Flag(3));
        }
    }
}
