using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ValuePulse.Backend.Connectors.AI;
using ValuePulse.Backend.Models.DB;

namespace ValuePulse.Backend.API.Services.Collab;

/// <summary>One email the person may use as a source: from their own mailbox only.</summary>
public sealed record CollabAskMail(string MessageId, string From, string To, DateTime Date, string Subject, string Text);

/// <summary>Where Ask finds email: the asking person's own mailbox, never anyone else's.</summary>
public interface ICollabAskMail
{
    Task<IReadOnlyList<CollabAskMail>> FindAsync(long companyId, long userId, IReadOnlyList<string> terms, int max, CancellationToken ct);
}

/// <summary>The person's own CollabIQ mailbox (inbox and sent).</summary>
public sealed class CollabMailboxAskMail(CollabMailService mail) : ICollabAskMail
{
    public async Task<IReadOnlyList<CollabAskMail>> FindAsync(long companyId, long userId, IReadOnlyList<string> terms, int max, CancellationToken ct) =>
        await mail.AskMailAsync(companyId, userId, terms, max, ct);
}

/// <summary>The model that writes and checks answers (the "collab-ask" AI component; a company can point it at its own server).</summary>
public interface ICollabAskModel
{
    Task<string> CompleteAsync(long companyId, long userId, string prompt, int maxTokens, CancellationToken ct);
}

public sealed class CollabAskModel(OpenAIService ai) : ICollabAskModel
{
    public Task<string> CompleteAsync(long companyId, long userId, string prompt, int maxTokens, CancellationToken ct) =>
        ai.GetChatCompletionAsync(prompt, new AiModelRequestContext
        {
            CompanyId = companyId, UserId = userId, ComponentId = "collab-ask", ComponentName = "CollabIQ Ask Meetings and Mail", TierKey = "tier2", MaxTokens = maxTokens,
        }, ct);
}

public sealed class CollabCitedAskInput
{
    public string Question { get; set; } = "";
    /// <summary>Recordings to ask about (each must be shared with the person); empty = the recent ones they can see.</summary>
    public List<Guid>? RecordingIds { get; set; }
}

/// <summary>A piece of source the answer may cite: part of a recording's transcript, or one email.</summary>
public sealed class CollabAskPassage
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "recording";
    public Guid? RecordingId { get; init; }
    public string? RecordingTitle { get; init; }
    public List<CollabSegment> Segments { get; init; } = new();
    public string? MessageId { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public DateTime? Date { get; init; }
    public string? Subject { get; init; }
    public string Text { get; init; } = "";
    public double Start => Segments.Count == 0 ? 0 : Segments[0].Start;
    public double End => Segments.Count == 0 ? 0 : Segments[^1].End;
    /// <summary>The words the checks may match besides the quote: who wrote the email, to whom, when, its subject.</summary>
    public string Header => Kind == "email" ? $"{From} {To} {Date:d MMMM yyyy} {Subject}" : RecordingTitle ?? "";
}

/// <summary>A cited source: a recording moment (start–end seconds) or an email (message id), with the exact words.</summary>
public sealed class CollabAskCitation
{
    public string Kind { get; set; } = "recording";
    public Guid? RecordingId { get; set; }
    public string? RecordingTitle { get; set; }
    public double? Start { get; set; }
    public double? End { get; set; }
    public string? MessageId { get; set; }
    public string? Subject { get; set; }
    public string? From { get; set; }
    public string Quote { get; set; } = "";
}

/// <summary>A claim as the model proposed it: text, and the passage ids and words it says support it.</summary>
public sealed record CollabAskDraftCite(string Id, string Quote);
public sealed record CollabAskDraftClaim(string Text, IReadOnlyList<CollabAskDraftCite> Cites);

public sealed class CollabAskClaim
{
    public string Text { get; set; } = "";
    /// <summary>supported (every cited word found and the claim checked against it), unsupported (shown marked as such),
    /// gap (the answer says the sources don't cover this part)</summary>
    public string Status { get; set; } = "unsupported";
    /// <summary>For a supported claim: whether it answers the question (or a part of it), or is only related.</summary>
    public bool? Answers { get; set; }
    public string? Reason { get; set; }
    public List<CollabAskCitation> Citations { get; set; } = new();
}

