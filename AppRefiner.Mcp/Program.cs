using AppRefiner.Mcp;
using Microsoft.Extensions.Hosting;

// AppRefiner.Mcp: the MCP server (stdio) a coding agent starts to reach AppRefiner's code assist
// connector. It reads no configuration: see McpHost.CreateBuilder.

await McpHost.CreateBuilder(McpHost.ResolveFolder(args)).Build().RunAsync();
