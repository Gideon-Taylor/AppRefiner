using AppRefiner.CodeAssist.Connector;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AppRefiner.Mcp
{
    /// <summary>
    /// How the MCP server is put together. It takes no configuration from anywhere: the agent starts
    /// it in the session folder, which the agent writes to, so an appsettings.json or environment
    /// variables there must change nothing.
    /// </summary>
    public static class McpHost
    {
        public const string ServerName = "apprefiner";
        public const string ServerVersion = "1.0.0";

        /// <summary>
        /// The session's folder, sent with every call: <c>--folder &lt;path&gt;</c> if given (the
        /// .mcp.json AppRefiner writes passes it), else <c>CLAUDE_PROJECT_DIR</c>, else the working
        /// directory. This is data for AppRefiner's session routing, not configuration.
        /// </summary>
        public static string ResolveFolder(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--folder" && !string.IsNullOrWhiteSpace(args[i + 1])) return args[i + 1];
            }
            string? folder = Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR");
            return string.IsNullOrWhiteSpace(folder) ? Environment.CurrentDirectory : folder;
        }

        /// <summary>
        /// <see cref="Host.CreateEmptyApplicationBuilder"/>: no appsettings files, no environment
        /// variables, no command line. Logging goes to stderr (stdout carries the protocol).
        /// </summary>
        public static HostApplicationBuilder CreateBuilder(string folder, string? pipeName = null)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ApplicationName = "AppRefiner.Mcp",
                EnvironmentName = Environments.Production,
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Logging.SetMinimumLevel(LogLevel.Information);
            builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

            builder.Services.AddSingleton(new ConnectorClient(pipeName ?? ConnectorProtocol.PipeNameForCurrentUser(), folder));
            builder.Services.AddMcpServer(options =>
                {
                    options.ServerInfo = new() { Name = ServerName, Version = ServerVersion };
                })
                .WithStdioServerTransport()
                .WithTools<ConnectorTools>();
            return builder;
        }
    }
}
