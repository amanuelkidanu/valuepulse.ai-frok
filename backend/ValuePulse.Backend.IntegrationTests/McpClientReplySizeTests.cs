using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ValuePulse.Backend.API.Services.Connectors;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests
{
    /// <summary>S12272: a connected MCP server's reply is size-limited: long text is cut with a note, a giant or endless reply is refused.</summary>
    public class McpClientReplySizeTests
    {
        private const string Note = "(cut: result longer than 256 KB)";
        private const int TextCap = 256 * 1024;

        /// <summary>A tiny local MCP server. <paramref name="reply"/> answers tools/call; <paramref name="endless"/> streams events until the client goes away.</summary>
        private sealed class Server : IDisposable
        {
            private readonly HttpListener _l = new();
            public string Url { get; }
            public long EndlessBytesWritten;
            public volatile bool EndlessClosed;
            public Server(Func<string, (string Type, string Body)>? reply, bool endless = false)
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
                        _ = Task.Run(async () =>
                        {
                            using var r = new StreamReader(c.Request.InputStream);
                            var body = JsonNode.Parse(await r.ReadToEndAsync())!;
                            var method = body["method"]!.GetValue<string>();
                            var id = body["id"]?.ToString() ?? "";
                            if (method == "initialize")
                                await Send(c, 200, "application/json", $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":\"2025-06-18\"}}}}");
                            else if (method == "notifications/initialized") await Send(c, 202, "application/json", "");
                            else if (endless && method == "tools/call")
                            {
                                c.Response.StatusCode = 200;
                                c.Response.ContentType = "text/event-stream";
                                c.Response.SendChunked = true;
                                var line = Encoding.UTF8.GetBytes("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{\"x\":\"" + new string('x', 900) + "\"}}\n");
                                try
                                {
                                    for (var i = 0; i < 200000; i++)
                                    {
                                        await c.Response.OutputStream.WriteAsync(line);
                                        await c.Response.OutputStream.FlushAsync();
                                        Interlocked.Add(ref EndlessBytesWritten, line.Length);
                                    }
                                }
                                catch { EndlessClosed = true; }
                                try { c.Response.Abort(); } catch { }
                            }
                            else { var (t, b) = reply!(id); await Send(c, 200, t, b); }
                        });
                    }
                });
            }
            private static async Task Send(HttpListenerContext c, int status, string type, string b)
            {
                c.Response.StatusCode = status;
                c.Response.ContentType = type;
                var bytes = Encoding.UTF8.GetBytes(b);
                c.Response.ContentLength64 = bytes.Length;
                await c.Response.OutputStream.WriteAsync(bytes);
                c.Response.Close();
            }
            public void Dispose() { try { _l.Close(); } catch { } }
        }

        private static string Json(string id, string text) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}}}]}}}}";

        private static string Lines(int bytes)
        {
            var sb = new StringBuilder();
            for (var i = 1; sb.Length < bytes; i++) sb.Append("line ").Append(i.ToString("D7")).Append('\n');
            return sb.ToString();
        }

        private static async Task<string> Call(Server s)
        {
            var c = new McpClient(s.Url, null);
            await c.InitializeAsync(CancellationToken.None);
            return await c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
        }

        [Fact]
        public async Task A1_a_json_reply_over_256_KB_is_cut_with_a_note()
        {
            var text = Lines(1_000_000);
            using var s = new Server(id => ("application/json", Json(id, text)));
            var r = await Call(s);
            r.Should().EndWith(Note);
            r.Length.Should().BeLessThanOrEqualTo(TextCap + Note.Length + 2);
            r.Should().StartWith("line 0000001");
            r.Should().NotContain("line 0050000");
        }

        [Fact]
        public async Task A2_an_event_stream_reply_over_256_KB_is_cut_with_a_note()
        {
            var text = Lines(1_000_000);
            using var s = new Server(id => ("text/event-stream", $"data: {Json(id, text)}\n\n"));
            var r = await Call(s);
            r.Should().EndWith(Note);
            r.Length.Should().BeLessThanOrEqualTo(TextCap + Note.Length + 2);
        }

        [Fact]
        public async Task A3_a_json_reply_over_2_MB_is_refused_with_a_plain_message()
        {
            var text = new string('a', 3 * 1024 * 1024);
            using var s = new Server(id => ("application/json", Json(id, text)));
            var c = new McpClient(s.Url, null);
            await c.InitializeAsync(CancellationToken.None);
            var act = () => c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("The MCP server's reply to tools/call is longer than 2 MB, so it was not read");
        }

        [Fact]
        public async Task A4_an_endless_event_stream_is_refused_quickly_and_the_connection_closed()
        {
            using var s = new Server(null, endless: true);
            var c = new McpClient(s.Url, null);
            await c.InitializeAsync(CancellationToken.None);
            var sw = Stopwatch.StartNew();
            var act = () => c.CallToolAsync("t", new JsonObject(), CancellationToken.None);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("The MCP server's reply to tools/call is longer than 2 MB, so it was not read");
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
            for (var i = 0; i < 100 && !s.EndlessClosed; i++) await Task.Delay(100);
            s.EndlessClosed.Should().BeTrue("the client closed the connection");
            // the listener was not allowed to push the whole 180 MB: only the limit plus what the socket buffers hold
            Interlocked.Read(ref s.EndlessBytesWritten).Should().BeLessThan(40L * 1024 * 1024);
        }

        [Fact]
        public async Task A5_multibyte_text_is_cut_on_a_character_boundary()
        {
            var text = new string('é', 150_000) + string.Concat(Enumerable.Repeat("😀", 50_000));
            using var s = new Server(id => ("application/json", Json(id, text)));
            var r = await Call(s);
            r.Should().EndWith(Note);
            var body = r[..^Note.Length].TrimEnd('\n', ' ');
            body.Should().NotContain("�");
            for (var i = 0; i < body.Length; i++)
                if (char.IsHighSurrogate(body[i])) { (i + 1 < body.Length && char.IsLowSurrogate(body[i + 1])).Should().BeTrue(); i++; }
                else char.IsLowSurrogate(body[i]).Should().BeFalse();
            Encoding.UTF8.GetByteCount(body).Should().BeLessThanOrEqualTo(TextCap * 2 + 8);
        }

        [Fact]
        public async Task A6_a_reply_of_exactly_256_KB_has_no_note_and_a_short_reply_is_unchanged()
        {
            var exact = new string('a', TextCap);
            using (var s = new Server(id => ("application/json", Json(id, exact))))
                (await Call(s)).Should().Be(exact);
            using var s2 = new Server(id => ("application/json", Json(id, "hello")));
            (await Call(s2)).Should().Be("hello");
        }

        [Fact]
        public async Task A6_is_error_prefix_and_structured_content_fallback_are_kept()
        {
            using var s = new Server(id => ("application/json",
                $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"isError\":true,\"content\":[{{\"type\":\"text\",\"text\":\"bad\"}}]}}}}"));
            (await Call(s)).Should().Be("TOOL ERROR: bad");
            using var s2 = new Server(id => ("application/json", $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"structuredContent\":{{\"a\":1}}}}}}"));
            (await Call(s2)).Should().Be("{\"a\":1}");
        }

        [Fact]
        public async Task A6_an_error_prefix_stays_ahead_of_a_cut_text()
        {
            var text = Lines(600_000);
            using var s = new Server(id => ("application/json",
                $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"isError\":true,\"content\":[{{\"type\":\"text\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}}}]}}}}"));
            var r = await Call(s);
            r.Should().StartWith("TOOL ERROR: line 0000001");
            r.Should().EndWith(Note);
        }
    }
}
