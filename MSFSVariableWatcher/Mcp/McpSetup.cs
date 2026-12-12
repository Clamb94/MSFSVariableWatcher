namespace MSFSVariableWatcher.Mcp
{
    /// <summary>
    /// Wires the MCP endpoint into the web host. Shared by Program and the tests, so the tests
    /// exercise exactly what ships.
    /// </summary>
    public static class McpSetup
    {
        public const string Path = "/mcp";

        /// <summary>
        /// Registers the MCP server and its tools. The tools need <see cref="IMsfsVariables"/>,
        /// <see cref="ISimVarReader"/>, <see cref="LVarHistory"/>, <see cref="IBlacklist"/>,
        /// <see cref="History.VariableHistoryService"/> and <see cref="TimeProvider"/> registered separately
        /// (Program registers the real ones, tests register fakes).
        /// </summary>
        public static IServiceCollection AddMsfsMcp(this IServiceCollection services)
        {
            services
                .AddMcpServer(options =>
                {
                    options.ServerInfo = new() { Name = "msfs-variable-watcher", Version = typeof(McpSetup).Assembly.GetName().Version?.ToString(3) ?? "0" };
                    options.ServerInstructions =
                        "Reads Microsoft Flight Simulator state from MSFSVariableWatcher. " +
                        "LVARs (L:) come from FSUIPC/WAPI and are tracked app-wide with change history: use lvar_list with " +
                        "changed_within_seconds or sort=recent to find what is moving, or lvar_mark + lvar_changes_since " +
                        "(or lvar_record_changes) to find which LVARs a cockpit action changes. SimVars (A:) cannot be " +
                        "enumerated: find names with simvar_search, then read them with simvar_read. To keep a timeline of " +
                        "a variable's values, history_subscribe to it and poll history_get with afterSequence. Call get_status first " +
                        "if results are empty; MSFS may not be running.";
                })
                .WithHttpTransport(options => options.Stateless = true)
                .WithTools<MsfsTools>()
                .WithTools<HistoryTools>();
            return services;
        }

        /// <summary>Maps the MCP endpoint behind a localhost-only Origin check.</summary>
        public static IEndpointConventionBuilder MapMsfsMcp(this WebApplication app)
        {
            app.UseWhen(
                context => context.Request.Path.StartsWithSegments(Path),
                branch => branch.Use(async (context, next) =>
                {
                    if (!IsAllowedOrigin(context.Request.Headers.Origin))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsync("Origin not allowed.");
                        return;
                    }
                    await next();
                }));

            return app.MapMcp(Path);
        }

        /// <summary>
        /// MCP clients (Claude Code etc.) send no Origin header. Browsers do, so this blocks a web
        /// page from talking to the endpoint via DNS rebinding while still allowing local pages.
        /// </summary>
        public static bool IsAllowedOrigin(string? origin)
        {
            if (string.IsNullOrEmpty(origin))
            {
                return true;
            }

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.Scheme is "http" or "https"
                   && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        }
    }
}
