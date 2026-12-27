using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ValuePulse.Backend.API.Services.Mcp;

namespace ValuePulse.Backend.API.Services.Connectors;

/// <summary>An MCP tool as the agent sees it (remote MCP servers and the built-in adapters alike).</summary>
public sealed class ConnectorTool
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public JsonNode? InputSchema { get; set; }
}

public sealed class McpAuthRequiredException : Exception
{
    public string? ResourceMetadataUrl { get; }
    public McpAuthRequiredException(string? resourceMetadata, string? reason = null)
        : base("The MCP server needs you to sign in." + (string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})")) => ResourceMetadataUrl = resourceMetadata;
}

/// <summary>
/// A minimal MCP client over Streamable HTTP (protocol 2025-06-18): initialize, tools/list, tools/call. Responses may
/// come back as JSON or as a server-sent event stream; both are read. A 401 surfaces the server's protected-resource
/// metadata so the OAuth flow can start.
/// </summary>
public sealed class McpClient
{
    public const string ProtocolVersion = "2025-06-18";
    /// <summary>The most of a server's reply that is read (hard: longer is refused). Bounds memory per call.</summary>
    public const int MaxReplyBytes = 2 * 1024 * 1024;
    /// <summary>The most tool-result text passed on to the agent; longer text is cut with a visible note.</summary>
    public const int MaxTextBytes = 256 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly string _url;
    private readonly string? _token;
    private string? _session;
    private string _protocol = ProtocolVersion;
    private int _id;

