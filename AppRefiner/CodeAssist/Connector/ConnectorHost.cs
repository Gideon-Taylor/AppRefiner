using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>
    /// Runs the connector pipe while at least one code assist session is open, and only then: with
    /// no session there is no pipe. Called whenever a session is registered or unregistered.
    /// </summary>
    public static class ConnectorHost
    {
        private static readonly object Sync = new();
        private static ConnectorPipeServer? server;

        public static bool IsRunning
        {
            get { lock (Sync) return server?.IsRunning == true; }
        }

        /// <summary>Starts or stops the pipe to match whether any session is open.</summary>
        public static void Update()
        {
            bool wanted = CodeAssistSession.AnyOpen;
            ConnectorPipeServer? stopping = null;
            lock (Sync)
            {
                if (wanted && server?.IsRunning != true)
                {
                    try
                    {
                        var dispatcher = new ConnectorDispatcher(new ConnectorTools());
                        var started = new ConnectorPipeServer(ConnectorProtocol.PipeNameForCurrentUser(), dispatcher.HandleAsync);
                        started.Start();
                        server = started;
                        Debug.Log("Connector: listening for the coding agent (AppRefiner.Mcp)");
                    }
                    catch (Exception ex)
                    {
                        // Another AppRefiner for this Windows account already holds the pipe, most likely.
                        Debug.Log($"Connector: couldn't start the pipe: {ex.Message}");
                    }
                }
                else if (!wanted && server != null)
                {
                    stopping = server;
                    server = null;
                }
            }
            if (stopping != null)
            {
                stopping.Stop();
                Debug.Log("Connector: stopped (no code assist session open)");
            }
        }
    }

    /// <summary>
    /// The <c>.mcp.json</c> in a session folder, which tells Claude Code (started in that folder) to
    /// run AppRefiner.Mcp for this session. The folder is passed explicitly, so the server never
    /// depends on the agent's working directory. git ignores the file (see <see cref="SessionRepository"/>).
    /// </summary>
    public static class McpConfig
    {
        public const string FileName = ".mcp.json";
        public const string ServerName = "apprefiner";

        /// <summary>Where the build puts AppRefiner.Mcp: its own folder, so its dependencies never meet AppRefiner's.</summary>
        public static string ServerPath => Path.Combine(AppContext.BaseDirectory, "Mcp", "AppRefiner.Mcp.exe");

        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

        /// <summary>
        /// Adds (or updates) the apprefiner server in the folder's .mcp.json, keeping any other
        /// servers in it. Does nothing, with a log line, when AppRefiner.Mcp isn't next to AppRefiner.
        /// With the MCP setting off (<see cref="CodeAssistSettings.Mcp"/>), takes the apprefiner server out instead.
        /// </summary>
        public static void Write(string root)
        {
            if (!CodeAssistSettings.Mcp)
            {
                Remove(root);
                return;
            }
            try
            {
                string server = ServerPath;
                if (!File.Exists(server))
                {
                    Debug.Log($"Connector: {server} not found, so no {FileName} was written to {root}. Build AppRefiner.Mcp " +
                              "(build.ps1 does) to give the coding agent AppRefiner's tools.");
                    return;
                }

                // The .gitignore line for .mcp.json, before the file appears. A folder from before that
                // line existed gets it committed, so review doesn't show .gitignore as the agent's change.
                var repository = new SessionRepository(root);
                string ignore = Path.Combine(root, ".gitignore");
                string? ignoreBefore = File.Exists(ignore) ? File.ReadAllText(ignore) : null;
                repository.Ensure();
                if (repository.BaselineId != null && File.ReadAllText(ignore) != ignoreBefore)
                    repository.CommitPaths(new[] { ".gitignore" }, "Ignore .mcp.json (AppRefiner's link for the coding agent)");

                string path = Path.Combine(root, FileName);
                JsonObject document;
                try
                {
                    document = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
                }
                catch (JsonException)
                {
                    Debug.Log($"Connector: {path} isn't valid JSON; replacing it");
                    document = new JsonObject();
                }
                if (document["mcpServers"] is not JsonObject servers)
                {
                    servers = new JsonObject();
                    document["mcpServers"] = servers;
                }
                servers[ServerName] = new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = server,
                    ["args"] = new JsonArray("--folder", Path.GetFullPath(root)),
                };
                string text = document.ToJsonString(Indented);
                if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Connector: couldn't write {FileName} in {root}");
            }
        }

        /// <summary>
        /// Takes the apprefiner server out of the folder's .mcp.json, keeping any other servers; deletes
        /// the file when nothing else is left in it.
        /// </summary>
        public static void Remove(string root)
        {
            string path = Path.Combine(root, FileName);
            try
            {
                if (!File.Exists(path)) return;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject document ||
                    document["mcpServers"] is not JsonObject servers || !servers.ContainsKey(ServerName)) return;
                servers.Remove(ServerName);
                if (servers.Count == 0) document.Remove("mcpServers");
                if (document.Count == 0) File.Delete(path);
                else File.WriteAllText(path, document.ToJsonString(Indented));
                Debug.Log($"Connector: removed AppRefiner's tools from {path} (the coding agent tools setting is off)");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Connector: couldn't update {path}");
            }
        }
    }
}
