namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Child-row numbering shared by components (Pgt, SUBITEMNUM) and menus (Mit, ITEMNUM): the managers store each row they
    /// write (new, or Status set) at its 1-based position and leave other rows' stored numbers (live, 8.63), and rows show in
    /// number order.
    /// </summary>
    public static class ManagedOrder
    {
        /// <summary>
        /// Given the stored rows, the rows' order after the save (<paramref name="final"/>) and the rows written anyway, returns the
        /// fewest untouched rows that must be written too so the number strictly increases in that order (no repeats, no
        /// inversions), in order.
        /// </summary>
        public static List<string> Renumbered(IReadOnlyList<(string Key, int Num)> stored, IReadOnlyList<string> final, ISet<string> written)
        {
            var num = new Dictionary<string, int>();
            foreach (var (key, n) in stored) num.TryAdd(key, n);
            int count = final.Count;
            if (count == 0) return new List<string>();
            // Choice 0 keeps the stored number (untouched rows only), 1 writes the row at its position. best = most rows kept.
            const int None = int.MinValue;
            var best = new int[count, 2];
            var back = new int[count, 2];
            int Value(int i, int c) => c == 0 ? num[final[i]] : i + 1;
            bool Allowed(int i, int c) => c == 1 || !written.Contains(final[i]) && num.ContainsKey(final[i]);
            for (int i = 0; i < count; i++)
                for (int c = 0; c < 2; c++)
                {
                    best[i, c] = None;
                    if (!Allowed(i, c)) continue;
                    int gain = c == 0 ? 1 : 0;
                    if (i == 0) { best[i, c] = gain; continue; }
                    foreach (int p in new[] { 0, 1 })
                        if (best[i - 1, p] != None && Value(i - 1, p) < Value(i, c) && best[i - 1, p] + gain > best[i, c])
                        {
                            best[i, c] = best[i - 1, p] + gain;
                            back[i, c] = p;
                        }
                }
            int choice = best[count - 1, 0] >= best[count - 1, 1] && best[count - 1, 0] != None ? 0 : 1;
            var result = new List<string>();
            for (int i = count - 1; i >= 0; i--)
            {
                if (choice == 1 && !written.Contains(final[i]) && num.ContainsKey(final[i])) result.Insert(0, final[i]);
                choice = back[i, choice];
            }
            return result;
        }
    }
}
