using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.Connectors.AI;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>
/// Ask across meetings and mail with a real model server (OpenAI-compatible, e.g. a local Ollama) over a set of
/// questions, people, recordings and mailboxes described in a JSON file. Runs only when these are set:
/// <list type="bullet">
/// <item><c>VP_TEST_ASK_URL</c>: the model server's API root, e.g. <c>http://127.0.0.1:11434/v1</c></item>
/// <item><c>VP_TEST_ASK_MODEL</c>: the model name</item>
/// <item><c>VP_TEST_ASK_CASES</c>: the JSON file (people, recordings with their transcripts, mailboxes, questions, and
/// claims to check)</item>
/// <item><c>VP_TEST_ASK_OUT</c>: where to write every answer, citation, check and request as JSON</item>
/// </list>
/// The answers go through the same code as the product (sources the person may see, the model client, the claim
/// checks). Otherwise it is reported as skipped, not passed.
/// </summary>
public class CollabCitedAskLiveModelTests
{
    public sealed class LiveAskFactAttribute : FactAttribute
    {
        public LiveAskFactAttribute()
        {
            if (new[] { "VP_TEST_ASK_URL", "VP_TEST_ASK_MODEL", "VP_TEST_ASK_CASES", "VP_TEST_ASK_OUT" }.Any(v => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))))
                Skip = "Set VP_TEST_ASK_URL, VP_TEST_ASK_MODEL, VP_TEST_ASK_CASES and VP_TEST_ASK_OUT to ask a real model server.";
        }
    }

    private sealed class Watch : DelegatingHandler
    {
        public readonly List<object> Requests = new();
        public Watch() : base(new HttpClientHandler()) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var res = await base.SendAsync(request, ct);
            lock (Requests) Requests.Add(new { url = request.RequestUri!.ToString(), status = (int)res.StatusCode, seconds = Math.Round(sw.Elapsed.TotalSeconds, 2) });
            return res;
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { Timeout = TimeSpan.FromMinutes(20) };
    }

    private sealed class AsGiven : IAiModelSelectionResolver
    {
        public Task<AiModelRequestContext> ResolveChatAsync(AiModelRequestContext c, CancellationToken ct = default) => Task.FromResult(c);
        public Task<AiModelRequestContext> ResolveEmbeddingAsync(AiModelRequestContext c, CancellationToken ct = default) => Task.FromResult(c);
    }

    private static string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    [LiveAskFact]
    public async Task Every_question_is_answered_from_sources_the_asker_may_see()
    {
        var url = Environment.GetEnvironmentVariable("VP_TEST_ASK_URL")!.TrimEnd('/');
        var modelName = Environment.GetEnvironmentVariable("VP_TEST_ASK_MODEL")!;
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("VP_TEST_ASK_CASES")!));
        var root = doc.RootElement;
        using var world = new CollabCitedAskWorld();

        foreach (var u in root.GetProperty("users").EnumerateArray())
            world.User(u.GetProperty("company").GetInt64(), u.GetProperty("id").GetInt64(), S(u, "name"), S(u, "email"));
        var caseDir = Path.GetDirectoryName(Path.GetFullPath(Environment.GetEnvironmentVariable("VP_TEST_ASK_CASES")!))!;
        foreach (var r in root.GetProperty("recordings").EnumerateArray())
        {
            var path = S(r, "transcript");
            using var t = JsonDocument.Parse(await File.ReadAllTextAsync(Path.IsPathRooted(path) ? path : Path.Combine(caseDir, path)));
            var segs = t.RootElement.GetProperty("Segments").EnumerateArray()
                .Select(s => new CollabSegment(s.GetProperty("Start").GetDouble(), s.GetProperty("End").GetDouble(), s.GetProperty("Text").GetString() ?? "")).ToList();
            world.Recording(r.GetProperty("company").GetInt64(), r.GetProperty("owner").GetInt64(), S(r, "title"), segs,
                r.GetProperty("guests").EnumerateArray().Select(g => g.GetString()!), S(r, "visibility") is { Length: > 0 } v ? v : "private", Guid.Parse(S(r, "id")));
        }
        foreach (var box in root.GetProperty("mailboxes").EnumerateObject())
            foreach (var m in box.Value.EnumerateArray())
                world.Mail.Add(long.Parse(box.Name), new CollabAskMail(S(m, "messageId"), S(m, "from"), S(m, "to"), DateTime.Parse(S(m, "date"), null, System.Globalization.DateTimeStyles.AdjustToUniversal), S(m, "subject"), S(m, "text")));

        var watch = new Watch();
        var factory = new AiRuntimeServiceFactory(new Clients(watch), Options.Create(new AiProviderRuntimeOptions()));
        var defaults = Options.Create(new AiDefaultProviderOptions { ProviderId = AiProviderIds.Ollama, ModelId = modelName, Endpoint = url, Temperature = 0, TopP = 1 });
        var ai = new OpenAIService(new DefaultAiChatCompletionClient(factory, defaults), new AsGiven(), new NoopAiUsageLogger(), defaults);
        var ask = world.Service(new CollabAskModel(ai));

        var results = new List<object>();
        var total = Stopwatch.StartNew();
        foreach (var q in root.GetProperty("asks").EnumerateArray())
        {
            var company = q.GetProperty("company").GetInt64();
            var asker = q.GetProperty("asker").GetInt64();
            var input = new CollabCitedAskInput { Question = S(q, "question") };
            if (q.TryGetProperty("recordingIds", out var ids)) input.RecordingIds = ids.EnumerateArray().Select(i => Guid.Parse(i.GetString()!)).ToList();
            var before = watch.Requests.Count;
            var sw = Stopwatch.StartNew();
            try
            {
                var a = await ask.AskAsync(company, asker, input, CancellationToken.None);
                results.Add(new { key = S(q, "key"), asker, company, input.Question, input.RecordingIds, seconds = Math.Round(sw.Elapsed.TotalSeconds, 1), refused = (int?)null, answer = a, modelRequests = watch.Requests.Count - before });
            }
            catch (CollabException ex)
            {
                results.Add(new { key = S(q, "key"), asker, company, input.Question, input.RecordingIds, seconds = Math.Round(sw.Elapsed.TotalSeconds, 1), refused = (int?)ex.Status, answer = (CollabAskAnswer?)null, modelRequests = watch.Requests.Count - before, error = ex.Message });
            }
        }

        // claims written in advance (some deliberately unsupported), checked by the same claim checks against the
        // sources the asker may see
        var planted = new List<object>();
        if (root.TryGetProperty("planted", out var plantedCases))
            foreach (var p in plantedCases.EnumerateArray())
            {
                var company = p.GetProperty("company").GetInt64();
                var asker = p.GetProperty("asker").GetInt64();
                var recs = await world.Recordings.AskableAsync(company, asker, null, 5, CancellationToken.None);
                var mails = await world.Mail.FindAsync(company, asker, new[] { "" }, 1000, CancellationToken.None);
                var windows = CollabCitedAskService.Windows(recs);
                var passages = windows.Select((w, i) => Numbered(w, $"R{i + 1}"))
                    .Concat(mails.Select((m, i) => new CollabAskPassage { Id = $"E{i + 1}", Kind = "email", MessageId = m.MessageId, From = m.From, To = m.To, Date = m.Date, Subject = m.Subject, Text = m.Text })).ToList();
                var cites = new List<CollabAskDraftCite>();
                foreach (var c in p.GetProperty("cites").EnumerateArray())
                {
                    var quote = S(c, "quote");
                    var id = S(c, "source") switch
                    {
                        "recording" => passages.FirstOrDefault(x => x.Kind == "recording" && x.Start <= c.GetProperty("at").GetDouble() && c.GetProperty("at").GetDouble() < x.End)?.Id ?? "R-none",
                        "email" => passages.FirstOrDefault(x => x.Kind == "email" && x.MessageId == S(c, "messageId"))?.Id ?? "E-none",
                        _ => S(c, "id"),
                    };
                    cites.Add(new CollabAskDraftCite(id, quote));
                }
                var checkedClaims = await ask.VerifyAsync(company, asker, new[] { new CollabAskDraftClaim(S(p, "text"), cites) }, passages, CancellationToken.None);
                planted.Add(new { key = S(p, "key"), asker, text = S(p, "text"), cites, result = checkedClaims.Single() });
            }

        var outPath = Environment.GetEnvironmentVariable("VP_TEST_ASK_OUT")!;
        await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(new
        {
            server = url, model = modelName, wallSeconds = Math.Round(total.Elapsed.TotalSeconds, 1), answers = results, planted, requests = watch.Requests,
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        results.Should().NotBeEmpty();
        watch.Requests.Should().OnlyContain(r => JsonSerializer.Serialize(r, (JsonSerializerOptions?)null).Contains(url + "/"), "every model request goes to the configured server");
    }

    private static CollabAskPassage Numbered(CollabAskPassage p, string id) => new()
    {
        Id = id, Kind = p.Kind, RecordingId = p.RecordingId, RecordingTitle = p.RecordingTitle, Segments = p.Segments, Text = p.Text,
    };
}
