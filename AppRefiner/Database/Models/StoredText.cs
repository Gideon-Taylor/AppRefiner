using System.IO.Compression;
using System.Text;

namespace AppRefiner.Database.Models
{
    /// <summary>
    /// Text PeopleTools stores compressed: zlib bytes in IB_ZIPDATA columns (document and schema
    /// bodies), and base64 of zlib bytes in some DATACHUNK columns (the JSON schema). Anything that
    /// doesn't decode is returned as it was (bytes as base64).
    /// </summary>
    public static class StoredText
    {
        public static string FromBytes(byte[] bytes)
        {
            if (TryInflate(bytes, out var inflated)) return Decode(inflated);
            return LooksLikeText(bytes) ? Decode(bytes) : Convert.ToBase64String(bytes);
        }

        /// <summary>Base64 of zlib data (starts "eJ") decoded to text; other text unchanged.</summary>
        public static string FromChunkText(string text)
        {
            string trimmed = text.Trim();
            if (trimmed.StartsWith("eJ", StringComparison.Ordinal))
            {
                try
                {
                    if (TryInflate(Convert.FromBase64String(trimmed), out var inflated)) return Decode(inflated);
                }
                catch (FormatException)
                {
                    // Not base64 after all.
                }
            }
            return text;
        }

        private static bool TryInflate(byte[] bytes, out byte[] result)
        {
            result = Array.Empty<byte>();
            // zlib header: 0x78 then a check byte.
            if (bytes.Length < 2 || bytes[0] != 0x78) return false;
            try
            {
                using var input = new MemoryStream(bytes);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                result = output.ToArray();
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>UTF-16LE when every other byte is mostly zero, else UTF-8; BOMs honoured.</summary>
        private static string Decode(byte[] bytes)
        {
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            int sample = Math.Min(bytes.Length, 200), zeros = 0;
            for (int i = 1; i < sample; i += 2) if (bytes[i] == 0) zeros++;
            return sample > 1 && zeros * 2 > sample / 2 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
        }

        private static bool LooksLikeText(byte[] bytes) =>
            bytes.Take(200).All(b => b == 0 || b >= 0x09);
    }
}
