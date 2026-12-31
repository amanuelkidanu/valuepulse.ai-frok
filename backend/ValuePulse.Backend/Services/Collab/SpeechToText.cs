using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ValuePulse.Backend.API.Services.Collab;

/// <summary>
/// Speech-to-text for CollabIQ recordings and spoken PulseIQ questions. Any server that implements OpenAI's
/// <c>POST {base}/audio/transcriptions</c> API can be used: OpenAI itself (the default) or a transcription server the
/// company runs. Settings (all optional; empty means unset):
/// <list type="bullet">
/// <item><c>Transcription:BaseUrl</c>: API root, default <c>https://api.openai.com/v1</c></item>
/// <item><c>Transcription:Model</c>: model for recordings (needs timestamped segments), default <c>whisper-1</c>
///   (older setting <c>Collab:TranscribeModel</c> still works)</item>
/// <item><c>Transcription:QuestionModel</c>: model for spoken questions, default <c>gpt-4o-mini-transcribe</c> on OpenAI
///   (older setting <c>OpenAI:TranscribeModel</c>), otherwise the recording model</item>
/// <item><c>Transcription:ApiKey</c>: bearer key; with the OpenAI address the OpenAI key settings are used. The OpenAI key
///   is never sent to another address.</item>
/// <item><c>Transcription:MaxRequestBytes</c>: largest audio sent in one request, default 25 MB</item>
/// <item><c>Transcription:ChunkSeconds</c>: longest part when longer audio is split, default 600. Parts are cut at the
///   quietest moment shortly before that length, so a word or sentence is not cut in two.</item>
/// <item><c>Transcription:TimeoutSeconds</c>: how long one recording request (one part) may take, default 600</item>
/// <item><c>Transcription:QuestionTimeoutSeconds</c>: how long a spoken question may take, default 90</item>
/// </list>
/// With OpenAI, audio is split only when it is over <c>MaxRequestBytes</c>. With a server you run, audio longer than
/// <c>ChunkSeconds</c> is also split, so one request never holds an hour of audio on a slower server.
/// </summary>
public sealed class SpeechToText
{
    public const string OpenAiBaseUrl = "https://api.openai.com/v1";
    public const string Unreachable = "The speech-to-text server could not be reached.";
    // the time limit is per request (Transcription:TimeoutSeconds), not on the client
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>With a server you run and no duration given, audio smaller than this is sent whole without probing its
    /// length (about 4 minutes at the Companion's 32 kbps).</summary>
    public const long SmallAudioBytes = 1024 * 1024;

    private readonly IConfiguration _cfg;
    private readonly ILogger _log;
    private readonly HttpClient _http;
    private readonly IAudioChunker _chunker;

    public SpeechToText(IConfiguration cfg, ILogger<SpeechToText> log) : this(cfg, log, null, null) { }

    /// <param name="handler">for tests: a stub HTTP handler instead of the network</param>
    /// <param name="chunker">for tests: how long audio is split (default ffmpeg)</param>
    public SpeechToText(IConfiguration cfg, ILogger log, HttpMessageHandler? handler, IAudioChunker? chunker)
    {
        _cfg = cfg; _log = log;
        _http = handler == null ? SharedHttp : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _chunker = chunker ?? new FfmpegAudioChunker(null, log);
    }

