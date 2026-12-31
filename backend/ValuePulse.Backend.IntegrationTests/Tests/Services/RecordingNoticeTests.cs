using System.Text;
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
using Xunit;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>
/// Recording notice: no recording is stored until the person who records has confirmed they host the meeting (or have
/// the host's permission) and told participants; the server keeps who confirmed and when, on the recording.
/// </summary>
public sealed class RecordingNoticeTests : IDisposable
{
    private const long Company = 7300, Ana = 7301, Bea = 7302, OtherCompany = 7400, Oz = 7401;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vp-notice-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly AppDbContext _db;
    private readonly ServiceProvider _services;
    private readonly CollabRecordingService _svc;
    private readonly List<IDisposable> _more = new();

    public RecordingNoticeTests()
    {
        _db = NewDb();
        _db.Users.AddRange(
            new UserDB { Id = Ana, CompanyId = Company, Name = "Ana Analyst", Email = "ana@notice-test.local", Kind = "person", Status = "active" },
            new UserDB { Id = Bea, CompanyId = Company, Name = "Bea Business", Email = "bea@notice-test.local", Kind = "person", Status = "active" },
            new UserDB { Id = Oz, CompanyId = OtherCompany, Name = "Oz Other", Email = "oz@notice-test.local", Kind = "person", Status = "active" });
        _db.SaveChanges();
        (_svc, _services) = NewService(_db);
    }

    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);

    /// <summary>A recording service on its own database context (as for one request), over the same data.</summary>
    private (CollabRecordingService, ServiceProvider) NewService(AppDbContext db)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WorkIq:LocalRoot"] = _root }).Build();
        var services = new ServiceCollection()
            .AddSingleton<AccessEventLog>(new NoAudit(db))
            .BuildServiceProvider();
        var indexer = new WorkIqIndexer(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkIqIndexer>.Instance);
        var files = new WorkIqService(db, config, new Env(), indexer, services);
        // background processing (transcription) finds no services here and stops; these tests only cover the upload
        return (new CollabRecordingService(db, files, services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<CollabRecordingService>.Instance), services);
    }

    public void Dispose()
    {
        foreach (var d in _more) try { d.Dispose(); } catch { /* best effort */ }
        _services.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static IFormFile File(string name, int bytes = 4000)
    {
        var data = new byte[bytes];
        data[0] = 0x1A; data[1] = 0x45; data[2] = 0xDF; data[3] = 0xA3;
        return new FormFile(new MemoryStream(data), 0, bytes, name, name + ".webm") { Headers = new HeaderDictionary(), ContentType = "video/webm" };
    }

    private Task<object> Upload(long company, long user, Guid? noticeId, string source = "browser", DateTime? startedAt = null, CollabRecordingService? svc = null, IFormFile? video = null) =>
        (svc ?? _svc).UploadAsync(company, user, "notice-test weekly sync", startedAt ?? DateTime.UtcNow, 60, source, null, video ?? File("video"), File("audio"), null, default, noticeId: noticeId);

    /// <summary>An upload whose file stream breaks part-way (a dropped connection).</summary>
    private static IFormFile Broken() =>
        new FormFile(new BrokenStream(), 0, 4000, "video", "video.webm") { Headers = new HeaderDictionary(), ContentType = "video/webm" };

    private sealed class BrokenStream : MemoryStream
    {
        public BrokenStream() : base(new byte[4000]) { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection dropped");
        public override int Read(Span<byte> buffer) => throw new IOException("connection dropped");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("connection dropped");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new IOException("connection dropped");
    }

    private async Task<Guid> Confirm(long company, long user, string source = "browser")
    {
        var json = JsonSerializer.SerializeToElement(await _svc.ConfirmNoticeAsync(company, user, source, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(CollabRecordingService.NoticeStatement, json.GetProperty("statement").GetString());
        return json.GetProperty("noticeId").GetGuid();
    }

    [Fact]
    public async Task Confirming_records_who_and_when_in_server_time()
    {
        var before = DateTime.UtcNow;
        var id = await Confirm(Company, Ana, "companion");
        var n = await _db.CollabRecordingNotices.SingleAsync(x => x.Id == id);
        Assert.Equal((Company, Ana, "companion", "v1"), (n.CompanyId, n.UserId, n.Source, n.Wording));
        Assert.InRange(n.ConfirmedAt, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Null(n.RecordingId);
    }

    [Fact]
    public async Task A_recording_without_a_notice_is_refused_and_nothing_is_stored()
    {
        var ex = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, null));
        Assert.Equal(400, ex.Status);
        Assert.Contains("recording notice", ex.Message);
        ex = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, Guid.NewGuid()));
        Assert.Equal(400, ex.Status);
        Assert.Empty(_db.CollabRecordings);
        Assert.Empty(_db.WorkIqFiles);
    }

    [Fact]
    public async Task Someone_elses_notice_or_another_companys_is_refused()
    {
        var beas = await Confirm(Company, Bea);
        Assert.Equal(400, (await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, beas))).Status);
        var ozs = await Confirm(OtherCompany, Oz);
        Assert.Equal(400, (await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, ozs, "companion"))).Status);
        Assert.Empty(_db.CollabRecordings);
    }

    [Fact]
    public async Task An_expired_notice_is_refused()
    {
        var id = await Confirm(Company, Ana);
        (await _db.CollabRecordingNotices.SingleAsync(x => x.Id == id)).ConfirmedAt = DateTime.UtcNow - CollabRecordingService.NoticeValidFor - TimeSpan.FromMinutes(1);
        await _db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, id));
        Assert.Contains("expired", ex.Message);
    }

    [Fact]
    public async Task A_confirmed_recording_carries_who_and_when_and_the_notice_is_used_once()
    {
        var id = await Confirm(Company, Ana);
        var notice = await _db.CollabRecordingNotices.SingleAsync(x => x.Id == id);

        var dto = JsonSerializer.SerializeToElement(await Upload(Company, Ana, id), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var rid = dto.GetProperty("id").GetGuid();
        var r = await _db.CollabRecordings.SingleAsync(x => x.Id == rid);
        Assert.Equal(Ana, r.NoticeConfirmedBy);
        Assert.Equal(notice.ConfirmedAt, r.NoticeConfirmedAt);
        Assert.Equal(rid, notice.RecordingId);
        Assert.Equal(Ana, dto.GetProperty("noticeConfirmedBy").GetInt64());
        Assert.Equal(JsonValueKind.String, dto.GetProperty("noticeConfirmedAt").ValueKind);

        // the same confirmation can't cover a second recording
        var again = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, id));
        Assert.Contains("already used", again.Message);
        Assert.Single(_db.CollabRecordings);
    }

    [Fact]
    public async Task Two_uploads_with_one_notice_store_one_recording_even_when_both_checked_it_unused()
    {
        var id = await Confirm(Company, Ana);
        // a second request (its own context) has already read the notice while it was unused
        var db2 = NewDb(); _more.Add(db2);
        var (svc2, sp2) = NewService(db2); _more.Add(sp2);
        Assert.Null((await db2.CollabRecordingNotices.SingleAsync(x => x.Id == id)).RecordingId);

        await Upload(Company, Ana, id);
        var ex = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, id, svc: svc2));

        Assert.Equal(400, ex.Status);
        Assert.Contains("already used", ex.Message);
        using var check = NewDb();
        var stored = await check.CollabRecordings.Where(r => r.UserId == Ana).ToListAsync();
        Assert.Single(stored);
        Assert.Equal(stored[0].Id, (await check.CollabRecordingNotices.SingleAsync(x => x.Id == id)).RecordingId);
    }

    [Fact]
    public async Task Two_uploads_racing_with_one_notice_store_at_most_one_recording()
    {
        for (var round = 0; round < 5; round++)
        {
            var id = await Confirm(Company, Ana);
            var db1 = NewDb(); var db2 = NewDb(); _more.Add(db1); _more.Add(db2);
            var (s1, p1) = NewService(db1); var (s2, p2) = NewService(db2); _more.Add(p1); _more.Add(p2);
            var results = await Task.WhenAll(
                Task.Run(async () => { try { await Upload(Company, Ana, id, svc: s1); return true; } catch (CollabException e) when (e.Message.Contains("already used")) { return false; } }),
                Task.Run(async () => { try { await Upload(Company, Ana, id, svc: s2); return true; } catch (CollabException e) when (e.Message.Contains("already used")) { return false; } }));
            Assert.Equal(1, results.Count(ok => ok));
            using var check = NewDb();
            var notice = await check.CollabRecordingNotices.SingleAsync(x => x.Id == id);
            Assert.Single(await check.CollabRecordings.Where(r => r.Id == notice.RecordingId).ToListAsync());
        }
        using var all = NewDb();
        Assert.Equal(5, await all.CollabRecordings.CountAsync(r => r.UserId == Ana));
    }

    [Fact]
    public async Task A_failed_upload_gives_the_notice_back_so_a_retry_works()
    {
        var id = await Confirm(Company, Ana);
        await Assert.ThrowsAnyAsync<Exception>(() => Upload(Company, Ana, id, video: Broken()));
        Assert.Empty(_db.CollabRecordings);
        using (var check = NewDb()) Assert.Null((await check.CollabRecordingNotices.SingleAsync(x => x.Id == id)).RecordingId);

        await Upload(Company, Ana, id);
        Assert.Single(_db.CollabRecordings);
    }

    [Fact]
    public async Task A_recording_that_started_hours_before_the_notice_is_refused()
    {
        var id = await Confirm(Company, Ana);
        var ex = await Assert.ThrowsAsync<CollabException>(() => Upload(Company, Ana, id, startedAt: DateTime.UtcNow.AddHours(-3)));
        Assert.Equal(400, ex.Status);
        Assert.Contains("started before the recording notice was confirmed", ex.Message);
        Assert.Empty(_db.CollabRecordings);
        Assert.Null((await _db.CollabRecordingNotices.SingleAsync(x => x.Id == id)).RecordingId);
    }

    [Fact]
    public async Task A_recording_that_started_a_minute_before_the_notice_is_accepted()
    {
        // the page recorder confirms while the browser's share picker opens, so a start a little before is normal
        var id = await Confirm(Company, Ana);
        await Upload(Company, Ana, id, startedAt: DateTime.UtcNow.AddMinutes(-1));
        Assert.Single(_db.CollabRecordings);
    }

    [Fact]
    public async Task The_recording_page_shows_who_confirmed_and_the_notes_line_never_says_consent()
    {
        var id = await Confirm(Company, Ana);
        var rid = JsonSerializer.SerializeToElement(await Upload(Company, Ana, id), new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("id").GetGuid();
        var r = await _db.CollabRecordings.SingleAsync(x => x.Id == rid);
        r.Status = "ready";
        await _db.SaveChangesAsync();

        var detail = JsonSerializer.SerializeToElement(await _svc.GetAsync(Company, Ana, rid, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("Ana Analyst", detail.GetProperty("noticeBy").GetString());

        var line = CollabRecordingService.NoticeLine(r, "Ana Analyst")!;
        Assert.StartsWith("Recording notice confirmed by Ana Analyst, ", line);
        Assert.EndsWith(" UTC", line);
        Assert.DoesNotContain("consent", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("consent", CollabRecordingService.NoticeStatement, StringComparison.OrdinalIgnoreCase);
        // older recordings have no notice and show none
        Assert.Null(CollabRecordingService.NoticeLine(new CollabRecordingDb(), "x"));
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
