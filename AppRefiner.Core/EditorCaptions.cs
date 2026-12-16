namespace AppRefiner
{
    /// <summary>Parsing of App Designer editor captions shared by features that map an editor to its definition.</summary>
    public static class EditorCaptions
    {
        /// <summary>
        /// A SQL editor's caption, without its "(SQL Definition)" type, as (name, SQL type). Opened from
        /// App Designer it's "NAME.0"; opened from the Results list it carries the whole key,
        /// "NAME.0.GBL. .1900-01-01" (market, DBTYPE, EFFDT), so the type is the second part, not the last.
        /// </summary>
        public static (string Name, string SqlType) SplitSqlCaption(string captionWithoutType)
        {
            string text = captionWithoutType.Trim();
            int dot = text.IndexOf('.');
            if (dot <= 0) return (text, "0");
            int next = text.IndexOf('.', dot + 1);
            string type = (next < 0 ? text[(dot + 1)..] : text[(dot + 1)..next]).Trim();
            return int.TryParse(type, out _) ? (text[..dot].Trim(), type) : (text, "0");
        }
    }
}