public sealed class CollabAskAnswer
{
    public string Question { get; set; } = "";
    /// <summary>The answer as shown: supported claims with [n] markers, then anything not supported, marked.</summary>
    public string Text { get; set; } = "";
    public bool Answered { get; set; }
    public List<CollabAskClaim> Claims { get; set; } = new();
    public int RecordingsUsed { get; set; }
    public int EmailsUsed { get; set; }
}

/// <summary>
/// Ask across meetings and mail: one answer from the person's recordings (only those shared with them, skipped ranges
/// removed) and their own emails. Every claim must cite a recording moment or an email with words that are really
/// there; claims whose dates, owners, numbers or names are not in the cited words, or that the cited words do not
/// state, are marked "not supported by your sources" instead of being presented as fact.
/// </summary>
public sealed class CollabCitedAskService
{
    private readonly CollabRecordingService _recordings;
    private readonly ICollabAskMail _mail;
    private readonly ICollabAskModel _model;
    private readonly ILogger _log;
    public const int MaxRecordingPassages = 8, MaxEmails = 5, WindowWords = 90;
    public const string Unsupported = "[Not supported by your sources]";

    public CollabCitedAskService(CollabRecordingService recordings, ICollabAskMail mail, ICollabAskModel model, ILogger<CollabCitedAskService> log)
    { _recordings = recordings; _mail = mail; _model = model; _log = log; }

    public async Task<CollabAskAnswer> AskAsync(long companyId, long userId, CollabCitedAskInput input, CancellationToken ct)
    {
        var question = (input.Question ?? "").Trim();
        if (question.Length == 0) throw new CollabException(400, "Ask a question.");
        if (question.Length > 1000) throw new CollabException(400, "Keep the question under 1,000 characters.");
        var terms = Terms(question);
        // permissions first: only recordings shared with this person (named ones are checked like opening them) and
        // their own mailbox; nothing else is ever read, so nothing else can be quoted
        var recs = await _recordings.AskableAsync(companyId, userId, input.RecordingIds, 5, ct);
        var mails = await _mail.FindAsync(companyId, userId, terms, MaxEmails * 3, ct);
        var passages = Rank(Windows(recs), terms).Take(MaxRecordingPassages).ToList();
        var emailPassages = Rank(mails.Select(m => new CollabAskPassage
        {
            Kind = "email", MessageId = m.MessageId, From = m.From, To = m.To, Date = m.Date, Subject = m.Subject, Text = CollabAi.Clip(m.Text.Trim(), 2500),
        }), terms).Take(MaxEmails).ToList();
        var numbered = passages.Select((p, i) => With(p, $"R{i + 1}")).Concat(emailPassages.Select((p, i) => With(p, $"E{i + 1}"))).ToList();
        var answer = new CollabAskAnswer { Question = question };
        if (numbered.Count == 0) return Finish(answer, new List<CollabAskClaim>(), recs.Count, 0);

        var raw = await _model.CompleteAsync(companyId, userId, Prompt(question, numbered), 1200, ct);
        var drafts = ParseDrafts(raw);
        var claims = await VerifyAsync(companyId, userId, drafts, numbered, ct, question);
        return Finish(answer, claims, numbered.Count(p => p.Kind == "recording") == 0 ? 0 : recs.Count, emailPassages.Count);
    }

