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
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly ServiceProvider _services;
    private readonly CollabRecordingService _svc;

    public RecordingNoticeTests()
    {
        _db.Users.AddRange(
            new UserDB { Id = Ana, CompanyId = Company, Name = "Ana Analyst", Email = "ana@notice-test.local", Kind = "person", Status = "active" },
            new UserDB { Id = Bea, CompanyId = Company, Name = "Bea Business", Email = "bea@notice-test.local", Kind = "person", Status = "active" },
            new UserDB { Id = Oz, CompanyId = OtherCompany, Name = "Oz Other", Email = "oz@notice-test.local", Kind = "person", Status = "active" });
        _db.SaveChanges();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WorkIq:LocalRoot"] = _root }).Build();
        _services = new ServiceCollection()
            .AddSingleton<AccessEventLog>(new NoAudit(_db))
            .BuildServiceProvider();
        var indexer = new WorkIqIndexer(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkIqIndexer>.Instance);
        var files = new WorkIqService(_db, config, new Env(), indexer, _services);
        // background processing (transcription) finds no services here and stops; these tests only cover the upload
        _svc = new CollabRecordingService(_db, files, _services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<CollabRecordingService>.Instance);
    }

    public void Dispose()
    {
        _services.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static IFormFile File(string name, int bytes = 4000)
    {
        var data = new byte[bytes];
        data[0] = 0x1A; data[1] = 0x45; data[2] = 0xDF; data[3] = 0xA3;
        return new FormFile(new MemoryStream(data), 0, bytes, name, name + ".webm") { Headers = new HeaderDictionary(), ContentType = "video/webm" };
    }

    private Task<object> Upload(long company, long user, Guid? noticeId, string source = "browser") =>
        _svc.UploadAsync(company, user, "notice-test weekly sync", DateTime.UtcNow, 60, source, null, File("video"), File("audio"), null, default, noticeId: noticeId);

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
