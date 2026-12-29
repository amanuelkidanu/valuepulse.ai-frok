#pragma warning disable EF1001 // the query counter hooks EF's query compiler on purpose
using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.Models.DB;
using ValuePulse.Backend.Repository;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>The chat launcher count and the Threads list use a fixed number of database queries, and give the same answers
/// as the one-query-per-conversation code they replaced (these totals tests pass on both).</summary>
public class CollabChatQueryBatchingTests
{
    private const long Company = 1, Owner = 2, Ana = 3;

    /// <summary>Counts every query EF runs (one per database command) for the code inside <see cref="Counting"/>.</summary>
    private sealed class CountingCompiler : QueryCompiler, IQueryCompiler
    {
        public static readonly AsyncLocal<int[]?> Counter = new();
        public CountingCompiler(IQueryContextFactory qcf, ICompiledQueryCache cache, ICompiledQueryCacheKeyGenerator keys, IDatabase db,
            IDiagnosticsLogger<DbLoggerCategory.Query> logger, ICurrentDbContext ctx, IEvaluatableExpressionFilter filter, IModel model)
            : base(qcf, cache, keys, db, logger, ctx, filter, model) { }
        TResult IQueryCompiler.Execute<TResult>(Expression query) { Hit(); return base.Execute<TResult>(query); }
        TResult IQueryCompiler.ExecuteAsync<TResult>(Expression query, CancellationToken ct) { Hit(); return base.ExecuteAsync<TResult>(query, ct); }
        private static void Hit() { var c = Counter.Value; if (c != null) Interlocked.Increment(ref c[0]); }
    }

    private static async Task<int> Counting(Func<Task> work)
    {
        var box = new[] { 0 };
        CountingCompiler.Counter.Value = box;
        try { await work(); } finally { CountingCompiler.Counter.Value = null; }
        return box[0];
    }

    private readonly string _name = Guid.NewGuid().ToString();
    private readonly ServiceProvider _services;

    public CollabChatQueryBatchingTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        _services = services.BuildServiceProvider();
        var db = Open().Db;
        db.Users.AddRange(
            new UserDB { Id = Owner, CompanyId = Company, Name = "Owner", Email = "owner@acme.test", Kind = "user", Status = "active" },
            new UserDB { Id = Ana, CompanyId = Company, Name = "Ana", Email = "ana@acme.test", Kind = "user", Status = "active" });
        db.SaveChanges();
    }

    private (AppDbContext Db, CollabChatService Chat, CollabFocusService Svc) Open()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).ReplaceService<IQueryCompiler, CountingCompiler>().Options);
        var index = new CollabChatIndexer(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CollabChatIndexer>.Instance);
        var hub = _services.GetRequiredService<IHubContext<CollabHub>>();
        var chat = new CollabChatService(db, hub, null!, index, _services);
        return (db, chat, new CollabFocusService(db, chat, hub));
    }

    private static T Get<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;
    private Task<int> Total() => Open().Chat.UnreadTotalAsync(Company, Owner, default);
    private Task Say(Guid channel, string body, long? parent = null, long by = Ana) =>
        Open().Chat.PostAsync(Company, by, channel, new CollabPostInput { Body = body, ParentId = parent }, default);

    private async Task<Guid> ChannelAsync()
    {
        var created = await Open().Chat.CreateChannelAsync(Company, Owner, new CollabChannelInput { Name = "factory-test-" + Guid.NewGuid().ToString("N")[..8], Private = true, Members = new() { Ana } }, default);
        return Get<Guid>(created, "id");
    }

    private async Task<long> LastIdAsync(Guid channel) => (await Open().Db.CollabMessages.Where(m => m.ChannelId == channel).MaxAsync(m => m.Id));

    [Fact]
    public async Task All_channel_counts_top_level_messages_from_others_only()
    {
        var c = await ChannelAsync();
        await Say(c, "mine", by: Owner);                    // own message: not counted (posting also marks the channel read)
        await Say(c, "one");
        await Say(c, "two");
        var two = await LastIdAsync(c);
        await Say(c, "a reply", two);                       // thread reply: not counted
        await Say(c, "to delete");
        await Open().Chat.EditAsync(Company, Ana, await LastIdAsync(c), null, true, default); // deleted: not counted
        (await Total()).Should().Be(2);
    }

    [Fact]
    public async Task Muted_and_mentions_only_count_only_mentions_and_a_direct_message_counts_everything_unless_muted()
    {
        var muted = await ChannelAsync();
        var only = await ChannelAsync();
        var all = await ChannelAsync();
        foreach (var c in new[] { muted, only, all }) { await Say(c, "plain"); await Say(c, "ping @[Owner](user:2)"); }
        await Open().Svc.SetLevelAsync(Company, Owner, muted, "muted", default);
        await Open().Svc.SetLevelAsync(Company, Owner, only, "mentions", default);
        (await Total()).Should().Be(1 + 1 + 2);

        var dm = Get<Guid>(await Open().Chat.DirectAsync(Company, Owner, new List<long> { Ana }, default), "id");
        await Say(dm, "hello"); await Say(dm, "again");
        (await Total()).Should().Be(4 + 2);
        await Open().Svc.SetLevelAsync(Company, Owner, dm, "muted", default);
        (await Total()).Should().Be(4);                     // a muted DM counts mentions only
        await Say(dm, "@[Owner](user:2) hi");
        (await Total()).Should().Be(5);
        await Open().Svc.SetLevelAsync(Company, Owner, dm, "mentions", default);
        (await Total()).Should().Be(4 + 3);                 // a mentions-only DM counts every message
    }

    [Fact]
    public async Task Do_not_disturb_gives_zero_and_the_total_returns_afterwards()
    {
        var c = await ChannelAsync();
        await Say(c, "one");
        await Open().Svc.SetStatusAsync(Company, Owner, new CollabStatusInput { Dnd = true, DndMinutes = 30 }, default);
        (await Total()).Should().Be(0);
        await Open().Svc.SetStatusAsync(Company, Owner, new CollabStatusInput { Dnd = false }, default);
        (await Total()).Should().Be(1);
    }

    [Fact]
    public async Task Opening_a_channel_lowers_the_total_and_other_peoples_channels_never_count()
    {
        var a = await ChannelAsync();
        var b = await ChannelAsync();
        await Say(a, "a1"); await Say(a, "a2"); await Say(b, "b1");
        (await Total()).Should().Be(3);
        await Task.Delay(20);
        await Open().Chat.ReadAsync(Company, Owner, a, default);
        (await Total()).Should().Be(1);

        // a channel the owner is not in
        var other = Get<Guid>(await Open().Chat.CreateChannelAsync(Company, Ana, new CollabChannelInput { Name = "factory-test-other", Private = true, Members = new() }, default), "id");
        await Say(other, "not for the owner");
        (await Total()).Should().Be(1);
    }

    private async Task Fill(int channels)
    {
        for (var i = 0; i < channels; i++)
        {
            var c = await ChannelAsync();
            await Say(c, "plain " + i);
            await Say(c, "ping @[Owner](user:2)");
            if (i % 3 == 0) await Open().Svc.SetLevelAsync(Company, Owner, c, "muted", default);
        }
    }

    [Fact]
    public async Task The_unread_total_uses_the_same_number_of_queries_for_5_and_50_channels()
    {
        await Fill(5);
        var small = 0; var smallTotal = 0;
        small = await Counting(async () => smallTotal = await Total());
        await Fill(45);
        var big = 0; var bigTotal = 0;
        big = await Counting(async () => bigTotal = await Total());
        bigTotal.Should().BeGreaterThan(smallTotal);
        big.Should().Be(small);
    }

    private async Task<long> ThreadAsync(Guid c, int replies, int deleteLast = 0, bool owner = true)
    {
        await Say(c, "parent", by: Owner);
        var parent = await LastIdAsync(c);
        for (var r = 0; r < replies; r++) await Say(c, "reply " + r, parent, Ana);
        for (var d = 0; d < deleteLast; d++) await Open().Chat.EditAsync(Company, Ana, await LastIdAsync(c), null, true, default);
        return parent;
    }

    private static string Shape(List<object> threads) => JsonSerializer.Serialize(threads.Select(t => new
    {
        parent = Get<object>(t, "parent").GetType().GetProperty("body")!.GetValue(Get<object>(t, "parent")),
        latest = Get<object?>(t, "latest") is System.Collections.IEnumerable l ? l.Cast<object>().Select(x => x.GetType().GetProperty("body")!.GetValue(x)).ToList() : null,
        where = Get<string>(t, "where"),
    }));

    [Fact]
    public async Task Threads_list_shows_the_two_newest_live_replies_oldest_first()
    {
        var c1 = await ChannelAsync(); var c2 = await ChannelAsync(); var c3 = await ChannelAsync(); var c4 = await ChannelAsync();
        await ThreadAsync(c1, 3);                    // three replies: last two shown
        await ThreadAsync(c2, 1);                    // one reply
        await ThreadAsync(c3, 3, deleteLast: 1);     // latest deleted: the two before it
        await ThreadAsync(c4, 1, deleteLast: 1);     // no live replies left
        var threads = await Open().Chat.ThreadsAsync(Company, Owner, default);
        var bodies = threads.Select(t => (Get<Guid>(t, "channelId"),
            Get<object?>(t, "latest") is System.Collections.IEnumerable l ? l.Cast<object>().Select(x => (string)x.GetType().GetProperty("body")!.GetValue(x)!).ToList() : null)).ToDictionary(x => x.Item1, x => x.Item2);
        bodies[c1].Should().Equal("reply 1", "reply 2");
        bodies[c2].Should().Equal("reply 0");
        bodies[c3].Should().Equal("reply 0", "reply 1");
        // a thread with no live replies left is either not listed or listed without latest replies
        (!bodies.TryGetValue(c4, out var none) || none == null || none.Count == 0).Should().BeTrue();
    }

    [Fact]
    public async Task The_threads_list_uses_the_same_number_of_queries_for_5_and_40_threads()
    {
        for (var i = 0; i < 5; i++) await ThreadAsync(await ChannelAsync(), 3);
        var small = 0; var smallCount = 0;
        small = await Counting(async () => smallCount = (await Open().Chat.ThreadsAsync(Company, Owner, default)).Count);
        for (var i = 0; i < 35; i++) await ThreadAsync(await ChannelAsync(), 3);
        var big = 0; var bigCount = 0;
        big = await Counting(async () => bigCount = (await Open().Chat.ThreadsAsync(Company, Owner, default)).Count);
        smallCount.Should().Be(5);
        bigCount.Should().Be(40);
        big.Should().Be(small);
    }
}
