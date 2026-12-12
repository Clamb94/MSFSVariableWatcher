using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MSFSVariableWatcher.History;
using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    /// <summary>
    /// End-to-end over the real MCP Streamable HTTP transport (in-memory TestServer), with the
    /// sim replaced by fakes. Uses the same AddMsfsMcp/MapMsfsMcp wiring as Program.
    /// </summary>
    public sealed class McpEndpointTests : IAsyncLifetime
    {
        private readonly FakeVars vars = new();
        private readonly FakeSimVars simVars = new();
        private readonly LVarHistory history = new();
        private WebApplication app = null!;
        private HttpClient http = null!;

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(history);
            builder.Services.AddSingleton<IMsfsVariables>(vars);
            builder.Services.AddSingleton<ISimVarReader>(simVars);
            builder.Services.AddSingleton<IBlacklist>(new FakeBlacklist());
            builder.Services.AddSingleton<IHistoryStore>(new MemoryHistoryStore());
            builder.Services.AddSingleton<VariableHistoryService>();
            builder.Services.AddMsfsMcp();

            app = builder.Build();
            app.UseRouting();
            app.MapMsfsMcp();
            await app.StartAsync();
            http = app.GetTestClient();
        }

        public async Task DisposeAsync()
        {
            http.Dispose();
            await app.DisposeAsync();
        }

        private Task<McpClient> ConnectAsync()
        {
            var transport = new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(http.BaseAddress!, McpSetup.Path),
                    TransportMode = HttpTransportMode.StreamableHttp,
                },
                http,
                ownsHttpClient: false);
            return McpClient.CreateAsync(transport);
        }

        private static JsonElement Json(CallToolResult result)
        {
            Assert.True(result.IsError != true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            return JsonDocument.Parse(text).RootElement;
        }

        [Fact]
        public async Task Lists_all_tools()
        {
            await using var client = await ConnectAsync();
            var names = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet();

            foreach (var expected in new[]
                     {
                         "get_status", "lvar_list", "lvar_get", "lvar_rescan", "lvar_mark", "lvar_changes_since", "lvar_record_changes",
                         "hvar_list", "kevent_search", "simvar_search", "simvar_read",
                         "simvar_watch_list", "simvar_watch_add", "simvar_watch_remove",
                         "history_subscribe", "history_unsubscribe", "history_list", "history_get", "history_clear",
                     })
            {
                Assert.Contains(expected, names);
            }
        }

        [Fact]
        public async Task LVar_list_over_the_wire_uses_camelCase_and_parameters()
        {
            vars.LVars["A32NX_FCU_ALT"] = 0;
            history.Observe("A32NX_FCU_ALT", 0, DateTime.UtcNow);
            vars.LVars["A32NX_FCU_ALT"] = 5000;
            history.Observe("A32NX_FCU_ALT", 5000, DateTime.UtcNow);
            vars.LVars["OTHER"] = 1;
            history.Observe("OTHER", 1, DateTime.UtcNow);

            await using var client = await ConnectAsync();
            var json = Json(await client.CallToolAsync("lvar_list", new Dictionary<string, object?>
            {
                ["contains"] = "fcu",
                ["sort"] = "recent",
            }));

            Assert.Equal(1, json.GetProperty("total").GetInt32());
            var lvar = json.GetProperty("lvars")[0];
            Assert.Equal("A32NX_FCU_ALT", lvar.GetProperty("name").GetString());
            Assert.Equal(5000, lvar.GetProperty("value").GetDouble());
            Assert.Equal(1, lvar.GetProperty("changeCount").GetInt32());
        }

        [Fact]
        public async Task SimVar_read_takes_object_array_arguments()
        {
            simVars.Values["PLANE ALTITUDE"] = new SimVarReadResult(1234, null, null);

            await using var client = await ConnectAsync();
            var json = Json(await client.CallToolAsync("simvar_read", new Dictionary<string, object?>
            {
                ["simvars"] = new[] { new Dictionary<string, object?> { ["name"] = "PLANE ALTITUDE" } },
            }));

            Assert.Equal(1234, json[0].GetProperty("value").GetDouble());
            Assert.Equal("feet", json[0].GetProperty("unit").GetString());
        }

        [Fact]
        public async Task History_subscribe_and_get_over_the_wire()
        {
            vars.LVars["BARO"] = 1013;

            await using var client = await ConnectAsync();
            Json(await client.CallToolAsync("history_subscribe", new Dictionary<string, object?>
            {
                ["lvars"] = new[] { "BARO" },
                ["limit"] = 10,
            }));
            var json = Json(await client.CallToolAsync("history_get", new Dictionary<string, object?>
            {
                ["names"] = new[] { "BARO" },
            }));

            Assert.True(json.GetProperty("sequence").GetInt64() > 0);
            var series = json.GetProperty("series")[0];
            Assert.Equal("L:BARO", series.GetProperty("id").GetString());
            Assert.Equal(1013, series.GetProperty("entries")[0].GetProperty("value").GetDouble());
        }

        [Fact]
        public async Task Tool_errors_come_back_as_error_results_with_the_message()
        {
            await using var client = await ConnectAsync();
            var result = await client.CallToolAsync("lvar_changes_since", new Dictionary<string, object?> { ["markId"] = 999 });

            Assert.True(result.IsError);
            Assert.Contains("Unknown markId", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }

        [Theory]
        [InlineData("https://evil.example.com", HttpStatusCode.Forbidden)]
        [InlineData("http://localhost.evil.com", HttpStatusCode.Forbidden)]
        [InlineData("null", HttpStatusCode.Forbidden)]
        [InlineData("http://localhost:7672", HttpStatusCode.OK)]
        [InlineData("http://127.0.0.1:3000", HttpStatusCode.OK)]
        public async Task Origin_check_blocks_foreign_browser_pages(string origin, HttpStatusCode expected)
        {
            const string initialize = """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
                """;
            using var request = new HttpRequestMessage(HttpMethod.Post, McpSetup.Path)
            {
                Content = new StringContent(initialize, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Accept", "application/json, text/event-stream");
            request.Headers.Add("Origin", origin);

            using var response = await http.SendAsync(request);

            Assert.Equal(expected, response.StatusCode);
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("", true)]
        [InlineData("http://localhost", true)]
        [InlineData("http://LOCALHOST:7672", true)]
        [InlineData("http://[::1]:7672", true)]
        [InlineData("https://127.0.0.1", true)]
        [InlineData("http://192.168.1.10:7672", false)]
        [InlineData("file://localhost/x", false)]
        [InlineData("not a url", false)]
        public void IsAllowedOrigin(string? origin, bool allowed)
        {
            Assert.Equal(allowed, McpSetup.IsAllowedOrigin(origin));
        }
    }
}
