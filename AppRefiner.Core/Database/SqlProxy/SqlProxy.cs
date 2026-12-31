using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Client for the SAM SQL proxy (the hook inside App Designer, or a helper process that signed on itself): frames
    /// requests over an <see cref="ISqlProxyChannel"/> and runs SELECT-only queries against the signed-on session.
    /// In AppRefiner, <c>AppDesignerSqlProxy.TryAttach</c> makes one for an App Designer process.
    /// </summary>
    public sealed class SqlProxy : IDisposable
    {
        private readonly object ioLock = new();
        private ISqlProxyChannel? channel;
        private uint nextRequestId = 1;
        private bool disposed;

        /// <summary>A client over <paramref name="channel"/>, already connected to a proxy (the hook in App Designer, or a helper process).</summary>
        public SqlProxy(ISqlProxyChannel channel)
        {
            this.channel = channel ?? throw new ArgumentNullException(nameof(channel));
        }

        public bool IsAttached => !disposed && channel != null;

        public SqlProxyPong Ping(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            lock (ioLock)
            {
                uint id = nextRequestId++;
                WriteFrame(SqlProxyMsgType.Ping, id, Array.Empty<byte>());
                var (msgType, requestId, payload) = ReadFrame(cancellationToken);
                if (requestId != id)
                {
                    throw new InvalidOperationException($"SqlProxy.Ping: response id {requestId} != {id}");
                }

                if (msgType == SqlProxyMsgType.Error)
                {
                    var err = ReadErrorPayload(payload);
                    return new SqlProxyPong { Status = err.status, DbType = null };
                }

                if (msgType != SqlProxyMsgType.Pong && msgType != SqlProxyMsgType.Hello)
                {
                    throw new InvalidOperationException($"SqlProxy.Ping: unexpected msgType {msgType}");
                }

                var reader = new PayloadReader(payload);
                uint status = reader.ReadUInt32();
                string? dbType = reader.Remaining >= 4 ? reader.ReadWString() : null;
                // Hooks built before capabilities stop after dbType
                uint caps = reader.Remaining >= 4 ? reader.ReadUInt32() : 0;
                return new SqlProxyPong
                {
                    Status = (SqlProxyStatus)status,
                    DbType = string.IsNullOrEmpty(dbType) ? null : dbType,
                    Capabilities = (SqlProxyCapabilities)caps,
                };
            }
        }

        /// <summary>
        /// Convenience: string binds; result layout from SAM describe (SamNumResultCols / SamDescribeCol).
        /// </summary>
        public SqlProxyResult ExecSql(
            string sql,
            IReadOnlyList<string>? binds = null,
            int maxRows = 100,
            uint defaultStringChars = 512,
            CancellationToken cancellationToken = default)
        {
            var bindList = binds?.Select(SqlProxyBind.String).ToList() ?? new List<SqlProxyBind>();
            return ExecSql(sql, bindList, columnOverrides: null, maxRows, defaultStringChars, cancellationToken);
        }

        /// <summary>
        /// Preferred ExecSql: binds typed; columns discovered via SAM describe unless
        /// <paramref name="columnOverrides"/> is non-empty (test/legacy override only).
        /// </summary>
        public SqlProxyResult ExecSql(
            string sql,
            IReadOnlyList<SqlProxyBind>? binds,
            IReadOnlyList<SqlProxyColumnSpec>? columnOverrides = null,
            int maxRows = 100,
            uint defaultStringChars = 512,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(sql))
            {
                return new SqlProxyResult
                {
                    Status = SqlProxyStatus.BadRequest,
                    ErrorMessage = "Empty SQL",
                };
            }

            if (!IsSelectOnly(sql))
            {
                return new SqlProxyResult
                {
                    Status = SqlProxyStatus.Rejected,
                    ErrorMessage = "Only SELECT statements are allowed",
                };
            }

            lock (ioLock)
            {
                uint id = nextRequestId++;
                byte[] payload = BuildExecSqlPayload(sql, binds, columnOverrides, maxRows, defaultStringChars);
                WriteFrame(SqlProxyMsgType.ExecSql, id, payload);
                var (msgType, requestId, responsePayload) = ReadFrame(cancellationToken);
                if (requestId != id)
                {
                    throw new InvalidOperationException($"SqlProxy.ExecSql: response id {requestId} != {id}");
                }

                if (msgType == SqlProxyMsgType.Error)
                {
                    var err = ReadErrorPayload(responsePayload);
                    return new SqlProxyResult
                    {
                        Status = err.status,
                        ErrorMessage = err.message,
                    };
                }

                if (msgType != SqlProxyMsgType.ExecSqlResult)
                {
                    throw new InvalidOperationException($"SqlProxy.ExecSql: unexpected msgType {msgType}");
                }

                var result = ParseExecSqlResult(responsePayload);
                SqlProxyReturnCodes.Record(sql, result);
                return result;
            }
        }

        /// <summary>
        /// One request and its response, for message types this client has no method for (a plugin's own, such as
        /// ExecPeopleCode). The response's request id is checked; <see cref="SqlProxyMsgType.Error"/> comes back as it is
        /// (read it with <see cref="ReadErrorPayload"/>).
        /// </summary>
        public (SqlProxyMsgType MsgType, byte[] Payload) Exchange(SqlProxyMsgType msgType, byte[] payload, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            lock (ioLock)
            {
                uint id = nextRequestId++;
                WriteFrame(msgType, id, payload);
                var (responseType, requestId, responsePayload) = ReadFrame(cancellationToken);
                if (requestId != id)
                {
                    throw new InvalidOperationException($"SqlProxy.Exchange({msgType}): response id {requestId} != {id}");
                }
                return (responseType, responsePayload);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                channel?.Dispose();
            }
            catch { /* ignore */ }
            channel = null;
        }

        #region Framing

        private void WriteFrame(SqlProxyMsgType msgType, uint requestId, byte[] payload)
        {
            var io = channel ?? throw new ObjectDisposedException(nameof(SqlProxy));

            if (payload.Length > SqlProxyProtocol.MaxFrameBytes - SqlProxyProtocol.FrameHeaderSize)
            {
                throw new InvalidOperationException("SqlProxy payload too large");
            }

            var hdr = new SqlProxyFrameHeader
            {
                Magic = SqlProxyProtocol.Magic,
                Version = SqlProxyProtocol.Version,
                MsgType = (uint)msgType,
                RequestId = requestId,
                Flags = 0,
                PayloadLen = (uint)payload.Length,
            };

            byte[] headerBytes = StructureToBytes(hdr);
            io.Write(headerBytes);
            if (payload.Length > 0)
            {
                io.Write(payload);
            }
        }

        private (SqlProxyMsgType msgType, uint requestId, byte[] payload) ReadFrame(CancellationToken cancellationToken)
        {
            var io = channel ?? throw new ObjectDisposedException(nameof(SqlProxy));

            cancellationToken.ThrowIfCancellationRequested();

            byte[] headerBytes = io.Read(SqlProxyProtocol.FrameHeaderSize);
            var hdr = BytesToStructure<SqlProxyFrameHeader>(headerBytes);

            if (hdr.Magic != SqlProxyProtocol.Magic)
            {
                throw new InvalidOperationException("SqlProxy: bad response magic");
            }

            if (hdr.Version != SqlProxyProtocol.Version)
            {
                throw new InvalidOperationException($"SqlProxy: version mismatch ({hdr.Version})");
            }

            if (hdr.PayloadLen > SqlProxyProtocol.MaxFrameBytes - SqlProxyProtocol.FrameHeaderSize)
            {
                throw new InvalidOperationException("SqlProxy: response payload too large");
            }

            byte[] payload = hdr.PayloadLen == 0
                ? Array.Empty<byte>()
                : io.Read((int)hdr.PayloadLen);

            return ((SqlProxyMsgType)hdr.MsgType, hdr.RequestId, payload);
        }

        private static byte[] BuildExecSqlPayload(
            string sql,
            IReadOnlyList<SqlProxyBind>? binds,
            IReadOnlyList<SqlProxyColumnSpec>? columnOverrides,
            int maxRows,
            uint defaultStringChars)
        {
            var w = new PayloadWriter();
            w.WriteUInt32(0); // flags
            w.WriteWString(sql);

            int bindCount = binds?.Count ?? 0;
            w.WriteUInt32((uint)bindCount);
            if (binds != null)
            {
                foreach (var b in binds)
                {
                    w.WriteUInt32((uint)b.Type);
                    if (b.Type == SqlProxyValueType.Int32)
                    {
                        w.WriteInt32(b.IntValue);
                    }
                    else
                    {
                        w.WriteWString(b.StringValue ?? string.Empty);
                    }
                }
            }

            // colCount 0 = SAM describe path (preferred)
            int colCount = columnOverrides?.Count ?? 0;
            w.WriteUInt32((uint)colCount);
            if (columnOverrides != null)
            {
                foreach (var col in columnOverrides)
                {
                    w.WriteUInt32((uint)col.Type);
                    w.WriteUInt32(col.MaxSize);
                }
            }

            w.WriteUInt32((uint)Math.Max(1, maxRows));
            w.WriteUInt32(defaultStringChars == 0 ? 512u : defaultStringChars);
            return w.ToArray();
        }

        private static SqlProxyResult ParseExecSqlResult(byte[] payload)
        {
            var r = new PayloadReader(payload);
            var status = (SqlProxyStatus)r.ReadUInt32();
            int samRc = unchecked((int)r.ReadUInt32());
            string error = r.ReadWString();
            int colCount = (int)r.ReadUInt32();

            var columns = new List<SqlProxyColumnInfo>(colCount);
            for (int i = 0; i < colCount; i++)
            {
                columns.Add(new SqlProxyColumnInfo
                {
                    Name = r.ReadWString(),
                    Type = (SqlProxyValueType)r.ReadUInt32(),
                    SamTypeId = r.ReadInt32(),
                });
            }

            int rowCount = (int)r.ReadUInt32();

            var cells = new List<SqlProxyCell>();
            int expected = colCount * rowCount;
            for (int i = 0; i < expected; i++)
            {
                var cellType = (SqlProxyValueType)r.ReadUInt32();
                switch (cellType)
                {
                    case SqlProxyValueType.String:
                        cells.Add(new SqlProxyCell
                        {
                            Type = SqlProxyValueType.String,
                            StringValue = r.ReadWString(),
                        });
                        break;
                    case SqlProxyValueType.Int32:
                        cells.Add(new SqlProxyCell
                        {
                            Type = SqlProxyValueType.Int32,
                            IntValue = r.ReadInt32(),
                        });
                        break;
                    case SqlProxyValueType.LongRaw:
                        cells.Add(new SqlProxyCell
                        {
                            Type = SqlProxyValueType.LongRaw,
                            Bytes = r.ReadBytes(),
                        });
                        break;
                    case SqlProxyValueType.LongText:
                        cells.Add(new SqlProxyCell
                        {
                            Type = SqlProxyValueType.LongText,
                            StringValue = r.ReadWString(),
                            Bytes = r.ReadBytes(),
                        });
                        break;
                    default:
                        cells.Add(new SqlProxyCell { Type = SqlProxyValueType.Null });
                        break;
                }
            }

            SamCodes? codes = null;
            if (r.Remaining >= 12)
            {
                uint ran = r.ReadUInt32();
                int exec = r.ReadInt32(), last = r.ReadInt32();
                codes = new SamCodes((ran & SamCodes.AfterExec) != 0 ? exec : null, (ran & SamCodes.FetchedFirst) != 0 ? samRc : null,
                    (ran & SamCodes.FetchedMore) != 0 ? last : null);
            }

            return new SqlProxyResult
            {
                Status = status,
                SamReturnCode = samRc,
                Codes = codes,
                ErrorMessage = string.IsNullOrEmpty(error) ? null : error,
                Columns = columns,
                ColumnCount = colCount,
                RowCount = rowCount,
                Cells = cells,
            };
        }

        public static (SqlProxyStatus status, string message) ReadErrorPayload(byte[] payload)
        {
            var r = new PayloadReader(payload);
            var status = (SqlProxyStatus)r.ReadUInt32();
            string message = r.Remaining >= 4 ? r.ReadWString() : string.Empty;
            return (status, message);
        }

        #endregion

        #region Helpers

        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (channel == null)
            {
                throw new ObjectDisposedException(nameof(SqlProxy));
            }
        }

        public static bool IsSelectOnly(string sql)
        {
            ReadOnlySpan<char> s = sql.AsSpan().TrimStart();
            if (s.Length < 6) return false;
            if (!s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.Length == 6) return true;
            char next = s[6];
            return char.IsWhiteSpace(next) || next == '(';
        }

        public static byte[] StructureToBytes<T>(T value) where T : struct
        {
            int size = Marshal.SizeOf<T>();
            byte[] bytes = new byte[size];
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(value, ptr, false);
                Marshal.Copy(ptr, bytes, 0, size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return bytes;
        }

        private static T BytesToStructure<T>(byte[] bytes) where T : struct
        {
            int size = Marshal.SizeOf<T>();
            if (bytes.Length < size)
            {
                throw new ArgumentException("Buffer too small for structure");
            }
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(bytes, 0, ptr, size);
                return Marshal.PtrToStructure<T>(ptr)!;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        #endregion

        #region Payload codec

        public sealed class PayloadWriter
        {
            private readonly MemoryStream stream = new();

            public void WriteUInt32(uint value)
            {
                stream.Write(BitConverter.GetBytes(value), 0, 4);
            }

            public void WriteInt32(int value) => WriteUInt32(unchecked((uint)value));

            public void WriteWString(string value)
            {
                value ??= string.Empty;
                WriteUInt32((uint)value.Length);
                byte[] utf16 = Encoding.Unicode.GetBytes(value);
                stream.Write(utf16, 0, utf16.Length);
            }

            public byte[] ToArray() => stream.ToArray();
        }

        public sealed class PayloadReader
        {
            private readonly byte[] data;
            private int pos;

            public PayloadReader(byte[] data)
            {
                this.data = data;
            }

            public int Remaining => data.Length - pos;

            public uint ReadUInt32()
            {
                if (pos + 4 > data.Length) throw new InvalidOperationException("Payload underrun (u32)");
                uint v = BitConverter.ToUInt32(data, pos);
                pos += 4;
                return v;
            }

            public int ReadInt32() => unchecked((int)ReadUInt32());

            public string ReadWString()
            {
                uint cch = ReadUInt32();
                int bytes = checked((int)cch * 2);
                if (pos + bytes > data.Length) throw new InvalidOperationException("Payload underrun (wstring)");
                string s = Encoding.Unicode.GetString(data, pos, bytes);
                pos += bytes;
                return s;
            }

            public byte[] ReadBytes()
            {
                uint len = ReadUInt32();
                int n = checked((int)len);
                if (pos + n > data.Length) throw new InvalidOperationException("Payload underrun (bytes)");
                byte[] b = new byte[n];
                Buffer.BlockCopy(data, pos, b, 0, n);
                pos += n;
                return b;
            }
        }

        #endregion
    }
}