    public McpClient(string url, string? bearerToken)
    {
        _url = url;
        _token = bearerToken;
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ValuePulse PulseIQ", ["version"] = "1.0" },
        }, ct);
        _protocol = result?["protocolVersion"]?.GetValue<string>() ?? ProtocolVersion;
        await NotifyAsync("notifications/initialized", ct);
    }

    public async Task<List<ConnectorTool>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<ConnectorTool>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var p = new JsonObject();
            if (cursor != null) p["cursor"] = cursor;
            var r = await RequestAsync("tools/list", p, ct);
            foreach (var t in r?["tools"]?.AsArray() ?? new JsonArray())
                tools.Add(new ConnectorTool
                {
                    Name = t?["name"]?.GetValue<string>() ?? "",
                    Description = t?["description"]?.GetValue<string>(),
                    InputSchema = t?["inputSchema"]?.DeepClone(),
                });
            cursor = r?["nextCursor"]?.GetValue<string>();
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return tools.Where(t => t.Name != "").ToList();
    }

    /// <summary>The tool's text content (and resource links) as one string; tool errors come back as text too.</summary>
    public async Task<string> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var r = await RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }, ct);
        var sb = new StringBuilder();
        if (r?["isError"]?.GetValue<bool>() == true) sb.Append("TOOL ERROR: ");
        foreach (var c in r?["content"]?.AsArray() ?? new JsonArray())
        {
            var type = c?["type"]?.GetValue<string>();
            if (type == "text") sb.AppendLine(c?["text"]?.GetValue<string>());
            else if (type == "resource_link") sb.AppendLine($"[{c?["name"]}]({c?["uri"]})");
            else if (type == "resource") sb.AppendLine(c?["resource"]?["text"]?.GetValue<string>() ?? c?["resource"]?["uri"]?.GetValue<string>());
        }
        if (sb.Length == 0 && r?["structuredContent"] != null) sb.Append(r["structuredContent"]!.ToJsonString());
        var all = sb.ToString().Trim();
        // what goes on to the agent is at most MaxTextBytes (measured as JSON, like the built-in agent tools); a cut says so
        var fitted = AgentToolCaps.FitJson(all, MaxTextBytes);
        return fitted.Length < all.Length ? $"{fitted.TrimEnd()}\n(cut: result longer than {MaxTextBytes / 1024} KB)" : all;
    }

    private async Task NotifyAsync(string method, CancellationToken ct)
    {
        using var req = Build(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });
        using var res = await Http.SendAsync(req, ct);
    }

    private HttpRequestMessage Build(JsonObject body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(_token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (_session != null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocol);
        return req;
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var id = ++_id;
        using var req = Build(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            string? meta = null, reason = null;
            foreach (var h in res.Headers.WwwAuthenticate)
            {
                var m = System.Text.RegularExpressions.Regex.Match(h.Parameter ?? "", "resource_metadata=\"([^\"]+)\"");
                if (m.Success) meta = m.Groups[1].Value;
                // the server's reason ("invalid_token: audience mismatch" …), so a failed sign-in can be fixed
                var e = System.Text.RegularExpressions.Regex.Match(h.Parameter ?? "", "error=\"([^\"]+)\"");
                var d = System.Text.RegularExpressions.Regex.Match(h.Parameter ?? "", "error_description=\"([^\"]+)\"");
                if (e.Success) reason = e.Groups[1].Value + (d.Success ? ": " + d.Groups[1].Value : "");
            }
            if (reason == null)
            {
                var body = await ErrorBodyAsync(res, ct);
                if (!string.IsNullOrWhiteSpace(body)) reason = body.Length > 200 ? body[..200] : body;
            }
            throw new McpAuthRequiredException(meta, reason);
        }
        if (res.Headers.TryGetValues("Mcp-Session-Id", out var sid)) _session = sid.FirstOrDefault() ?? _session;
        if (!res.IsSuccessStatusCode)
        {
            var text = await ErrorBodyAsync(res, ct);
            throw new HttpRequestException($"The MCP server answered {(int)res.StatusCode}: {Trim(text, 200)}");
        }

        JsonNode? message = null;
        var type = res.Content.Headers.ContentType?.MediaType ?? "";
        // a reply longer than MaxReplyBytes is never read to its end (a cut JSON document cannot be parsed): it is refused
        var tooLong = new InvalidOperationException($"The MCP server's reply to {method} is longer than {MaxReplyBytes / (1024 * 1024)} MB, so it was not read");
        if (type.Contains("event-stream"))
        {
            // read events until the response with our id arrives, never more than MaxReplyBytes in all
            using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var bounded = new AgentToolCaps.BoundedReadStream(stream, MaxReplyBytes);
            using var reader = new StreamReader(bounded);
            var data = new StringBuilder();
            try
            {
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) != null)
                {
                    if (line.StartsWith("data:")) data.Append(line[5..].TrimStart());
                    else if (line.Length == 0 && data.Length > 0)
                    {
                        var node = JsonNode.Parse(data.ToString());
                        data.Clear();
                        if (node?["id"]?.ToString() == id.ToString()) { message = node; break; }
                    }
                }
            }
            catch (AgentToolCaps.BoundedReadStream.LimitException) { throw tooLong; }
            if (message == null && data.Length > 0) message = JsonNode.Parse(data.ToString());
        }
        else
        {
            using var stream = await res.Content.ReadAsStreamAsync(ct);
            var (text, more) = await AgentToolCaps.ReadPrefixAsync(stream, MaxReplyBytes, ct);
            if (more) throw tooLong;
            if (!string.IsNullOrWhiteSpace(text)) message = JsonNode.Parse(text);
        }
        if (message?["error"] is JsonNode err)
            throw new InvalidOperationException($"MCP {method} failed: {err["message"]?.GetValue<string>() ?? err.ToJsonString()}");
        // a reply with no answer in it (stream closed early, empty body) is a failure, not an empty success
        if (message?["result"] is not JsonNode result)
            throw new InvalidOperationException($"The MCP server ended its reply to {method} without an answer");
        return result;
    }

    /// <summary>The start of an error reply (only a few hundred characters are ever shown), never the whole of a huge one.</summary>
    private static async Task<string> ErrorBodyAsync(HttpResponseMessage res, CancellationToken ct)
    {
        using var stream = await res.Content.ReadAsStreamAsync(ct);
        return (await AgentToolCaps.ReadPrefixAsync(stream, 4096, ct)).Text;
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