    private string? Setting(string key) => _cfg[key] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public string BaseUrl => (Setting("Transcription:BaseUrl") ?? OpenAiBaseUrl).TrimEnd('/');
    public bool UsesOpenAi => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && u.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase);
    public string Endpoint => BaseUrl + "/audio/transcriptions";
    public string RecordingModel => Setting("Transcription:Model") ?? Setting("Collab:TranscribeModel") ?? "whisper-1";
    public string QuestionModel => Setting("Transcription:QuestionModel")
        ?? (UsesOpenAi ? Setting("OpenAI:TranscribeModel") ?? "gpt-4o-mini-transcribe" : RecordingModel);
    public long MaxRequestBytes => long.TryParse(Setting("Transcription:MaxRequestBytes"), out var b) && b > 0 ? b : 25L * 1024 * 1024;
    public int ChunkSeconds => int.TryParse(Setting("Transcription:ChunkSeconds"), out var s) && s >= 30 ? s : 600;
    public int TimeoutSeconds => int.TryParse(Setting("Transcription:TimeoutSeconds"), out var t) && t >= 1 ? t : 600;
    /// <summary>A spoken question is short and someone is waiting for it: its own, shorter limit.</summary>
    public int QuestionTimeoutSeconds => int.TryParse(Setting("Transcription:QuestionTimeoutSeconds"), out var t) && t >= 1 ? t : 90;

    /// <summary>The bearer key for the configured server, or null (no Authorization header).</summary>
    public string? ApiKey => Setting("Transcription:ApiKey")
        ?? (UsesOpenAi ? Setting("OpenAI:ApiKey") ?? (Environment.GetEnvironmentVariable("OPENAI_API_KEY") is { Length: > 0 } e ? e : null) ?? Setting("OpenAi:Key") : null);

    /// <summary>OpenAI needs a key; a server you run may not.</summary>
    public bool IsReady => !UsesOpenAi || ApiKey != null;

    /// <summary>One request: the server's JSON answer. Throws <see cref="SpeechToTextException"/> on an error answer, when
    /// the server can't be reached, or when it takes longer than the limit (<see cref="TimeoutSeconds"/>, or
    /// <see cref="QuestionTimeoutSeconds"/> with <paramref name="question"/>).</summary>
    public async Task<JsonDocument> SendAsync(byte[] audio, string fileName, string mime, IEnumerable<KeyValuePair<string, string>> fields, CancellationToken ct, bool question = false)
    {
        var seconds = question ? QuestionTimeoutSeconds : TimeoutSeconds;
        var setting = question ? "Transcription:QuestionTimeoutSeconds" : "Transcription:TimeoutSeconds";
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(file, "file", fileName);
        foreach (var (k, v) in fields) form.Add(new StringContent(v), k);
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = form };
        if (ApiKey is { } key) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        HttpResponseMessage res;
        string body;
        try
        {
            res = await _http.SendAsync(req, limit.Token);
            body = await res.Content.ReadAsStringAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Speech-to-text: no answer from {Endpoint} within {Seconds}s", Endpoint, seconds);
            throw new SpeechToTextException(504, $"The speech-to-text server did not answer within {seconds} s ({setting}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // the detail (address, socket error) goes to the server log only; people see that the server was not reached
            _log.LogWarning(ex, "Speech-to-text: {Endpoint} could not be reached", Endpoint);
            throw new SpeechToTextException(503, Unreachable);
        }
        using var owned = res;
        if (!res.IsSuccessStatusCode)
        {
            _log.LogWarning("Speech-to-text failed: {Status} {Body}", (int)res.StatusCode, body.Length > 300 ? body[..300] : body);
            throw new SpeechToTextException((int)res.StatusCode);
        }
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { throw new SpeechToTextException((int)res.StatusCode); }
    }

    /// <summary>Whether a recording is split before it is sent: always when over <see cref="MaxRequestBytes"/>; with a server
    /// you run also when it is longer than <see cref="ChunkSeconds"/> (or, length unknown, not small).</summary>
    public bool ShouldSplit(long bytes, double durationSeconds)
    {
        if (bytes > MaxRequestBytes) return true;
        if (UsesOpenAi) return false;
        return durationSeconds > 0 ? durationSeconds > ChunkSeconds : bytes > SmallAudioBytes;
    }

    /// <summary>
    /// A recording's timestamped transcript. Audio that <see cref="ShouldSplit"/> is split into parts of at most
    /// <see cref="ChunkSeconds"/>, cut at quiet moments; each part is transcribed in order and its times are shifted by
    /// the part's start. A part that fails fails the whole transcript; a failed part is never skipped silently.
    /// </summary>
    public async Task<List<CollabSegment>> TranscribeRecordingAsync(byte[] audio, string prompt, string? language, double durationSeconds, CancellationToken ct)
    {
        var (ext, mime) = Sniff(audio);
        if (!ShouldSplit(audio.LongLength, durationSeconds))
            return await PartAsync(audio, ext, mime, 0, durationSeconds, prompt, language, ct);

        var chunks = await _chunker.SplitAsync(audio, ext, ChunkSeconds, ct);
        if (chunks.Count == 0) throw new SpeechToTextException(0, "The recording's audio could not be split for transcription.");
        _log.LogInformation("Speech-to-text: {Bytes} bytes split into {Count} parts of {Seconds}s", audio.LongLength, chunks.Count, ChunkSeconds);
        var all = new List<CollabSegment>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            if (c.Bytes.LongLength > MaxRequestBytes)
                throw new SpeechToTextException(0, $"Part {i + 1} of the audio is still over the request limit; lower Transcription:ChunkSeconds.");
            // the end of the previous part helps the model carry names and sentences across the cut
            var tail = all.Count == 0 ? "" : string.Join(" ", all.TakeLast(3).Select(x => x.Text));
            if (tail.Length > 300) tail = tail[^300..];
            var partPrompt = tail.Length == 0 ? prompt : $"{prompt} {tail}";
            try { all.AddRange(await PartAsync(c.Bytes, c.Ext, c.Mime, c.Start, c.End - c.Start, partPrompt, language, ct)); }
            catch (SpeechToTextException ex)
            {
                throw new SpeechToTextException(ex.Status, $"Part {i + 1} of {chunks.Count} could not be transcribed." + (ex.Status is 503 or 504 ? " " + ex.Message : ""));
            }
        }
        return all;
    }

    private async Task<List<CollabSegment>> PartAsync(byte[] audio, string ext, string mime, double offset, double length, string prompt, string? language, CancellationToken ct)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("model", RecordingModel),
            new("response_format", "verbose_json"),
            new("timestamp_granularities[]", "segment"),
            new("prompt", prompt),
        };
        if (language is { Length: 2 }) fields.Add(new("language", language));
        using var doc = await SendAsync(audio, "meeting." + ext, mime, fields, ct);
        return Segments(doc.RootElement, offset, length, _log);
    }

    /// <summary>Segments from a verbose_json answer, shifted by <paramref name="offset"/>; Whisper's guesses on silence dropped.</summary>
    public static List<CollabSegment> Segments(JsonElement root, double offset, double length, ILogger? log = null)
    {
        var list = new List<CollabSegment>();
        if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            foreach (var s in segs.EnumerateArray())
            {
                var text = s.TryGetProperty("text", out var tx) ? tx.GetString()?.Trim() ?? "" : "";
                // Whisper invents words on silence and noise ("Thanks for watching", other languages). Its own rule: a
                // segment is silence when it's likely not speech AND the words are an unsure guess (no_speech_prob alone
                // is high on clear synthetic or studio speech); very repetitive text is a looping hallucination
                var noSpeech = s.TryGetProperty("no_speech_prob", out var ns) && ns.ValueKind == JsonValueKind.Number ? ns.GetDouble() : 0;
                var logProb = s.TryGetProperty("avg_logprob", out var lp) && lp.ValueKind == JsonValueKind.Number ? lp.GetDouble() : 0;
                var ratio = s.TryGetProperty("compression_ratio", out var cr) && cr.ValueKind == JsonValueKind.Number ? cr.GetDouble() : 1;
                if ((noSpeech > 0.6 && logProb < -0.7) || logProb < -1.2 || ratio > 2.4)
                {
                    log?.LogInformation("Transcript: dropped as likely not speech ({NoSpeech:0.00}/{LogProb:0.00}): {Text}", noSpeech, logProb, text.Length > 80 ? text[..80] : text);
                    continue;
                }
                var start = s.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetDouble() : 0;
                var end = s.TryGetProperty("end", out var en) && en.ValueKind == JsonValueKind.Number ? en.GetDouble() : start;
                if (text.Length > 0) list.Add(new CollabSegment(Math.Round(offset + start, 1), Math.Round(offset + end, 1), text));
            }
        else if (root.TryGetProperty("text", out var t) && t.GetString() is { Length: > 0 } all)
            list.Add(new CollabSegment(Math.Round(offset, 1), Math.Round(offset + Math.Max(0, length), 1), all.Trim()));
        return list;
    }

    /// <summary>The audio's real format from its first bytes (uploads can be labelled wrongly).</summary>
    public static (string Ext, string Mime) Sniff(byte[] b)
    {
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return ("webm", "audio/webm");
        if (b.Length >= 12 && b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p') return ("m4a", "audio/mp4");
        if (b.Length >= 4 && b[0] == (byte)'O' && b[1] == (byte)'g' && b[2] == (byte)'g' && b[3] == (byte)'S') return ("ogg", "audio/ogg");
        if (b.Length >= 4 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F') return ("wav", "audio/wav");
        if (b.Length >= 4 && b[0] == (byte)'f' && b[1] == (byte)'L' && b[2] == (byte)'a' && b[3] == (byte)'C') return ("flac", "audio/flac");
        if (b.Length >= 3 && ((b[0] == (byte)'I' && b[1] == (byte)'D' && b[2] == (byte)'3') || (b[0] == 0xFF && (b[1] & 0xE0) == 0xE0))) return ("mp3", "audio/mpeg");
        return ("webm", "audio/webm");
    }
}

public sealed class SpeechToTextException : Exception
{
    public int Status { get; }
    public SpeechToTextException(int status, string? message = null) : base(message ?? "The speech-to-text service couldn't transcribe this audio.") { Status = status; }
}

/// <summary>A part of a long recording: its audio and where it sits in the original, in seconds.</summary>
public sealed record AudioChunk(double Start, double End, byte[] Bytes, string Ext, string Mime);

public interface IAudioChunker
{
    Task<IReadOnlyList<AudioChunk>> SplitAsync(byte[] audio, string ext, int chunkSeconds, CancellationToken ct);
}

/// <summary>
/// Splits audio with ffmpeg: re-encoded to 16 kHz mono Opus (about 11 MB an hour) and cut into parts of at most
/// <c>chunkSeconds</c>. Each cut is placed at the quietest moment in the last <see cref="SearchSeconds"/> before that
/// length (a pause between words or sentences), so speech is not cut in two. The parts' start and end times come from
/// ffmpeg's own segment list, so offsets are exact.
/// </summary>
public sealed class FfmpegAudioChunker : IAudioChunker
{
    private readonly string _ffmpeg;
    public FfmpegAudioChunker(string? ffmpeg = null) { _ffmpeg = ffmpeg ?? "ffmpeg"; }

    /// <summary>Loudness is measured in frames of this length.</summary>
    public const double FrameSeconds = 0.01;
    /// <summary>Width of the quiet moment looked for at a cut.</summary>
    public const double QuietSeconds = 0.4;
    /// <summary>How far before the longest part length a cut may move to find a quiet moment.</summary>
    public const double SearchSeconds = 30;
    private const int AnalysisRate = 8000;

    public async Task<IReadOnlyList<AudioChunk>> SplitAsync(byte[] audio, string ext, int chunkSeconds, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-stt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "in." + ext);
            await File.WriteAllBytesAsync(input, audio, ct);
            var energy = await FrameEnergyAsync(input, dir, ct);
            var cuts = ChooseCuts(energy, FrameSeconds, chunkSeconds, SearchSeconds, QuietSeconds);
            var args = new List<string> { "-nostdin", "-loglevel", "error", "-y", "-i", input, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "libopus", "-b:a", "24k", "-f", "segment" };
            // the segment muxer needs at least one cut; past the end it yields a single part
            args.AddRange(cuts.Count > 0
                ? new[] { "-segment_times", string.Join(",", cuts.Select(c => c.ToString("0.###", CultureInfo.InvariantCulture))) }
                : new[] { "-segment_time", "1000000" });
            args.AddRange(new[] { "-reset_timestamps", "1", "-segment_list", Path.Combine(dir, "parts.csv"), "-segment_list_type", "csv", Path.Combine(dir, "part%04d.ogg") });
            await RunAsync(args, dir, null, ct);
            var chunks = new List<AudioChunk>();
            foreach (var line in await File.ReadAllLinesAsync(Path.Combine(dir, "parts.csv"), ct))
            {
                var cols = line.Split(',');
                if (cols.Length < 3) continue;
                var file = Path.Combine(dir, Path.GetFileName(cols[0]));
                if (!File.Exists(file)) continue;
                chunks.Add(new AudioChunk(
                    double.Parse(cols[1], CultureInfo.InvariantCulture), double.Parse(cols[2], CultureInfo.InvariantCulture),
                    await File.ReadAllBytesAsync(file, ct), "ogg", "audio/ogg"));
            }
            return chunks.OrderBy(c => c.Start).ToList();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp files: best effort */ }
        }
    }

    /// <summary>Mean square loudness of each <see cref="FrameSeconds"/> frame of the audio (decoded by ffmpeg to 8 kHz mono).</summary>
    private async Task<double[]> FrameEnergyAsync(string input, string dir, CancellationToken ct)
    {
        var perFrame = (int)Math.Round(AnalysisRate * FrameSeconds);
        var frames = new List<double>();
        double sum = 0; var n = 0; var odd = -1;
        await RunAsync(new[] { "-nostdin", "-loglevel", "error", "-i", input, "-vn", "-ac", "1", "-ar", AnalysisRate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "-" }, dir,
            async stdout =>
            {
                var buf = new byte[64 * 1024];
                int read;
                while ((read = await stdout.ReadAsync(buf, ct)) > 0)
                    for (var i = 0; i < read; i++)
                    {
                        if (odd < 0) { odd = buf[i]; continue; }
                        double v = (short)(odd | (buf[i] << 8));
                        odd = -1;
                        sum += v * v;
                        if (++n == perFrame) { frames.Add(sum / n); sum = 0; n = 0; }
                    }
            }, ct);
        if (n > 0) frames.Add(sum / n);
        return frames.ToArray();
    }

    /// <summary>
    /// Where to cut audio whose loudness per frame is <paramref name="energy"/>: every part is at most
    /// <paramref name="chunkSeconds"/> long, and each cut is the middle of the quietest <paramref name="quietSeconds"/> in
    /// the last <paramref name="searchSeconds"/> before that limit (the latest one when several are equally quiet).
    /// Returns the cut times in seconds; none when the audio fits in one part.
    /// </summary>
    public static List<double> ChooseCuts(IReadOnlyList<double> energy, double frameSeconds, double chunkSeconds, double searchSeconds, double quietSeconds)
    {
        var cuts = new List<double>();
        var total = energy.Count;
        var maxFrames = Math.Max(1, (int)Math.Floor(chunkSeconds / frameSeconds));
        var searchFrames = Math.Max(1, Math.Min((int)Math.Round(searchSeconds / frameSeconds), maxFrames / 2));
        var width = Math.Max(1, (int)Math.Round(quietSeconds / frameSeconds));
        // prefix sums: the loudness of any window in O(1)
        var prefix = new double[total + 1];
        for (var i = 0; i < total; i++) prefix[i + 1] = prefix[i] + energy[i];
        var start = 0;
        while (total - start > maxFrames)
        {
            var limit = start + maxFrames;                       // the latest frame a cut may sit at
            var from = Math.Max(start + width, limit - searchFrames);
            int best = limit; var bestSum = double.MaxValue;
            for (var c = limit; c >= from; c--)                  // c = cut frame, window centred on it
            {
                var lo = Math.Max(0, c - width / 2);
                var hi = Math.Min(total, lo + width);
                var s = prefix[hi] - prefix[lo];
                if (s < bestSum) { bestSum = s; best = c; }
            }
            cuts.Add(Math.Round(best * frameSeconds, 3));
            start = best;
        }
        return cuts;
    }

    private readonly ILogger? _log;
    public FfmpegAudioChunker(string? ffmpeg, ILogger? log) : this(ffmpeg) { _log = log; }

    private async Task RunAsync(IEnumerable<string> args, string dir, Func<Stream, Task>? readStdout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = dir };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new SpeechToTextException(0, "Long recordings need ffmpeg on the server to be split for transcription.");
        }
        using (p)
        {
            var err = p.StandardError.ReadToEndAsync(ct);
            if (readStdout != null) await readStdout(p.StandardOutput.BaseStream);
            else await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
            {
                // ffmpeg's own output (temporary paths) goes to the server log only
                var msg = await err;
                _log?.LogWarning("ffmpeg exited with {Code}: {Error}", p.ExitCode, msg.Length > 500 ? msg[..500] : msg);
                throw new SpeechToTextException(0, "The recording's audio could not be split for transcription.");
            }
        }
    }
}
