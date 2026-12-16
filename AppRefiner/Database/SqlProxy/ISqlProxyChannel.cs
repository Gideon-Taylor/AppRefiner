namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// The byte stream between <see cref="SqlProxy"/> and a proxy: requests out, responses in. Blocking; one caller at a
    /// time (<see cref="SqlProxy"/> serializes). Disposing it disconnects.
    /// </summary>
    public interface ISqlProxyChannel : IDisposable
    {
        /// <summary>Writes all of <paramref name="data"/>. Throws <see cref="IOException"/> when the proxy is gone.</summary>
        void Write(byte[] data);

        /// <summary>Reads exactly <paramref name="size"/> bytes. Throws <see cref="IOException"/> when the proxy is gone.</summary>
        byte[] Read(int size);
    }
}
