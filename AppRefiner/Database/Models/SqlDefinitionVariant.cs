using System.Data;
using System.Text;

namespace AppRefiner.Database.Models
{
    /// <summary>
    /// One market / database-platform variant of a SQL definition (PSSQLTEXTDEFN), at its
    /// latest effective date. A SQL object usually has a single variant: market GBL, DBTYPE " ".
    /// </summary>
    public sealed record SqlDefinitionVariant(string Market, string DbType, string EffDt, string Text)
    {
        /// <summary>The variant used on every platform (DBTYPE blank).</summary>
        public bool IsGenericPlatform => DbType.Trim().Length == 0;

        /// <summary>
        /// Assembles variants from rows with columns MARKET, DBTYPE, EFFDT (YYYY-MM-DD text),
        /// SEQNUM, SQLTEXT, ordered by MARKET, DBTYPE, EFFDT DESC, SEQNUM. Keeps the latest
        /// effective date per (market, dbtype) and concatenates its chunks in SEQNUM order.
        /// </summary>
        public static List<SqlDefinitionVariant> Assemble(DataTable rows)
        {
            var result = new List<SqlDefinitionVariant>();
            string? market = null, dbType = null, effDt = null;
            StringBuilder? text = null;
            bool skipping = false;

            void Flush()
            {
                if (text != null && market != null && dbType != null && effDt != null)
                    result.Add(new SqlDefinitionVariant(market, dbType, effDt, text.ToString()));
                text = null;
            }

            foreach (DataRow row in rows.Rows)
            {
                string rowMarket = row["MARKET"]?.ToString() ?? string.Empty;
                string rowDbType = row["DBTYPE"]?.ToString() ?? string.Empty;
                string rowEffDt = row["EFFDT"]?.ToString()?.Trim() ?? string.Empty;

                bool newVariant = rowMarket != market || rowDbType != dbType;
                if (newVariant)
                {
                    Flush();
                    market = rowMarket;
                    dbType = rowDbType;
                    effDt = rowEffDt;
                    text = new StringBuilder();
                    skipping = false;
                }
                else if (rowEffDt != effDt)
                {
                    // Older effective date of the same variant (rows are EFFDT DESC): ignore.
                    skipping = true;
                }

                if (!skipping) text!.Append(row["SQLTEXT"]?.ToString() ?? string.Empty);
            }
            Flush();
            return result;
        }
    }
}
