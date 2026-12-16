namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// A proxy reached through two streams, such as a helper process's standard input (requests) and standard output
    /// (responses). Disposing it closes both, which tells the proxy to stop.
    /// </summary>
    public sealed class StreamSqlProxyChannel : ISqlProxyChannel
    {
        private Stream? requests;
        private Stream? responses;

        public StreamSqlProxyChannel(Stream requests, Stream responses)
        {
            this.requests = requests;
            this.responses = responses;
        }

        public void Write(byte[] data)
        {
            var stream = requests ?? throw new ObjectDisposedException(nameof(StreamSqlProxyChannel));
            stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        public byte[] Read(int size)
        {
            var stream = responses ?? throw new ObjectDisposedException(nameof(StreamSqlProxyChannel));
            var buffer = new byte[size];
            int read = 0;
            while (read < size)
            {
                int n = stream.Read(buffer, read, size - read);
                if (n == 0)
                {
                    throw new IOException("The SQL proxy closed its end of the channel.");
                }
                read += n;
            }
            return buffer;
        }

        public void Dispose()
        {
            try { requests?.Dispose(); } catch { /* ignore */ }
            requests = null;
            try { responses?.Dispose(); } catch { /* ignore */ }
            responses = null;
        }
    }
}
