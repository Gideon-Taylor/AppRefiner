using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppRefiner.Plugins
{
    /// <summary>
    /// One plugin's settings: string, bool and int values by name, kept in
    /// <c>%APPDATA%\AppRefiner\Plugins\&lt;name&gt;.json</c>. AppRefiner's own Settings can't hold them: a plugin isn't
    /// part of its build. Thread-safe; every Set writes the file.
    /// </summary>
    public sealed class PluginSettings
    {
        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
        private readonly object sync = new();
        private readonly JsonObject values;

        public string Path { get; }

        public PluginSettings(string path)
        {
            Path = path;
            values = Load(path);
        }

        /// <summary>The settings of <paramref name="pluginName"/> in AppRefiner's application data folder.</summary>
        public static PluginSettings ForPlugin(string pluginName)
        {
            string safe = string.Concat(pluginName.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return new PluginSettings(System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppRefiner", "Plugins", safe + ".json"));
        }

        public bool Has(string name)
        {
            lock (sync) return values.ContainsKey(name);
        }

        public string GetString(string name, string fallback = "")
        {
            lock (sync)
                return values[name] is JsonValue v && v.TryGetValue(out string? s) ? s : fallback;
        }

        public bool GetBool(string name, bool fallback = false)
        {
            lock (sync)
                return values[name] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;
        }

        public int GetInt(string name, int fallback = 0)
        {
            lock (sync)
                return values[name] is JsonValue v && v.TryGetValue(out int i) ? i : fallback;
        }

        public void Set(string name, string value) => Put(name, JsonValue.Create(value));
        public void Set(string name, bool value) => Put(name, JsonValue.Create(value));
        public void Set(string name, int value) => Put(name, JsonValue.Create(value));

        private void Put(string name, JsonNode? value)
        {
            lock (sync)
            {
                values[name] = value;
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    File.WriteAllText(Path, values.ToJsonString(Indented));
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"PluginSettings: writing {Path} failed");
                }
            }
        }

        private static JsonObject Load(string path)
        {
            try
            {
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject loaded) return loaded;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"PluginSettings: reading {path} failed; starting from defaults");
            }
            return new JsonObject();
        }
    }
}
