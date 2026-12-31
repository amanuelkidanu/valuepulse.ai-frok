using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Auth;
using ValuePulse.Backend.API.Services.ResourceGrants;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.API.Services.WorkIq;
using ValuePulse.Backend.Models.DB;
using ValuePulse.Backend.Repository;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>
/// A company with people, recordings (with transcripts and meeting guests) and mailboxes served by a stand-in for the
/// mail server: what Ask across meetings and mail reads, without a mail server. Each person's mailbox holds only their
/// own messages, as on the real server.
/// </summary>
public sealed class CollabCitedAskWorld : IDisposable
{
    public readonly AppDbContext Db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vp-ask-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    public readonly CollabRecordingService Recordings;
    public readonly StubMail Mail = new();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public CollabCitedAskWorld()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WorkIq:LocalRoot"] = _root }).Build();
        _services = new ServiceCollection().AddSingleton<AccessEventLog>(new NoAudit(Db)).BuildServiceProvider();
        var indexer = new WorkIqIndexer(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkIqIndexer>.Instance);
        var files = new WorkIqService(Db, config, new Env(), indexer, _services);
        Recordings = new CollabRecordingService(Db, files, _services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<CollabRecordingService>.Instance);
    }

    public CollabCitedAskService Service(ICollabAskModel model) => new(Recordings, Mail, model, NullLogger<CollabCitedAskService>.Instance);

    public void User(long company, long id, string name, string email)
    {
        Db.Users.Add(new UserDB { Id = id, CompanyId = company, Name = name, Email = email, Kind = "person", Status = "active" });
        Db.SaveChanges();
    }

    /// <summary>A recording owned by <paramref name="owner"/>, of a meeting with these guests (who may see it too).</summary>
    public Guid Recording(long company, long owner, string title, IEnumerable<CollabSegment> transcript, IEnumerable<string> guests, string visibility = "private", Guid? id = null)
    {
        var meeting = new CollabMeetingDb
        {
            Id = Guid.NewGuid(), CompanyId = company, OrganizerUserId = owner, Title = title, StartsAt = new DateTime(2026, 12, 29, 15, 0, 0, DateTimeKind.Utc),
            EndsAt = new DateTime(2026, 12, 29, 16, 0, 0, DateTimeKind.Utc), Room = "room-" + Guid.NewGuid().ToString("N"),
            Attendees = guests.Select(g => new CollabAttendee { Email = g }).ToList(),
        };
        Db.CollabMeetings.Add(meeting);
        var r = new CollabRecordingDb
        {
            Id = id ?? Guid.NewGuid(), CompanyId = company, UserId = owner, MeetingId = meeting.Id, Title = title, Source = "companion", StartedAt = meeting.StartsAt,
            DurationSeconds = (int)Math.Ceiling(transcript.LastOrDefault()?.End ?? 0), Transcript = JsonSerializer.Serialize(transcript.ToList(), Web), Status = "ready", Visibility = visibility,
        };
        Db.CollabRecordings.Add(r);
        Db.SaveChanges();
        return r.Id;
    }

    public void Dispose()
    {
        _services.Dispose();
        Db.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>Each person's mailbox, searched like the mail server is (subject, text or sender contains a word), newest first.</summary>
    public sealed class StubMail : ICollabAskMail
    {
        public readonly Dictionary<long, List<CollabAskMail>> Boxes = new();
        public readonly List<long> Opened = new();
        public void Add(long userId, CollabAskMail m) { if (!Boxes.TryGetValue(userId, out var b)) Boxes[userId] = b = new(); b.Add(m); }
        public Task<IReadOnlyList<CollabAskMail>> FindAsync(long companyId, long userId, IReadOnlyList<string> terms, int max, CancellationToken ct)
        {
            lock (Opened) Opened.Add(userId);
            var box = Boxes.GetValueOrDefault(userId) ?? new();
            IReadOnlyList<CollabAskMail> hits = box.Where(m => terms.Any(t => m.Subject.Contains(t, StringComparison.OrdinalIgnoreCase) || m.Text.Contains(t, StringComparison.OrdinalIgnoreCase) || m.From.Contains(t, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(m => m.Date).Take(max).ToList();
            return Task.FromResult(hits);
        }
    }

    private sealed class NoAudit : AccessEventLog
    {
        public NoAudit(AppDbContext db) : base(db, new HttpContextAccessor(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AccessEventLog>.Instance) { }
        public override Task WriteAsync(long companyId, string kind, string resourceId, long? userId, string action, bool allowed,
            string? via, Guid? grantId = null, string? detail = null, bool collapse = true, CancellationToken ct = default, long? rows = null) => Task.CompletedTask;
    }

    private sealed class Env : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