    private static CollabAskAnswer Finish(CollabAskAnswer a, List<CollabAskClaim> claims, int recordings, int emails)
    {
        a.Claims = claims; a.RecordingsUsed = recordings; a.EmailsUsed = emails;
        // answered only when a supported claim answers the question; true but merely related claims are shown as such
        a.Answered = claims.Any(c => c.Status == "supported" && c.Answers != false);
        var sb = new StringBuilder();
        var n = 0;
        if (!a.Answered) sb.Append("Your meetings and mail don't answer this.\n");
        if (!a.Answered && claims.Any(c => c.Status == "supported")) sb.Append("Related, from your sources:\n");
        foreach (var c in claims.Where(c => c.Status == "supported"))
            sb.Append(c.Text.TrimEnd()).Append(' ').Append(string.Join("", c.Citations.Select(_ => $"[{++n}]"))).Append('\n');
        foreach (var c in claims.Where(c => c.Status != "supported"))
            sb.Append(Unsupported).Append(' ').Append(c.Text.Trim()).Append('\n');
        a.Text = sb.ToString().Trim();
        return a;
    }

    private static CollabAskPassage With(CollabAskPassage p, string id) => new()
    {
        Id = id, Kind = p.Kind, RecordingId = p.RecordingId, RecordingTitle = p.RecordingTitle, Segments = p.Segments,
        MessageId = p.MessageId, From = p.From, To = p.To, Date = p.Date, Subject = p.Subject, Text = p.Text,
    };

    // ---- sources ----

