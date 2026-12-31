using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ValuePulse.Backend.API.Services.Auth;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.Repository;

namespace ValuePulse.Backend.API.Controllers;

/// <summary>
/// Spoken questions for PulseIQ: a recorded clip becomes text (the configured speech-to-text server, OpenAI by default). The company's data product
/// names are passed as a hint so names like "Airline 360" come out right. Browsers without recording support fall back
/// to their own speech recognition in the client.
/// </summary>
[ApiController]
[Route("ai")]
public class AiAudioController : ControllerBase
{
    private const long MaxBytes = 25L * 1024 * 1024;

    private readonly IConfiguration _config;
    private readonly AppDbContext _db;
    private readonly ICurrentUserContext _user;
    private readonly ILogger<AiAudioController> _log;

    private readonly ValuePulse.Backend.API.Services.Auth.AgentAiGate? _gate;
    private readonly SpeechToText? _stt;

    public AiAudioController(IConfiguration config, AppDbContext db, ICurrentUserContext user, ILogger<AiAudioController> log,
        ValuePulse.Backend.API.Services.Auth.AgentAiGate? gate = null, SpeechToText? stt = null)
    {
        _config = config; _db = db; _user = user; _log = log; _gate = gate; _stt = stt;
    }

    [HttpPost("transcribe")]
    [RequestSizeLimit(MaxBytes)]
    public async Task<IActionResult> Transcribe([FromForm] IFormFile? audio, [FromForm] string? language, CancellationToken ct)
    {
        // a paid AI call: an agent at its daily budget is refused before anything is read or sent
        if (_gate != null) await _gate.CheckAsync(_user.UserId);
        if (audio == null || audio.Length == 0) return BadRequest(new { message = "No audio was recorded." });
        if (audio.Length > MaxBytes) return BadRequest(new { message = "The recording is too long (25 MB at most)." });
        var stt = _stt ?? new SpeechToText(_config, _log, null, null);
        if (!stt.IsReady)
            return StatusCode(503, new { message = "Voice questions need an OpenAI key or a transcription server on the server.", fallback = true });

        var names = await _db.Products.AsNoTracking().Where(p => p.CompanyId == _user.CompanyId)
            .OrderByDescending(p => p.Kit == "360").Select(p => p.Name).Take(40).ToListAsync(ct);
        var hint = "A business user asks a data analyst a question" + (names.Count > 0 ? $" about: {string.Join(", ", names)}." : ".");

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            await audio.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
        }
        var mime = string.IsNullOrWhiteSpace(audio.ContentType) ? "audio/webm" : audio.ContentType.Split(';')[0];
        var ext = audio.ContentType?.Contains("mp4") == true ? "mp4" : audio.ContentType?.Contains("ogg") == true ? "ogg" : audio.ContentType?.Contains("wav") == true ? "wav" : "webm";
        var fields = new List<KeyValuePair<string, string>> { new("model", stt.QuestionModel), new("prompt", hint) };
        if (!string.IsNullOrWhiteSpace(language) && language.Length <= 5) fields.Add(new("language", language.Split('-')[0]));
        try
        {
            var started = DateTime.UtcNow;
            using var doc = await stt.SendAsync(bytes, $"question.{ext}", mime, fields, ct, question: true);
            var text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString()?.Trim() : null;
            return Ok(new { text = text ?? "", ms = (int)(DateTime.UtcNow - started).TotalMilliseconds });
        }
        catch (SpeechToTextException ex)
        {
            return StatusCode(502, new { message = ex.Status == 503 ? "The voice service could not be reached." : "The voice service could not transcribe this clip.", fallback = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Transcription failed");
            return StatusCode(502, new { message = "The voice service could not be reached.", fallback = true });
        }
    }
}
