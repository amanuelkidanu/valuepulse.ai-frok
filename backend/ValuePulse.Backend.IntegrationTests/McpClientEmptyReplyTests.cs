using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Connectors;
using ValuePulse.Backend.Models.DB;
using ValuePulse.Backend.Repository;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests
{
    /// <summary>S12271: an empty or cut-off reply from a connected MCP server is a clear error, never a quiet empty success or a parser message.</summary>
    public class McpClientEmptyReplyTests
    {
        /// <summary>A tiny local MCP server: <paramref name="reply"/> answers every request except the initialize and the initialized notification.</summary>
        private sealed class Server : IDisposable
        {
            private readonly HttpListener _l = new();
            public string Url { get; }
            public Server(Func<string, string, (int Status, string Type, string Body)> reply)
            {
                var port = new Random().Next(20000, 40000);
                for (; ; port++)
                {
                    try { _l.Prefixes.Clear(); _l.Prefixes.Add($"http://127.0.0.1:{port}/"); _l.Start(); break; } catch (HttpListenerException) { _l = new(); }
                }
                Url = $"http://127.0.0.1:{port}/mcp";
                _ = Task.Run(async () =>
                {
                    while (_l.IsListening)
                    {
                        HttpListenerContext c;
                        try { c = await _l.GetContextAsync(); } catch { return; }
                        using var r = new StreamReader(c.Request.InputStream);
                        var body = JsonNode.Parse(await r.ReadToEndAsync())!;
                        var method = body["method"]!.GetValue<string>();
                        var id = body["id"]?.ToString();
                        (int s, string t, string b) = method switch
                        {
                            "initialize" => (200, "application/json", $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":\"2025-06-18\"}}}}"),
                            "notifications/initialized" => (202, "application/json", ""),
                            _ => reply(method, id ?? ""),
                        };
                        c.Response.StatusCode = s;
                        c.Response.ContentType = t;
                        var bytes = Encoding.UTF8.GetBytes(b);
                        c.Response.ContentLength64 = bytes.Length;
                        await c.Response.OutputStream.WriteAsync(bytes);
                        c.Response.Close();
                    }
                });
            }
            public void Dispose() { try { _l.Close(); } catch { } }
        }

        private static readonly (int, string, string) CommentOnlyStream = (200, "text/event-stream", ": keep-alive\n\n");
        private static readonly (int, string, string) EmptyBody = (200, "application/json", "");
        private static readonly (int, string, string) WhitespaceBody = (200, "application/json", "  \n ");
        private static readonly (int, string, string) Accepted = (202, "application/json", "");

        public static IEnumerable<object[]> BrokenReplies() => new[]
        {
            new object[] { "comment-only event stream", CommentOnlyStream },
            new object[] { "empty 200 body", EmptyBody },
            new object[] { "whitespace body", WhitespaceBody },
            new object[] { "202 with no content", Accepted },
        };

        private static async Task<McpClient> Ready(string url)
        {
            var c = new McpClient(url, null);
            await c.InitializeAsync(CancellationToken.None);
            return c;
        }

        [Theory, MemberData(nameof(BrokenReplies))]
        public async Task CallTool_says_the_server_ended_its_reply(string label, (int, string, string) reply)
        {
            using var s = new Server((_, _) => reply);
            var c = await Ready(s.Url);
            var act = () => c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("The MCP server ended its reply to tools/call without an answer");
        }

        [Theory, MemberData(nameof(BrokenReplies))]
        public async Task ListTools_says_the_server_ended_its_reply(string label, (int, string, string) reply)
        {
            using var s = new Server((_, _) => reply);
            var c = await Ready(s.Url);
            var act = () => c.ListToolsAsync(CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("The MCP server ended its reply to tools/list without an answer");
        }

        [Fact]
        public async Task A_json_reply_with_a_result_still_works()
        {
            using var s = new Server((m, id) => (200, "application/json",
                m == "tools/list" ? $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[{{\"name\":\"echo\"}}]}}}}"
                                  : $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"hi\"}}]}}}}"));
            var c = await Ready(s.Url);
            (await c.ListToolsAsync(CancellationToken.None)).Select(t => t.Name).Should().Equal("echo");
            (await c.CallToolAsync("echo", new JsonObject(), CancellationToken.None)).Should().Be("hi");
        }

        [Fact]
        public async Task An_event_stream_carrying_the_answer_by_id_still_works()
        {
            using var s = new Server((_, id) => (200, "text/event-stream",
                $": hello\n\ndata: {{\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\"}}\n\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"streamed\"}}]}}}}\n\n"));
            var c = await Ready(s.Url);
            (await c.CallToolAsync("t", new JsonObject(), CancellationToken.None)).Should().Be("streamed");
        }

        [Fact]
        public async Task An_event_stream_whose_last_event_has_no_closing_blank_line_still_works()
        {
            using var s = new Server((_, id) => (200, "text/event-stream",
                $"data: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"tail\"}}]}}}}\n"));
            var c = await Ready(s.Url);
            (await c.CallToolAsync("t", new JsonObject(), CancellationToken.None)).Should().Be("tail");
        }

        [Fact]
        public async Task A_json_rpc_error_keeps_its_message()
        {
            using var s = new Server((_, id) => (200, "application/json", $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32000,\"message\":\"boom\"}}}}"));
            var c = await Ready(s.Url);
            var act = () => c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("MCP tools/call failed: boom");
        }

        [Fact]
        public async Task A_401_still_asks_to_sign_in()
        {
            using var s = new Server((_, _) => (401, "text/plain", "nope"));
            var c = await Ready(s.Url);
            await c.Invoking(x => x.CallToolAsync("t", new JsonObject(), CancellationToken.None)).Should().ThrowAsync<McpAuthRequiredException>();
        }

        [Fact]
        public async Task A_non_2xx_still_reads_the_status()
        {
            using var s = new Server((_, _) => (500, "text/plain", "oops"));
            var c = await Ready(s.Url);
            var act = () => c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
            (await act.Should().ThrowAsync<HttpRequestException>()).WithMessage("The MCP server answered 500: oops");
        }

        private static (ConnectorService Svc, AppDbContext Db) Service()
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            return (new ConnectorService(db, new ConfigurationBuilder().Build(), new EphemeralDataProtectionProvider(), NullLogger<ConnectorService>.Instance), db);
        }

        private static UserConnectorDB Row(string url, string? tools) => new()
        {
            CompanyId = 1, UserId = 1, Provider = "custom", Name = "factory-test mcp", ServerUrl = url, AuthKind = "none", Status = "connected", ToolsJson = tools,
        };

        [Theory, MemberData(nameof(BrokenReplies))]
        public async Task A_failed_list_keeps_the_earlier_tool_list(string label, (int, string, string) reply)
        {
            using var s = new Server((_, _) => reply);
            var (svc, db) = Service();
            var row = Row(s.Url, "[{\"Name\":\"old\"}]");
            db.UserConnectors.Add(row);
            await db.SaveChangesAsync();
            await svc.Invoking(x => x.ToolsAsync(row, true, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
            row.ToolsJson.Should().Be("[{\"Name\":\"old\"}]");
        }

        [Fact]
        public async Task A_server_that_really_has_no_tools_still_stores_an_empty_list()
        {
            using var s = new Server((_, id) => (200, "application/json", $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[]}}}}"));
            var (svc, db) = Service();
            var row = Row(s.Url, "[{\"Name\":\"old\"}]");
            db.UserConnectors.Add(row);
            await db.SaveChangesAsync();
            (await svc.ToolsAsync(row, true, CancellationToken.None)).Should().BeEmpty();
            row.ToolsJson.Should().Be("[]");
        }

        [Fact]
        public async Task A_tool_call_against_a_broken_server_reads_as_a_plain_tool_error()
        {
            using var s = new Server((_, _) => CommentOnlyStream);
            var (svc, db) = Service();
            var row = Row(s.Url, null);
            db.UserConnectors.Add(row);
            await db.SaveChangesAsync();
            (await svc.CallAsync(row, "t", new JsonObject(), CancellationToken.None))
                .Should().Be("TOOL ERROR: The MCP server ended its reply to tools/call without an answer");
        }
    }
}
