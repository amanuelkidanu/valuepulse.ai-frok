using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Collab;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>Speech-to-text goes to the configured server (OpenAI by default); long audio is split and joined with its times. No network.</summary>
public class SpeechToTextTests
{
    private sealed class Seen
    {
        public string Url = "";
        public string? Auth;
        public Dictionary<string, string> Fields = new();
        public long FileBytes;
    }

    /// <summary>Answers every request with <paramref name="answer"/> and remembers what was sent.</summary>
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<int, Seen, (HttpStatusCode, string)> _answer;
        public readonly List<Seen> Calls = new();
        public Stub(Func<int, Seen, (HttpStatusCode, string)> answer) { _answer = answer; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var seen = new Seen { Url = request.RequestUri!.ToString(), Auth = request.Headers.Authorization?.ToString() };
            if (request.Content is MultipartFormDataContent form)
                foreach (var part in form)
                {
                    var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                    if (name == "file") seen.FileBytes = (await part.ReadAsByteArrayAsync(ct)).LongLength;
                    else seen.Fields[name] = await part.ReadAsStringAsync(ct);
                }
            lock (Calls) Calls.Add(seen);
            var (status, body) = _answer(Calls.Count - 1, seen);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Splits into fixed parts without ffmpeg.</summary>
    private sealed class FakeChunker : IAudioChunker
    {
        private readonly int _parts;
        public int Calls;
        public FakeChunker(int parts) { _parts = parts; }
        public Task<IReadOnlyList<AudioChunk>> SplitAsync(byte[] audio, string ext, int chunkSeconds, CancellationToken ct)
        {
            Calls++;
            IReadOnlyList<AudioChunk> list = Enumerable.Range(0, _parts)
                .Select(i => new AudioChunk(i * chunkSeconds, (i + 1) * chunkSeconds, new byte[1000 + i], "ogg", "audio/ogg")).ToList();
            return Task.FromResult(list);
        }
    }

    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build();

    private static string Verbose(params (double Start, double End, string Text)[] segs) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            text = string.Join(" ", segs.Select(s => s.Text)),
            segments = segs.Select(s => new { start = s.Start, end = s.End, text = s.Text, no_speech_prob = 0.01, avg_logprob = -0.2, compression_ratio = 1.3 }),
        });

    private static byte[] Webm(int bytes)
    {
        var b = new byte[bytes];
        b[0] = 0x1A; b[1] = 0x45; b[2] = 0xDF; b[3] = 0xA3;
        return b;
    }

    [Fact]
    public async Task Without_settings_requests_go_to_openai_with_the_same_model_and_key_as_before()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 4, "Hello team."))));
        var stt = new SpeechToText(Config(("OpenAI:ApiKey", "sk-test-not-real")), NullLogger.Instance, stub, new FakeChunker(1));

        var segs = await stt.TranscribeRecordingAsync(Webm(5000), "A business meeting: x.", "en", 4, default);

        var call = Assert.Single(stub.Calls);
        Assert.Equal("https://api.openai.com/v1/audio/transcriptions", call.Url);
        Assert.Equal("Bearer sk-test-not-real", call.Auth);
        Assert.Equal("whisper-1", call.Fields["model"]);
        Assert.Equal("verbose_json", call.Fields["response_format"]);
        Assert.Equal("en", call.Fields["language"]);
        Assert.Equal("Hello team.", Assert.Single(segs).Text);
        Assert.Equal("gpt-4o-mini-transcribe", stt.QuestionModel);
    }

    [Fact]
    public async Task Own_server_gets_the_request_without_any_key_and_the_openai_key_is_never_sent_there()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 4, "Hello team."))));
        var cfg = Config(("Transcription:BaseUrl", "http://stt.internal:8000/v1/"), ("Transcription:Model", "local-large-v3"), ("OpenAI:ApiKey", "sk-test-not-real"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, stub, new FakeChunker(1));

        Assert.True(stt.IsReady);
        await stt.TranscribeRecordingAsync(Webm(5000), "p", null, 4, default);

        var call = Assert.Single(stub.Calls);
        Assert.Equal("http://stt.internal:8000/v1/audio/transcriptions", call.Url);
        Assert.Null(call.Auth);
        Assert.Equal("local-large-v3", call.Fields["model"]);
        Assert.False(call.Fields.ContainsKey("language"));
        Assert.Equal("local-large-v3", stt.QuestionModel); // a server you run: questions use the same model unless set
    }

    [Fact]
    public async Task Own_server_with_its_own_key_and_empty_values_are_treated_as_unset()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 4, "Hi."))));
        var cfg = Config(("Transcription:BaseUrl", "https://stt.example.test/v1"), ("Transcription:ApiKey", "local-key"), ("Transcription:Model", " "));
        var stt = new SpeechToText(cfg, NullLogger.Instance, stub, new FakeChunker(1));
        await stt.TranscribeRecordingAsync(Webm(5000), "p", null, 4, default);
        Assert.Equal("Bearer local-key", stub.Calls[0].Auth);
        Assert.Equal("whisper-1", stub.Calls[0].Fields["model"]);
    }

    [Fact]
    public void Openai_without_a_key_is_not_ready()
    {
        var prior = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
            Assert.False(new SpeechToText(Config(), NullLogger.Instance, null, null).IsReady);
            Assert.False(new SpeechToText(Config(("Transcription:BaseUrl", "")), NullLogger.Instance, null, null).IsReady);
        }
        finally { Environment.SetEnvironmentVariable("OPENAI_API_KEY", prior); }
    }

    [Fact]
    public async Task Audio_over_the_limit_is_split_every_part_is_sent_once_and_times_are_offset()
    {
        var stub = new Stub((i, _) => (HttpStatusCode.OK, Verbose((1.0, 5.5, $"Part {i} first."), (300.2, 598.9, $"Part {i} last."))));
        var chunker = new FakeChunker(3);
        var cfg = Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:MaxRequestBytes", "4000"), ("Transcription:ChunkSeconds", "600"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, stub, chunker);

        var segs = await stt.TranscribeRecordingAsync(Webm(10_000), "A business meeting: Plan.", null, 1800, default);

        Assert.Equal(1, chunker.Calls);
        Assert.Equal(3, stub.Calls.Count);
        Assert.Equal(new long[] { 1000, 1001, 1002 }, stub.Calls.Select(c => c.FileBytes).ToArray()); // each part once, in order
        Assert.Equal(6, segs.Count);
        Assert.Equal(new[] { 1.0, 300.2, 601.0, 900.2, 1201.0, 1500.2 }, segs.Select(s => s.Start).ToArray());
        Assert.Equal(1798.9, segs[^1].End);
        Assert.Equal(new[] { "Part 0 first.", "Part 0 last.", "Part 1 first.", "Part 1 last.", "Part 2 first.", "Part 2 last." }, segs.Select(s => s.Text).ToArray());
        // later parts carry the end of the previous part as context
        Assert.Equal("A business meeting: Plan.", stub.Calls[0].Fields["prompt"]);
        Assert.Contains("Part 0 last.", stub.Calls[1].Fields["prompt"]);
    }

    [Fact]
    public async Task Audio_at_the_limit_is_one_request_without_splitting()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 2, "One."))));
        var chunker = new FakeChunker(3);
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:MaxRequestBytes", "4000")), NullLogger.Instance, stub, chunker);
        await stt.TranscribeRecordingAsync(Webm(4000), "p", null, 2, default);
        Assert.Equal(0, chunker.Calls);
        Assert.Single(stub.Calls);
    }

    [Fact]
    public async Task A_failing_part_fails_the_whole_transcript_and_names_the_part()
    {
        var stub = new Stub((i, _) => i == 1 ? (HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}") : (HttpStatusCode.OK, Verbose((0, 2, "Ok."))));
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:MaxRequestBytes", "4000")), NullLogger.Instance, stub, new FakeChunker(3));
        var ex = await Assert.ThrowsAsync<SpeechToTextException>(() => stt.TranscribeRecordingAsync(Webm(10_000), "p", null, 1800, default));
        Assert.Equal(500, ex.Status);
        Assert.Contains("Part 2 of 3", ex.Message);
        Assert.Equal(2, stub.Calls.Count); // stops at the failed part
    }

    [Fact]
    public async Task A_server_that_returns_only_text_gets_one_segment_per_part()
    {
        var stub = new Stub((i, _) => (HttpStatusCode.OK, $"{{\"text\":\"Whole part {i}.\"}}"));
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:MaxRequestBytes", "4000")), NullLogger.Instance, stub, new FakeChunker(2));
        var segs = await stt.TranscribeRecordingAsync(Webm(10_000), "p", null, 1200, default);
        Assert.Equal(new[] { (0.0, 600.0), (600.0, 1200.0) }, segs.Select(s => (s.Start, s.End)).ToArray());
    }

    [Fact]
    public void Likely_silence_and_looping_text_are_dropped()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"segments":[
              {"start":0,"end":2,"text":"Real words.","no_speech_prob":0.1,"avg_logprob":-0.3,"compression_ratio":1.2},
              {"start":2,"end":4,"text":"Thanks for watching","no_speech_prob":0.9,"avg_logprob":-0.9,"compression_ratio":1.2},
              {"start":4,"end":6,"text":"la la la la la","no_speech_prob":0.1,"avg_logprob":-0.3,"compression_ratio":3.0}
            ]}
            """);
        var segs = SpeechToText.Segments(doc.RootElement, 10, 6);
        var only = Assert.Single(segs);
        Assert.Equal((10.0, 12.0, "Real words."), (only.Start, only.End, only.Text));
    }

    /// <summary>The real splitter on a generated 3½-minute tone: parts cover the whole audio with no gap. Needs ffmpeg
    /// (installed in the API image); passes without checking when it isn't on this machine.</summary>
    [Fact]
    public async Task Ffmpeg_splits_long_audio_into_parts_that_cover_it_end_to_end()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-stt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "tone.wav");
            var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in new[] { "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=210", "-ac", "1", "-ar", "16000", wav })
                psi.ArgumentList.Add(a);
            Process? p;
            try { p = Process.Start(psi); } catch (System.ComponentModel.Win32Exception) { return; }
            if (p == null) return;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) return;

            var chunks = await new FfmpegAudioChunker().SplitAsync(await File.ReadAllBytesAsync(wav), "wav", 60, default);

            Assert.Equal(4, chunks.Count);
            Assert.Equal(0, chunks[0].Start, 1);
            for (var i = 1; i < chunks.Count; i++) Assert.Equal(chunks[i - 1].End, chunks[i].Start, 1);
            Assert.Equal(210, chunks[^1].End, 0);
            Assert.All(chunks, c => Assert.Equal(("ogg", (byte)'O'), (c.Ext, c.Bytes[0])));
            Assert.All(chunks, c => Assert.True(c.Bytes.Length < 400_000));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
