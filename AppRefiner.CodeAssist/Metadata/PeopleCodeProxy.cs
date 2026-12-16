namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Runs PeopleCode programs over the SQL proxy (ExecPeopleCode). The hook answers them only when ArPcExec.dll is
    /// beside it (<see cref="SqlProxyCapabilities.PeopleCode"/>); otherwise the run comes back Rejected.
    /// </summary>
    public static class PeopleCodeProxy
    {
        /// <summary>
        /// Compiles and runs <paramref name="program"/> on App Designer's UI thread against its
        /// signed-on session. The program must leave its outcome in a string variable named
        /// <c>&amp;result</c>; the hook returns that value. Unlike <see cref="SqlProxy.ExecSql(string, IReadOnlyList{string}?, int, uint, CancellationToken)"/>
        /// this is not read-only: programs can write through %Metadata, which is why commit is explicit
        /// (<see cref="PeopleCodeRunFlags.CommitOnOk"/>).
        /// </summary>
        public static PeopleCodeRunResult ExecPeopleCode(
            this SqlProxy proxy,
            string program,
            PeopleCodeRunFlags flags = PeopleCodeRunFlags.None,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(program))
            {
                return new PeopleCodeRunResult
                {
                    Status = SqlProxyStatus.BadRequest,
                    Stage = PeopleCodeRunStage.Compile,
                    Message = "Empty program",
                };
            }

            var writer = new SqlProxy.PayloadWriter();
            writer.WriteUInt32((uint)flags);
            writer.WriteWString(program);
            var (msgType, responsePayload) = proxy.Exchange(SqlProxyMsgType.ExecPeopleCode, writer.ToArray(), cancellationToken);

            if (msgType == SqlProxyMsgType.Error)
            {
                var err = SqlProxy.ReadErrorPayload(responsePayload);
                return new PeopleCodeRunResult { Status = err.status, Message = ProgramErrorMessage(err.message, program.Length) };
            }

            if (msgType != SqlProxyMsgType.ExecPeopleCodeResult)
            {
                throw new InvalidOperationException($"SqlProxy.ExecPeopleCode: unexpected msgType {msgType}");
            }

            var reader = new SqlProxy.PayloadReader(responsePayload);
            return new PeopleCodeRunResult
            {
                Status = (SqlProxyStatus)reader.ReadUInt32(),
                Stage = (PeopleCodeRunStage)reader.ReadUInt32(),
                EvalRc = reader.ReadInt32(),
                Committed = reader.ReadUInt32(),
                Message = reader.ReadWString(),
                ResultText = reader.ReadWString(),
            };
        }

        /// <summary>
        /// The hook's refusal of a request, as shown to the developer: a program longer than an older hook reads
        /// (<see cref="SqlProxyProtocol.LegacyMaxProgramChars"/>) comes back as "bad program text", which means that hook
        /// predates <see cref="SqlProxyProtocol.MaxProgramChars"/> and needs rebuilding.
        /// </summary>
        public static string ProgramErrorMessage(string hookMessage, int programChars) =>
            programChars > SqlProxyProtocol.LegacyMaxProgramChars && hookMessage.Contains("bad program text", StringComparison.OrdinalIgnoreCase)
                ? $"{hookMessage}: the program is {programChars:N0} characters, more than this AppRefiner hook reads " +
                  $"({SqlProxyProtocol.LegacyMaxProgramChars:N0}). Rebuild the AppRefiner hook (AppRefinerHook) and restart App Designer."
                : hookMessage;
    }

    /// <summary>Outcome of <see cref="PeopleCodeProxy.ExecPeopleCode"/>.</summary>
    public sealed class PeopleCodeRunResult
    {
        public SqlProxyStatus Status { get; init; }
        public PeopleCodeRunStage Stage { get; init; }
        public int EvalRc { get; init; }
        /// <summary>1 = committed, 2 = rolled back, 0 = neither (no commit requested, or it failed).</summary>
        public uint Committed { get; init; }
        /// <summary>Compile error text or failure description.</summary>
        public string Message { get; init; } = string.Empty;
        /// <summary>Value the program left in &amp;result.</summary>
        public string ResultText { get; init; } = string.Empty;

        public bool Succeeded => Status == SqlProxyStatus.Ok && Stage == PeopleCodeRunStage.Done;
        public bool ResultIsOk => Succeeded && ResultText.StartsWith("OK", StringComparison.Ordinal);
        public bool WasCommitted => Committed == 1;
        public bool WasRolledBack => Committed == 2;
    }
}
