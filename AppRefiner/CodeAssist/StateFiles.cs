namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// Reading and writing a session's own state files (.apprefiner/tickets.json, session.json) so they survive a crash
    /// and a file that is briefly locked: a save goes to a file beside it and is swapped in, and a file that can't be read
    /// is told apart from one that isn't there, so the caller never starts empty and then saves over what it couldn't read.
    /// Any thread.
    /// </summary>
    internal static class StateFiles
    {
        /// <summary>How often a file that can't be opened is tried again, and how long between tries (about half a second in all).</summary>
        internal const int ReadAttempts = 6;
        internal static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// The file's text; null when there is no such file. A file that can't be opened (locked by another process, a
        /// sharing violation, access denied) is tried again a few times, then <paramref name="unreadable"/> is true (and the
        /// result null): it exists, with content nobody could read, and must not be saved over.
        /// </summary>
        public static string? Read(string path, out bool unreadable)
        {
            unreadable = false;
            Exception? last = null;
            for (int attempt = 0; attempt < ReadAttempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(ReadRetryDelay);
                try
                {
                    if (!File.Exists(path)) return null;
                    return File.ReadAllText(path);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null; // gone between the check and the read
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    last = ex;
                }
            }
            unreadable = true;
            Debug.Log($"CodeAssist: couldn't read {path} after {ReadAttempts} tries: {last?.Message}");
            return null;
        }

        /// <summary>
        /// Writes the file whole or not at all: to <c>path.tmp</c>, then moved over <paramref name="path"/>. A crash
        /// mid-write leaves the old file as it was (and a .tmp the next save replaces). While something else has the file
        /// open the swap can't happen: tried a few times, then it throws (the old file stays whole; the caller's next save
        /// carries this one's changes). Throws what the write or the move throws.
        /// </summary>
        public static void WriteAtomic(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, text);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < WriteAttempts && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(WriteRetryDelay);
                }
            }
        }

        internal const int WriteAttempts = 3;
        internal static readonly TimeSpan WriteRetryDelay = TimeSpan.FromMilliseconds(40);

        /// <summary>
        /// Moves a file that doesn't parse to <c>path.corrupt</c> (replacing an older one), so the next save can't destroy
        /// it. False when it couldn't be moved: the caller must not save over it then either.
        /// </summary>
        public static bool MoveAside(string path, string why)
        {
            string aside = path + ".corrupt";
            try
            {
                File.Move(path, aside, overwrite: true);
                Debug.Log($"CodeAssist: {path} doesn't parse ({why}); moved it to {aside} and started empty");
                return true;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: {path} doesn't parse ({why}) and couldn't be moved aside: {ex.Message}");
                return false;
            }
        }
    }
}
