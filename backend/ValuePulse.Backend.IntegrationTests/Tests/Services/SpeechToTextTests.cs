using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Controllers;
using ValuePulse.Backend.API.Services.Auth;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.Repository;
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

    /// <summary>Parts are cut at quiet moments: a sentence that runs across the 10-minute mark comes back whole, exactly
    /// once. The fake server answers each part with the words whose time falls inside it, the way a real one hears
    /// only its part's audio (a sentence cut in two would come back as two fragments).</summary>
    [Fact]
    public async Task A_sentence_spanning_the_part_length_is_transcribed_whole_and_exactly_once()
    {
        // (start, end, text): speech with short pauses between sentences; one sentence runs from 596 s to 606 s
        var sentences = new List<(double Start, double End, string Text)>();
        for (var t = 0.0; t + 5.8 < 1500; t += 6.5) sentences.Add((t, t + 5.8, $"Filler sentence at {t:0.0}."));
        sentences.RemoveAll(x => x.End > 590 && x.Start < 612);
        sentences.Add((590.3, 595.6, "We reviewed the label printers."));
        sentences.Add((596.0, 606.0, "The vendor quoted ten weeks for delivery of the label printers which is longer than we planned."));
        sentences.Add((606.6, 611.8, "Dana will ask for a faster option."));
        sentences = sentences.OrderBy(x => x.Start).ToList();

        var chunker = new QuietCutChunker(sentences, 1500);
        var stub = new Stub((i, seen) =>
        {
            var part = chunker.Parts[(int)(seen.FileBytes - 1000)];
            var segs = new List<(double, double, string)>();
            foreach (var x in sentences)
            {
                var words = x.Text.Split(' ');
                var heard = words.Where((w, k) => { var at = x.Start + (x.End - x.Start) * (k + 0.5) / words.Length; return at >= part.Start && at < part.End; }).ToArray();
                if (heard.Length > 0) segs.Add((Math.Max(x.Start, part.Start) - part.Start, Math.Min(x.End, part.End) - part.Start, string.Join(' ', heard)));
            }
            return (HttpStatusCode.OK, Verbose(segs.ToArray()));
        });
        var cfg = Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:MaxRequestBytes", "4000"), ("Transcription:ChunkSeconds", "600"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, stub, chunker);

        var segs = await stt.TranscribeRecordingAsync(Webm(10_000), "p", null, 1500, default);

        Assert.True(chunker.Parts.Count >= 3);
        Assert.All(chunker.Parts, p => Assert.True(p.End - p.Start <= 600.001));
        var spanning = "The vendor quoted ten weeks for delivery of the label printers which is longer than we planned.";
        Assert.Single(segs, s => s.Text == spanning);
        Assert.DoesNotContain(segs, s => s.Text != spanning && spanning.Contains(s.Text)); // no fragment of it either
        Assert.Equal(sentences.Select(x => x.Text), segs.Select(s => s.Text)); // every sentence once, in order
    }

    /// <summary>Same quiet-cut rule as the ffmpeg splitter, on loudness made from a list of sentences (loud while
    /// speaking, quiet in the pauses), without ffmpeg.</summary>
    private sealed class QuietCutChunker : IAudioChunker
    {
        private readonly double[] _energy;
        public List<AudioChunk> Parts = new();
        public QuietCutChunker(IEnumerable<(double Start, double End, string Text)> speech, double seconds)
        {
            _energy = new double[(int)(seconds / FfmpegAudioChunker.FrameSeconds)];
            for (var i = 0; i < _energy.Length; i++) _energy[i] = 1e3; // background noise
            foreach (var x in speech)
                for (var i = (int)(x.Start / FfmpegAudioChunker.FrameSeconds); i < Math.Min(_energy.Length, (int)(x.End / FfmpegAudioChunker.FrameSeconds)); i++)
                    _energy[i] = 1e7 * (1 + 0.3 * Math.Sin(i)); // speech, uneven
        }
        public Task<IReadOnlyList<AudioChunk>> SplitAsync(byte[] audio, string ext, int chunkSeconds, CancellationToken ct)
        {
            var cuts = FfmpegAudioChunker.ChooseCuts(_energy, FfmpegAudioChunker.FrameSeconds, chunkSeconds, FfmpegAudioChunker.SearchSeconds, FfmpegAudioChunker.QuietSeconds);
            var bounds = new[] { 0.0 }.Concat(cuts).Append(_energy.Length * FfmpegAudioChunker.FrameSeconds).ToArray();
            Parts = Enumerable.Range(0, bounds.Length - 1).Select(i => new AudioChunk(bounds[i], bounds[i + 1], new byte[1000 + i], "ogg", "audio/ogg")).ToList();
            return Task.FromResult<IReadOnlyList<AudioChunk>>(Parts);
        }
    }

    [Fact]
    public void Cuts_land_in_the_quietest_pause_before_the_part_length_and_never_make_a_part_too_long()
    {
        // 25 minutes of steady sound with pauses at 580 s (deep) and 595 s (shallow); then one at 1150 s
        var e = Enumerable.Repeat(100.0, 150_000).ToArray();
        for (var i = 58_000; i < 58_060; i++) e[i] = 1;
        for (var i = 59_500; i < 59_560; i++) e[i] = 20;
        for (var i = 115_000; i < 115_050; i++) e[i] = 1;

        var cuts = FfmpegAudioChunker.ChooseCuts(e, 0.01, 600, 30, 0.4);

        Assert.Equal(2, cuts.Count);
        Assert.InRange(cuts[0], 580.0, 580.6);   // the quieter pause, not the one nearer 600 s
        Assert.InRange(cuts[1], 1150.0, 1150.5);
        Assert.True(cuts[1] - cuts[0] <= 600 && 1500 - cuts[1] <= 600);
    }

    [Fact]
    public void Without_any_pause_the_cut_is_at_the_part_length_and_short_audio_is_not_cut()
    {
        Assert.Equal(new[] { 600.0, 1200.0 }, FfmpegAudioChunker.ChooseCuts(Enumerable.Repeat(5.0, 150_000).ToArray(), 0.01, 600, 30, 0.4));
        Assert.Empty(FfmpegAudioChunker.ChooseCuts(Enumerable.Repeat(5.0, 60_000).ToArray(), 0.01, 600, 30, 0.4));
    }

    [Fact]
    public async Task Own_server_gets_an_hour_long_recording_in_parts_even_when_it_is_under_the_size_limit()
    {
        var stub = new Stub((i, _) => (HttpStatusCode.OK, Verbose((1, 5, $"Part {i}."))));
        var chunker = new FakeChunker(6);
        // a 60-minute Companion recording is about 15 MB: under the 25 MB request limit
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1")), NullLogger.Instance, stub, chunker);

        Assert.True(stt.ShouldSplit(15_000_000, 3600));
        var segs = await stt.TranscribeRecordingAsync(Webm(15_000), "p", null, 3600, default);

        Assert.Equal(1, chunker.Calls);
        Assert.Equal(6, stub.Calls.Count);
        Assert.Equal(6, segs.Count);
    }

    [Fact]
    public async Task Own_server_short_recordings_stay_one_request_and_unknown_length_is_split_unless_small()
    {
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1")), NullLogger.Instance, null, null);
        Assert.False(stt.ShouldSplit(5_000_000, 300));          // 5 minutes: one request
        Assert.False(stt.ShouldSplit(5_000_000, 600));          // exactly the part length
        Assert.True(stt.ShouldSplit(500_000, 601));
        Assert.True(stt.ShouldSplit(SpeechToText.SmallAudioBytes + 1, 0)); // length unknown: split (one part if short)
        Assert.False(stt.ShouldSplit(SpeechToText.SmallAudioBytes, 0));

        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 2, "Short."))));
        var chunker = new FakeChunker(3);
        await new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1")), NullLogger.Instance, stub, chunker)
            .TranscribeRecordingAsync(Webm(5000), "p", null, 120, default);
        Assert.Equal(0, chunker.Calls);
        Assert.Single(stub.Calls);
    }

    [Fact]
    public async Task Openai_still_gets_an_hour_long_recording_under_the_size_limit_in_one_request()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, Verbose((0, 2, "Whole hour."))));
        var chunker = new FakeChunker(6);
        var stt = new SpeechToText(Config(("OpenAI:ApiKey", "sk-test-not-real")), NullLogger.Instance, stub, chunker);

        Assert.False(stt.ShouldSplit(15_000_000, 3600));
        Assert.False(stt.ShouldSplit(15_000_000, 0));
        Assert.True(stt.ShouldSplit(26L * 1024 * 1024, 3600));
        await stt.TranscribeRecordingAsync(Webm(15_000), "p", null, 3600, default);
        Assert.Equal(0, chunker.Calls);
        Assert.Single(stub.Calls);
        Assert.Equal(600, stt.TimeoutSeconds); // the same 10-minute limit as before
    }

    /// <summary>Waits until cancelled, like a server that never answers.</summary>
    private sealed class Silent : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_request_that_takes_longer_than_the_timeout_fails_with_a_clear_message_naming_the_part()
    {
        var handler = new Silent();
        var cfg = Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:TimeoutSeconds", "1"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, handler, new FakeChunker(3));
        Assert.Equal(1, stt.TimeoutSeconds);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SpeechToTextException>(() => stt.TranscribeRecordingAsync(Webm(10_000), "p", null, 1800, default));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Equal(504, ex.Status);
        Assert.Contains("Part 1 of 3", ex.Message);
        Assert.Contains("did not answer within 1 s", ex.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void Spoken_questions_keep_their_90_second_limit_by_default_and_recordings_keep_600()
    {
        var stt = new SpeechToText(Config(), NullLogger.Instance, null, null);
        Assert.Equal(90, stt.QuestionTimeoutSeconds);
        Assert.Equal(600, stt.TimeoutSeconds);
        var set = new SpeechToText(Config(("Transcription:QuestionTimeoutSeconds", "20"), ("Transcription:TimeoutSeconds", "900")), NullLogger.Instance, null, null);
        Assert.Equal((20, 900), (set.QuestionTimeoutSeconds, set.TimeoutSeconds));
    }

    [Fact]
    public async Task A_spoken_question_uses_the_question_limit_not_the_recording_limit()
    {
        var handler = new Silent();
        var cfg = Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:QuestionTimeoutSeconds", "1"), ("Transcription:TimeoutSeconds", "600"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, handler, new FakeChunker(1));
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SpeechToTextException>(() => stt.SendAsync(Webm(3000), "question.webm", "audio/webm", Array.Empty<KeyValuePair<string, string>>(), default, question: true));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Equal(504, ex.Status);
        Assert.Contains("within 1 s (Transcription:QuestionTimeoutSeconds)", ex.Message);
    }

    private sealed class Me : ICurrentUserContext
    {
        public long CompanyId => 4100;
        public long UserId => 4101;
        public long RoleId => 0;
    }

    [Fact]
    public async Task The_voice_question_endpoint_gives_up_after_the_question_limit()
    {
        var cfg = Config(("Transcription:BaseUrl", "http://stt.local/v1"), ("Transcription:QuestionTimeoutSeconds", "1"));
        var stt = new SpeechToText(cfg, NullLogger.Instance, new Silent(), new FakeChunker(1));
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var controller = new AiAudioController(cfg, db, new Me(), NullLogger<AiAudioController>.Instance, null, stt);
        var bytes = Webm(3000);
        var clip = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "audio", "q.webm") { Headers = new HeaderDictionary(), ContentType = "audio/webm" };
        var sw = Stopwatch.StartNew();
        var result = Assert.IsType<ObjectResult>(await controller.Transcribe(clip, null, default));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Equal(502, result.StatusCode);
    }

    /// <summary>Throws like a server that refuses the connection, on one request.</summary>
    private sealed class Refuses : HttpMessageHandler
    {
        private readonly int _on;
        public int Calls;
        public Refuses(int on) { _on = on; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == _on) throw new HttpRequestException("Connection refused (stt.internal.example:8000)");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Verbose((0, 2, "Ok.")), Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_names_the_part_but_not_the_server_address()
    {
        var handler = new Refuses(2);
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.internal.example:8000/v1"), ("Transcription:MaxRequestBytes", "4000")), NullLogger.Instance, handler, new FakeChunker(4));
        var ex = await Assert.ThrowsAsync<SpeechToTextException>(() => stt.TranscribeRecordingAsync(Webm(10_000), "p", null, 2400, default));
        Assert.Equal("Part 2 of 4 could not be transcribed. " + SpeechToText.Unreachable, ex.Message);
        Assert.DoesNotContain("stt.internal", ex.Message);
        Assert.Equal(2, handler.Calls); // stops at the failed part
    }

    [Fact]
    public async Task Audio_ffmpeg_cannot_read_fails_without_ffmpeg_output_or_temporary_paths()
    {
        var junk = new byte[50_000];
        new Random(7).NextBytes(junk);
        var ex = await Assert.ThrowsAsync<SpeechToTextException>(() => new FfmpegAudioChunker().SplitAsync(junk, "webm", 600, default));
        Assert.DoesNotContain("vp-stt-", ex.Message);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('/'), ex.Message);
        Assert.True(ex.Message is "The recording's audio could not be split for transcription." or "Long recordings need ffmpeg on the server to be split for transcription.", ex.Message);
    }

    [Fact]
    public async Task Cancelling_the_job_is_not_reported_as_a_timeout()
    {
        var stt = new SpeechToText(Config(("Transcription:BaseUrl", "http://stt.local/v1")), NullLogger.Instance, new Silent(), new FakeChunker(1));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stt.TranscribeRecordingAsync(Webm(5000), "p", null, 60, cts.Token));
    }

    /// <summary>The real splitter on a generated 3½-minute tone with three short pauses (at 45 s, 100 s and 150 s) and
    /// a continuous stretch across the 60-second mark: each cut lands in a pause, no part is longer than 60 s, and the
    /// parts cover the audio end to end. Needs ffmpeg (installed in the API image); passes without checking when it
    /// isn't on this machine.</summary>
    [Fact]
    public async Task Ffmpeg_cuts_long_audio_at_pauses_into_parts_that_cover_it_end_to_end()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-stt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "tone.wav");
            var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in new[] { "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                         "aevalsrc=exprs='0.5*sin(2*PI*440*t)*(1-between(t,45,45.6))*(1-between(t,100,100.6))*(1-between(t,150,150.6))':d=210:s=16000",
                         "-ac", "1", wav })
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
            Assert.InRange(chunks[1].Start, 44.95, 45.65);
            Assert.InRange(chunks[2].Start, 99.95, 100.65);
            Assert.InRange(chunks[3].Start, 149.95, 150.65);
            Assert.All(chunks, c => Assert.True(c.End - c.Start <= 60.05));
            Assert.Equal(210, chunks[^1].End, 0);
            Assert.All(chunks, c => Assert.Equal(("ogg", (byte)'O'), (c.Ext, c.Bytes[0])));
            Assert.All(chunks, c => Assert.True(c.Bytes.Length < 400_000));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