    /// <summary>Each transcript in windows of about <see cref="WindowWords"/> words, along segment edges.</summary>
    public static List<CollabAskPassage> Windows(IEnumerable<(CollabRecordingDb Recording, List<CollabSegment> Segments)> recs)
    {
        var list = new List<CollabAskPassage>();
        foreach (var (r, segs) in recs)
        {
            var cur = new List<CollabSegment>();
            var words = 0;
            void Flush()
            {
                if (cur.Count == 0) return;
                list.Add(new CollabAskPassage { Kind = "recording", RecordingId = r.Id, RecordingTitle = r.Title, Segments = cur.ToList(), Text = string.Join(" ", cur.Select(s => s.Text.Trim())) });
                cur.Clear(); words = 0;
            }
            foreach (var s in segs)
            {
                if (cur.Count > 0 && s.Start - cur[^1].End > 20) Flush(); // a pause or a skipped range starts a new part
                cur.Add(s);
                words += s.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                if (words >= WindowWords) Flush();
            }
            Flush();
        }
        return list;
    }

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","the","and","or","but","if","of","to","in","on","at","by","for","from","with","about","as","into","than","then","so","is","are","was","were","be","been",
        "being","do","does","did","what","which","who","whom","whose","when","where","why","how","this","that","these","those","it","its","we","our","us","you","your",
        "they","their","them","he","she","his","her","i","me","my","there","here","any","all","both","each","say","said","says","tell","told","give","gave","given","get",
        "got","per","according","meeting","email","emails","mail","recording","recordings","sources","source","will","would","should","can","could","may","might","also",
        "not","no","yes","new","one","much","many","more","most","did","has","have","had",
    };

    /// <summary>The question's searchable words (no small words), lower case.</summary>
    public static List<string> Terms(string question) =>
        Regex.Matches(question.ToLowerInvariant(), @"[\p{L}\p{N}][\p{L}\p{N}'\-]*").Select(m => m.Value.Trim('\'', '-'))
            .Where(w => w.Length > 1 && !Stop.Contains(w)).Distinct().ToList();

    /// <summary>Most relevant first: rarer question words count more (a word in every window says little).</summary>
    public static IEnumerable<CollabAskPassage> Rank(IEnumerable<CollabAskPassage> passages, IReadOnlyList<string> terms)
    {
        var all = passages.ToList();
        if (all.Count == 0 || terms.Count == 0) return all;
        var bags = all.Select(p => Tokens(p.Header + " " + p.Text).Select(t => t.Norm).ToHashSet()).ToList();
        var idf = terms.ToDictionary(t => t, t => Math.Log(1 + all.Count / (1.0 + bags.Count(b => b.Contains(t)))));
        return all.Select((p, i) => (p, score: terms.Where(t => bags[i].Contains(t)).Sum(t => idf[t]), i))
            .Where(x => x.score > 0).OrderByDescending(x => x.score).ThenBy(x => x.i).Select(x => x.p);
    }

    private static string Clock(double s)
    {
        var t = (int)Math.Floor(s);
        return t >= 3600 ? $"{t / 3600}:{t % 3600 / 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    }

    public static string Prompt(string question, IReadOnlyList<CollabAskPassage> passages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You answer a question using ONLY the numbered sources below: parts of meeting recordings (R…) and emails (E…).");
        sb.AppendLine("Rules:");
        sb.AppendLine("- Break the answer into short claims, one fact each.");
        sb.AppendLine("- Every claim cites at least one source id with a quote copied word for word from that source (5 to 30 words, no changes).");
        sb.AppendLine("- When the question asks about the meeting and an email, answer each part from its own source and cite both.");
        sb.AppendLine("- Never add a date, owner, number or name that is not in your quote. Do not guess.");
        sb.AppendLine("- Only claims that answer the question. If part of the question is not answered by the sources, add a claim with no cites saying what is missing, e.g. \"The sources don't say when the order ships.\"");
        sb.AppendLine("- If nothing in the sources answers the question, return {\"claims\": [], \"answerable\": false}.");
        sb.AppendLine("Return one JSON object only, no prose: {\"claims\": [{\"text\": \"…\", \"cites\": [{\"id\": \"R1\", \"quote\": \"…\"}]}], \"answerable\": true}");
        sb.AppendLine("\nSources:");
        foreach (var p in passages)
        {
            if (p.Kind == "recording") sb.AppendLine($"\n[{p.Id}] Meeting recording \"{p.RecordingTitle}\", {Clock(p.Start)}–{Clock(p.End)}:\n{p.Text}");
            else sb.AppendLine($"\n[{p.Id}] Email. From: {p.From}. To: {p.To}. Date: {p.Date:ddd d MMM yyyy}. Subject: {p.Subject}\n{p.Text}");
        }
        sb.AppendLine($"\nQuestion: {question}");
        return sb.ToString();
    }

    public static List<CollabAskDraftClaim> ParseDrafts(string raw)
    {
        var text = Regex.Replace((raw ?? "").Trim(), @"^```\w*\s*|\s*```$", "");
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        var list = new List<CollabAskDraftClaim>();
        if (start < 0 || end <= start) return list;
        try
        {
            using var doc = JsonDocument.Parse(Regex.Replace(text[start..(end + 1)], @",\s*([}\]])", "$1"));
            if (!doc.RootElement.TryGetProperty("claims", out var claims) || claims.ValueKind != JsonValueKind.Array) return list;
            foreach (var c in claims.EnumerateArray())
            {
                var t = c.TryGetProperty("text", out var tt) && tt.ValueKind == JsonValueKind.String ? tt.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(t)) continue;
                var cites = new List<CollabAskDraftCite>();
                if (c.TryGetProperty("cites", out var cs) && cs.ValueKind == JsonValueKind.Array)
                    foreach (var x in cs.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.Object)
                            cites.Add(new CollabAskDraftCite(x.TryGetProperty("id", out var id) ? id.ToString() : "", x.TryGetProperty("quote", out var q) ? q.ToString() : ""));
                list.Add(new CollabAskDraftClaim(t.Trim(), cites));
            }
        }
        catch (JsonException) { /* no usable claims: the answer says the sources don't answer it */ }
        return list;
    }

    // ---- checks ----

    private static readonly Regex GapText = new(@"\b(sources?|meeting|recording|emails?|mail)\b.{0,40}\b(don't|do not|does not|doesn't|did not|didn't)\b.{0,20}\b(say|mention|state|cover|include|specify)|\bnot (mentioned|stated|specified|covered)\b|\bno information\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// Every claim is checked against the sources the person may see: each cited id must exist, its words must be in that
    /// source (small differences are corrected to the source's own words), every date, number, month, weekday and name in
    /// the claim must be in the cited words, and the model must confirm the cited words state the claim. Anything else is
    /// marked unsupported; a claim that only says the sources don't cover something is kept as a gap.
    /// </summary>
    public async Task<List<CollabAskClaim>> VerifyAsync(long companyId, long userId, IReadOnlyList<CollabAskDraftClaim> drafts, IReadOnlyList<CollabAskPassage> passages, CancellationToken ct, string? question = null)
    {
        var byId = passages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<CollabAskClaim>();
        foreach (var d in drafts)
        {
            var claim = new CollabAskClaim { Text = d.Text };
            result.Add(claim);
            var reasons = new List<string>();
            var found = new List<(CollabAskPassage P, CollabAskCitation C)>();
            foreach (var c in d.Cites)
            {
                if (!byId.TryGetValue((c.Id ?? "").Trim().Trim('[', ']'), out var p)) { reasons.Add($"cites {c.Id}, which is not one of the sources"); continue; }
                var cite = Resolve(p, c.Quote);
                if (cite == null)
                {
                    // the words may be in another of the sources (a model can mix up ids): cite where they really are
                    var elsewhere = passages.Where(x => x != p).Select(x => (x, c: Resolve(x, c.Quote))).FirstOrDefault(x => x.c != null);
                    if (elsewhere.c == null) { reasons.Add($"the quoted words are not in {p.Id}"); continue; }
                    (p, cite) = (elsewhere.x, elsewhere.c);
                }
                if (found.All(f => f.C.Quote != cite.Quote || f.P.Id != p.Id)) found.Add((p, cite));
            }
            if (found.Count == 0)
            {
                if (d.Cites.Count == 0 && GapText.IsMatch(d.Text) && !Material(d.Text).Any(m => char.IsDigit(m[0]) || Calendar.Contains(m))) { claim.Status = "gap"; claim.Reason = "says the sources don't cover this"; continue; }
                claim.Status = "unsupported";
                claim.Reason = reasons.Count == 0 ? "no source cited" : string.Join("; ", reasons);
                continue;
            }
            var support = string.Join(" ", found.Select(f => f.C.Quote + " " + f.P.Header));
            var missing = Material(d.Text).Where(m => !Contains(support, m)).ToList();
            if (missing.Count > 0)
            {
                claim.Status = "unsupported";
                claim.Reason = "not in the cited words: " + string.Join(", ", missing);
                continue;
            }
            if (!await StatedAsync(companyId, userId, d.Text, found, ct))
            {
                claim.Status = "unsupported";
                claim.Reason = "the cited words don't state this";
                continue;
            }
            claim.Status = "supported";
            claim.Citations = found.Select(f => f.C).ToList();
            if (question != null) claim.Answers = await AnswersAsync(companyId, userId, question, d.Text, ct);
        }
        return result;
    }

    /// <summary>Does the claim answer the question or one of its parts? Asked for the whole question, then for each part
    /// ("…, and when…", "… and at what cost"), because a small model judges one part at a time more reliably.</summary>
    private async Task<bool> AnswersAsync(long companyId, long userId, string question, string claim, CancellationToken ct)
    {
        foreach (var q in Parts(question))
        {
            var prompt = $"Question: {q}\nStatement: {claim}\n\nDoes the statement answer the question, fully or in part? Answer yes or no.";
            try { if (Regex.IsMatch((await _model.CompleteAsync(companyId, userId, prompt, 5, ct)).Trim().ToLowerInvariant(), @"^\W*yes\b")) return true; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Ask relevance check failed ({Message})", ex.Message); return true; }
        }
        return false;
    }

    private static readonly Regex PartBreak = new(@"\?\s*|;\s*|,\s*and\s+|,\s+(?=(?:what|when|who|whom|which|why|how|where|by when|at what)\b)|\s+and\s+(?=(?:what|when|who|whom|which|why|how|where|by when|at what|is|are|does|did|has|have)\b)", RegexOptions.IgnoreCase);

    /// <summary>The question, then its parts (split at "?", ";", ", and" and "and when/what/who…").</summary>
    public static List<string> Parts(string question)
    {
        var list = new List<string> { question.Trim() };
        foreach (var p in PartBreak.Split(question).Select(x => x.Trim()).Where(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2))
            if (!list.Contains(p) && p != question.Trim().TrimEnd('?')) list.Add(p);
        return list;
    }

    private async Task<bool> StatedAsync(long companyId, long userId, string claim, List<(CollabAskPassage P, CollabAskCitation C)> found, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Source text:");
        foreach (var (p, c) in found)
            sb.AppendLine(p.Kind == "email" ? $"- Email from {p.From} to {p.To}, {p.Date:d MMM yyyy}, subject \"{p.Subject}\": \"{c.Quote}\"" : $"- Said in the meeting: \"{c.Quote}\"");
        sb.AppendLine($"\nClaim: {claim}");
        sb.AppendLine("\nDoes the source text state everything in the claim (every fact, date, number and person, with the same meaning)? Answer with one word: yes or no.");
        try
        {
            var a = (await _model.CompleteAsync(companyId, userId, sb.ToString(), 5, ct)).Trim().ToLowerInvariant();
            return Regex.IsMatch(a, @"^\W*yes\b");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Ask support check failed ({Message}); the claim is shown as unsupported", ex.Message);
            return false;
        }
    }

    /// <summary>The cited words as they are in the source, with where they are (the recording moment covering them).</summary>
    public static CollabAskCitation? Resolve(CollabAskPassage p, string? quote)
    {
        var q = Tokens(quote ?? "");
        if (q.Count < 3) return null;
        var src = Tokens(p.Text);
        var span = Find(src, q);
        if (span == null) return null;
        var (i, j) = span.Value;
        var words = p.Text[src[i].Start..src[j].End];
        var cite = new CollabAskCitation { Kind = p.Kind, Quote = words };
        if (p.Kind == "email") { cite.MessageId = p.MessageId; cite.Subject = p.Subject; cite.From = p.From; return cite; }
        // the transcript segments the words fall in (the passage text is its segments joined by single spaces)
        double? start = null, end = null;
        var at = 0;
        foreach (var s in p.Segments)
        {
            var t = s.Text.Trim();
            var from = at; var to = at + t.Length;
            if (to > src[i].Start && from < src[j].End) { start ??= s.Start; end = s.End; }
            at = to + 1;
        }
        cite.RecordingId = p.RecordingId; cite.RecordingTitle = p.RecordingTitle; cite.Start = start; cite.End = end;
        return cite;
    }

    /// <summary>The source's own run of words matching the quote: exactly, or with at least 85% of the quote's words in order
    /// (a model may fix a transcript's spelling); the shown quote is then the source's words, not the model's.</summary>
    private static (int, int)? Find(List<Tok> src, List<Tok> q)
    {
        for (var i = 0; i + q.Count <= src.Count; i++)
        {
            var ok = true;
            for (var k = 0; k < q.Count && ok; k++) ok = src[i + k].Norm == q[k].Norm;
            if (ok) return (i, i + q.Count - 1);
        }
        (int, int)? best = null; var bestScore = 0.0;
        for (var i = 0; i < src.Count; i++)
            for (var len = Math.Max(1, q.Count - 2); len <= q.Count + 2 && i + len <= src.Count; len++)
            {
                var l = Lcs(src, i, len, q);
                var score = l / (double)Math.Max(q.Count, len);
                if (score > bestScore) { bestScore = score; best = (i, i + len - 1); }
            }
        return bestScore >= 0.85 ? best : null;
    }

    private static int Lcs(List<Tok> a, int off, int len, List<Tok> b)
    {
        var dp = new int[len + 1, b.Count + 1];
        for (var x = 1; x <= len; x++)
            for (var y = 1; y <= b.Count; y++)
                dp[x, y] = a[off + x - 1].Norm == b[y - 1].Norm ? dp[x - 1, y - 1] + 1 : Math.Max(dp[x - 1, y], dp[x, y - 1]);
        return dp[len, b.Count];
    }

    public readonly record struct Tok(string Norm, int Start, int End);

    /// <summary>Words, lower case, without punctuation; numbers without thousands commas or currency. A spelled-out number
    /// is one number, however many words it takes ("twenty five" and "twenty-five" are 25, "three hundred" is 300, "two
    /// thousand five hundred" is 2500), and thousand, million and billion (also k, m, bn right after a figure) multiply the
    /// number before them ("2.4 million" is 2400000), so a figure is only matched by the same figure.</summary>
    public static List<Tok> Tokens(string text)
    {
        text ??= "";
        var raw = new List<Tok>();
        foreach (Match m in Regex.Matches(text, @"\d[\d,]*(?:\.\d+)?|[\p{L}][\p{L}\p{N}'’]*"))
        {
            var w = m.Value.ToLowerInvariant().Replace("’", "'");
            if (char.IsDigit(w[0])) w = w.Replace(",", "");
            else
            {
                if (w.EndsWith("'s")) w = w[..^2];
                w = w.Trim('\'');
            }
            if (w.Length > 0) raw.Add(new Tok(w, m.Index, m.Index + m.Length));
        }
        var list = new List<Tok>();
        for (var i = 0; i < raw.Count;)
        {
            decimal value; int used;
            try { (value, used) = ReadNumber(text, raw, i); }
            catch (OverflowException) { (value, used) = (0, 0); }
            if (used == 0) { list.Add(raw[i]); i++; continue; }
            list.Add(new Tok(value.ToString("0.############", CultureInfo.InvariantCulture), raw[i].Start, raw[i + used - 1].End));
            i += used;
        }
        return list;
    }

    private static readonly Dictionary<string, int> Units = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
    };
    private static readonly Dictionary<string, int> Teens = new()
    {
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17,
        ["eighteen"] = 18, ["nineteen"] = 19,
    };
    private static readonly Dictionary<string, int> Tens = new()
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
    };
    private static readonly Dictionary<string, decimal> Scales = new()
    {
        ["thousand"] = 1_000m, ["million"] = 1_000_000m, ["billion"] = 1_000_000_000m,
    };
    /// <summary>Short scale letters written right after a figure ("5k", "2.4m", "3bn").</summary>
    private static readonly Dictionary<string, decimal> ScaleSuffixes = new()
    {
        ["k"] = 1_000m, ["m"] = 1_000_000m, ["mn"] = 1_000_000m, ["bn"] = 1_000_000_000m,
    };

    /// <summary>Only spaces or one hyphen between two words of a number ("twenty-five"); a comma or other mark ends it.</summary>
    private static bool Joined(string text, Tok a, Tok b)
    {
        var gap = text[a.End..b.Start];
        return gap.Length > 0 && gap.Trim().Length == 0 || gap.Trim() == "-";
    }

    /// <summary>The number starting at token <paramref name="i"/>, read across words that make one number, and how many
    /// tokens it takes (0 when the token does not start a number).</summary>
    private static (decimal Value, int Used) ReadNumber(string text, List<Tok> t, int i)
    {
        var first = t[i].Norm;
        var k = i;
        decimal total = 0, group;
        decimal lastScale = decimal.MaxValue;
        string last; // unit | teen | ten | hundred | scale | figure
        if (char.IsDigit(first[0]))
        {
            if (!decimal.TryParse(first, NumberStyles.Number, CultureInfo.InvariantCulture, out group)) return (0, 0);
            last = "figure";
            k++;
            if (k < t.Count && t[k].Start == t[k - 1].End && ScaleSuffixes.TryGetValue(t[k].Norm, out var suffix))
                return (group * suffix, 2);
        }
        else if (Units.TryGetValue(first, out var u)) { group = u; last = "unit"; k++; }
        else if (Teens.TryGetValue(first, out var te)) { group = te; last = "teen"; k++; }
        else if (Tens.TryGetValue(first, out var tn)) { group = tn; last = "ten"; k++; }
        else if (first == "hundred") { group = 100; last = "hundred"; k++; }
        else if (Scales.TryGetValue(first, out var sc)) { total = sc; group = 0; lastScale = sc; last = "scale"; k++; }
        else return (0, 0);

        while (k < t.Count && Joined(text, t[k - 1], t[k]))
        {
            var w = t[k].Norm;
            var step = 1;
            // "three hundred and five", "two thousand and ten"
            if (w == "and" && last is "hundred" or "scale" && k + 1 < t.Count && Joined(text, t[k], t[k + 1])
                && (Units.ContainsKey(t[k + 1].Norm) || Teens.ContainsKey(t[k + 1].Norm) || Tens.ContainsKey(t[k + 1].Norm)))
            { w = t[k + 1].Norm; step = 2; }
            if (Units.TryGetValue(w, out var uu) && last is "ten" or "hundred" or "scale")
            { group += uu; last = "unit"; }
            else if (Teens.TryGetValue(w, out var tt) && last is "hundred" or "scale") { group += tt; last = "teen"; }
            else if (Tens.TryGetValue(w, out var nn) && last is "hundred" or "scale") { group += nn; last = "ten"; }
            else if (w == "hundred" && step == 1 && last is "unit" or "teen" or "figure" && group > 0 && group < 100) { group *= 100; last = "hundred"; }
            else if (step == 1 && Scales.TryGetValue(w, out var s2) && s2 < lastScale && last is not "scale")
            { total += (group == 0 ? 1 : group) * s2; group = 0; lastScale = s2; last = "scale"; }
            else break;
            k += step;
        }
        return (total + group, k - i);
    }

    private static readonly Dictionary<string, string> Months = new()
    {
        ["jan"] = "january", ["feb"] = "february", ["mar"] = "march", ["apr"] = "april", ["jun"] = "june", ["jul"] = "july", ["aug"] = "august", ["sep"] = "september",
        ["sept"] = "september", ["oct"] = "october", ["nov"] = "november", ["dec"] = "december",
        ["mon"] = "monday", ["tue"] = "tuesday", ["tues"] = "tuesday", ["wed"] = "wednesday", ["thu"] = "thursday", ["thur"] = "thursday", ["thurs"] = "thursday", ["fri"] = "friday", ["sat"] = "saturday", ["sun"] = "sunday",
    };

    private static readonly HashSet<string> Calendar = new(StringComparer.OrdinalIgnoreCase)
    {
        "january","february","march","april","may","june","july","august","september","october","november","december",
        "monday","tuesday","wednesday","thursday","friday","saturday","sunday",
    };

    /// <summary>The claim's checkable facts: numbers, dates (months, weekdays) and names (capitalised words that aren't
    /// ordinary sentence words). Each must be in the cited words.</summary>
    public static List<string> Material(string claim)
    {
        var set = new List<string>();
        claim ??= "";
        foreach (var t in Tokens(claim))
        {
            var raw = claim[t.Start..t.End];
            var w = t.Norm;
            if (string.IsNullOrEmpty(w)) continue;
            if (Months.TryGetValue(w, out var full)) w = full;
            var isNumber = char.IsDigit(w[0]);
            var isCalendar = Calendar.Contains(w) && !(w == "may" && !char.IsUpper(raw[0]));
            var isName = char.IsUpper(raw[0]) && !Stop.Contains(w) && !CommonCapitalised.Contains(w) && w.Length > 1;
            if ((isNumber || isCalendar || isName) && !set.Contains(w)) set.Add(w);
        }
        return set;
    }

    private static readonly HashSet<string> CommonCapitalised = new(StringComparer.OrdinalIgnoreCase)
    {
        "according","after","before","because","during","however","since","until","while","once","also","only","just","then","therefore","yet","still","overall",
        "team","vendor","legal","finance","company","customer","customers","contract","pilot","plan","update","subject","re","fw","fwd","hi","hello","thanks","regards",
        "best","dear","ok","okay","note","nobody","someone","everyone","none","neither","either","another","other","some","such","same","next","last","first","second",
    };

    private static bool Contains(string support, string material)
    {
        var toks = Tokens(support).Select(t => Months.TryGetValue(t.Norm, out var f) ? f : t.Norm).ToHashSet();
        return toks.Contains(material);
    }
}
