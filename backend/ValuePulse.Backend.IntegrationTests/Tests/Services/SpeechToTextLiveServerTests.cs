using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Collab;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>
/// A whole recording through the real transcription path (ffmpeg split + the configured speech-to-text server), the
/// way a CollabIQ recording is transcribed. Runs only when a transcription server and an audio file are named:
/// <list type="bullet">
/// <item><c>VP_TEST_STT_URL</c>: the server's API root, e.g. <c>http://127.0.0.1:8000/v1</c></item>
/// <item><c>VP_TEST_STT_AUDIO</c>: path of the recording's audio</item>
/// <item><c>VP_TEST_STT_MODEL</c> (optional): the model name the server expects</item>
/// <item><c>VP_TEST_STT_CHUNK_SECONDS</c> (optional): part length when the audio is over the request limit</item>
/// <item><c>VP_TEST_STT_MAX_REQUEST_BYTES</c> (optional): largest audio sent in one request</item>
/// <item><c>VP_TEST_STT_DURATION</c> (optional): the recording's length in seconds, as the recorder reports it</item>
/// <item><c>VP_TEST_STT_TIMEOUT_SECONDS</c> (optional): how long one request may take</item>
/// <item><c>VP_TEST_STT_OUT</c> (optional): where to write the transcript, the parts and the requests as JSON</item>
/// </list>
/// Otherwise it is reported as skipped, not passed.
/// </summary>
public class SpeechToTextLiveServerTests
{
    private const string EnvUrl = "VP_TEST_STT_URL", EnvAudio = "VP_TEST_STT_AUDIO";

    public sealed class LiveTranscriptionFactAttribute : FactAttribute
    {
        public LiveTranscriptionFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvUrl)) || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvAudio)))
                Skip = $"Set {EnvUrl} and {EnvAudio} to transcribe a recording with a real speech-to-text server.";
        }
    }

    /// <summary>The ffmpeg split, remembering each part it produced.</summary>
    private sealed class RecordingChunker : IAudioChunker
    {
        private readonly FfmpegAudioChunker _inner = new();
        public IReadOnlyList<AudioChunk> Parts = Array.Empty<AudioChunk>();
        public async Task<IReadOnlyList<AudioChunk>> SplitAsync(byte[] audio, string ext, int chunkSeconds, CancellationToken ct) =>
            Parts = await _inner.SplitAsync(audio, ext, chunkSeconds, ct);
    }

    /// <summary>The real network, remembering where each request went, its answer and how long it took.</summary>
    private sealed class Watch : DelegatingHandler
    {
        public readonly List<(string Url, int Status, double Seconds)> Requests = new();
        public Watch() : base(new HttpClientHandler()) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var res = await base.SendAsync(request, ct);
            lock (Requests) Requests.Add((request.RequestUri!.ToString(), (int)res.StatusCode, sw.Elapsed.TotalSeconds));
            return res;
        }
    }

    [LiveTranscriptionFact]
    public async Task Whole_recording_is_transcribed_and_no_part_is_missing()
    {
        var url = Environment.GetEnvironmentVariable(EnvUrl)!;
        var audio = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable(EnvAudio)!);
        var settings = new Dictionary<string, string?> { ["Transcription:BaseUrl"] = url };
        if (Environment.GetEnvironmentVariable("VP_TEST_STT_MODEL") is { Length: > 0 } model) settings["Transcription:Model"] = model;
        if (Environment.GetEnvironmentVariable("VP_TEST_STT_CHUNK_SECONDS") is { Length: > 0 } secs) settings["Transcription:ChunkSeconds"] = secs;
        if (Environment.GetEnvironmentVariable("VP_TEST_STT_MAX_REQUEST_BYTES") is { Length: > 0 } max) settings["Transcription:MaxRequestBytes"] = max;
        if (Environment.GetEnvironmentVariable("VP_TEST_STT_TIMEOUT_SECONDS") is { Length: > 0 } limit) settings["Transcription:TimeoutSeconds"] = limit;
        var duration = double.TryParse(Environment.GetEnvironmentVariable("VP_TEST_STT_DURATION"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var chunker = new RecordingChunker();
        var watch = new Watch();
        var stt = new SpeechToText(cfg, NullLogger.Instance, watch, chunker);

        var sw = Stopwatch.StartNew();
        var segments = await stt.TranscribeRecordingAsync(audio, "A business meeting: Weekly operations review.", null, duration, CancellationToken.None);
        sw.Stop();

        var parts = chunker.Parts.Select((p, i) => new
        {
            Part = i + 1, p.Start, p.End, Bytes = p.Bytes.LongLength,
            Segments = segments.Count(s => (s.Start + s.End) / 2 >= p.Start && (s.Start + s.End) / 2 < p.End),
            Words = segments.Where(s => (s.Start + s.End) / 2 >= p.Start && (s.Start + s.End) / 2 < p.End).Sum(s => s.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length),
        }).ToList();

        if (Environment.GetEnvironmentVariable("VP_TEST_STT_OUT") is { Length: > 0 } outPath)
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(new
            {
                Server = url, stt.RecordingModel, AudioBytes = audio.LongLength, DurationSeconds = duration, stt.MaxRequestBytes, stt.ChunkSeconds, stt.TimeoutSeconds,
                Split = stt.ShouldSplit(audio.LongLength, duration),
                WallSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1), Parts = parts,
                Requests = watch.Requests.Select(r => new { r.Url, r.Status, Seconds = Math.Round(r.Seconds, 1) }),
                Segments = segments,
            }, new JsonSerializerOptions { WriteIndented = true }));

        segments.Should().NotBeEmpty();
        watch.Requests.Should().OnlyContain(r => r.Url.StartsWith(url.TrimEnd('/') + "/") && r.Status == 200);
        if (stt.ShouldSplit(audio.LongLength, duration) && chunker.Parts.Count > 1)
        {
            parts.Should().HaveCountGreaterThan(1);
            watch.Requests.Should().HaveCount(parts.Count, "every part is sent once");
            parts.Should().OnlyContain(p => p.Segments > 0, "every part of the recording has text in the transcript");
        }
        else watch.Requests.Should().ContainSingle();
        if (audio.LongLength > stt.MaxRequestBytes) parts.Should().HaveCountGreaterThan(1);
    }
}
