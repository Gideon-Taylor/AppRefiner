using System.Diagnostics;

namespace AppRefiner.CodeAssist
{
    /// <summary>The coding agent a code assist session opens its folder in (<see cref="CodeAssistSettings.Agent"/>).</summary>
    public enum CodingAgent
    {
        ClaudeCode,
        Codex,
        VSCode,
        Cursor,
        /// <summary>The custom command setting (<see cref="CodeAssistSettings.CustomCommand"/>), with {folder} replaced.</summary>
        Custom,
        /// <summary>Don't launch anything; the user opens the folder themselves.</summary>
        None,
    }

    /// <summary>Starts the chosen coding agent on a session folder.</summary>
    public static class AgentLauncher
    {
        public static IReadOnlyList<(CodingAgent Agent, string Name)> Choices { get; } = new[]
        {
            (CodingAgent.ClaudeCode, "Claude Code"),
            (CodingAgent.Codex, "Codex"),
            (CodingAgent.VSCode, "VS Code"),
            (CodingAgent.Cursor, "Cursor"),
            (CodingAgent.Custom, "Custom command"),
            (CodingAgent.None, "None (I'll open the folder myself)"),
        };

        public static string NameOf(CodingAgent agent) => Choices.FirstOrDefault(c => c.Agent == agent).Name ?? agent.ToString();

        /// <summary>The agent from settings (Claude Code if unset or unknown).</summary>
        public static CodingAgent FromSettings() =>
            Enum.TryParse(CodeAssistSettings.Agent, out CodingAgent agent) ? agent : CodingAgent.ClaudeCode;

        /// <summary>
        /// Starts <paramref name="agent"/> on <paramref name="folder"/>. Terminal agents (Claude Code,
        /// Codex, a custom command) open in a new command prompt in the folder so they stay interactive;
        /// editors (VS Code, Cursor) are started through their command-line launcher. Null on success,
        /// otherwise why it couldn't start.
        /// </summary>
        public static string? Launch(CodingAgent agent, string folder, string? customCommand = null)
        {
            try
            {
                switch (agent)
                {
                    case CodingAgent.ClaudeCode:
                        return Terminal(folder, "claude");
                    case CodingAgent.Codex:
                        return Terminal(folder, "codex");
                    case CodingAgent.VSCode:
                        return Hidden(folder, $"code \"{folder}\"");
                    case CodingAgent.Cursor:
                        return Hidden(folder, $"cursor \"{folder}\"");
                    case CodingAgent.Custom:
                        string command = (customCommand ?? CodeAssistSettings.CustomCommand ?? string.Empty).Trim();
                        if (command.Length == 0) return "No custom command is set (Project Tools tab).";
                        return Terminal(folder, command.Replace("{folder}", $"\"{folder}\"", StringComparison.OrdinalIgnoreCase));
                    default:
                        return null;
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: launching {agent} failed: {ex}");
                return ex.Message;
            }
        }

        // A visible command prompt in the folder that stays open, so a terminal agent can be used
        // (and an error such as "'claude' is not recognized" can be read).
        private static string? Terminal(string folder, string command)
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k {command}")
            {
                WorkingDirectory = folder,
                UseShellExecute = true,
            });
            return null;
        }

        // GUI launchers (code.cmd, cursor.cmd) are batch files on PATH: run them without a window.
        private static string? Hidden(string folder, string command)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c {command}")
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process == null) return "Couldn't start cmd.exe.";
            // The launcher returns quickly; a non-zero exit usually means it isn't on PATH.
            if (process.WaitForExit(10_000) && process.ExitCode != 0)
                return $"\"{command.Split(' ')[0]}\" exited with code {process.ExitCode}; is it installed and on PATH?";
            return null;
        }
    }
}
