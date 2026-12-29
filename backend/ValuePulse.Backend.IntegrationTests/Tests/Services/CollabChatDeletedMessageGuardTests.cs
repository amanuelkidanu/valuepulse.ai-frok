using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ValuePulse.Backend.API.Services.Collab;
using ValuePulse.Backend.Models.DB;
using ValuePulse.Backend.Repository;

namespace ValuePulse.Backend.IntegrationTests.Tests.Services;

/// <summary>Editing or deleting an already-deleted chat message is refused (404) and changes nothing (S12291).</summary>
public class CollabChatDeletedMessageGuardTests
{
    private const long Company = 1, Owner = 2, Other = 3;

    private readonly string _name = Guid.NewGuid().ToString();
    private readonly ServiceProvider _services;

    public CollabChatDeletedMessageGuardTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        _services = services.BuildServiceProvider();
        var db = Open().Db;
        db.Users.Add(new UserDB { Id = Owner, CompanyId = Company, Name = "Owner Person", Email = "owner@acme.test", Kind = "user", Status = "active" });
        db.Users.Add(new UserDB { Id = Other, CompanyId = Company, Name = "Other Person", Email = "other@acme.test", Kind = "user", Status = "active" });
        db.SaveChanges();
    }

    private (AppDbContext Db, CollabChatService Chat) Open()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options);
        var index = new CollabChatIndexer(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CollabChatIndexer>.Instance);
        return (db, new CollabChatService(db, _services.GetRequiredService<IHubContext<CollabHub>>(), null!, index, _services));
    }

    private async Task<(CollabChatService Chat, long Parent, List<long> Replies)> ThreadWith3RepliesAsync()
    {
        var (db, chat) = Open();
        var created = await chat.CreateChannelAsync(Company, Owner, new CollabChannelInput { Name = "factory-test-" + Guid.NewGuid().ToString("N")[..8] }, default);
        var channel = (Guid)created.GetType().GetProperty("id")!.GetValue(created)!;
        await chat.PostAsync(Company, Owner, channel, new CollabPostInput { Body = "factory-test parent" }, default);
        var parent = (await db.CollabMessages.FirstAsync(m => m.ChannelId == channel && m.Body == "factory-test parent")).Id;
        for (var i = 1; i <= 3; i++)
            await chat.PostAsync(Company, Owner, channel, new CollabPostInput { Body = "factory-test reply " + i, ParentId = parent }, default);
        var replies = await Open().Db.CollabMessages.Where(m => m.ParentId == parent).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        return (chat, parent, replies);
    }

    private static async Task NotFound(Func<Task> act)
    {
        var ex = await act.Should().ThrowAsync<CollabException>();
        ex.Which.Status.Should().Be(404);
        ex.Which.Message.Should().Be("Message not found.");
    }

    [Fact]
    public async Task Deleting_a_reply_twice_is_a_404_the_second_time_and_the_reply_count_stays_2()
    {
        var (chat, parent, replies) = await ThreadWith3RepliesAsync();
        (await Open().Db.CollabMessages.FirstAsync(m => m.Id == parent)).ReplyCount.Should().Be(3);

        await chat.EditAsync(Company, Owner, replies[2], null, true, default);
        (await Open().Db.CollabMessages.FirstAsync(m => m.Id == parent)).ReplyCount.Should().Be(2);

        await NotFound(() => chat.EditAsync(Company, Owner, replies[2], null, true, default));
        await NotFound(() => chat.EditAsync(Company, Owner, replies[2], null, true, default));
        (await Open().Db.CollabMessages.FirstAsync(m => m.Id == parent)).ReplyCount.Should().Be(2);
    }

    [Fact]
    public async Task Editing_a_deleted_message_is_a_404_and_its_body_is_unchanged()
    {
        var (chat, _, replies) = await ThreadWith3RepliesAsync();
        await chat.EditAsync(Company, Owner, replies[0], null, true, default);

        await NotFound(() => chat.EditAsync(Company, Owner, replies[0], "text that must not come back", false, default));

        var stored = await Open().Db.CollabMessages.FirstAsync(m => m.Id == replies[0]);
        stored.Deleted.Should().BeTrue();
        stored.Body.Should().Be("factory-test reply 1");
        stored.EditedAt.Should().BeNull();
    }

    [Fact]
    public async Task Live_messages_still_edit_and_delete_once_and_another_person_is_still_refused()
    {
        var (chat, parent, replies) = await ThreadWith3RepliesAsync();

        await chat.EditAsync(Company, Owner, replies[1], "factory-test reply 2 edited", false, default);
        var edited = await Open().Db.CollabMessages.FirstAsync(m => m.Id == replies[1]);
        edited.Body.Should().Be("factory-test reply 2 edited");
        edited.EditedAt.Should().NotBeNull();

        var ex = await ((Func<Task>)(() => chat.EditAsync(Company, Other, replies[1], null, true, default))).Should().ThrowAsync<CollabException>();
        ex.Which.Status.Should().BeOneOf(403, 404);
        (await Open().Db.CollabMessages.FirstAsync(m => m.Id == replies[1])).Deleted.Should().BeFalse();

        await chat.EditAsync(Company, Owner, replies[1], null, true, default);
        (await Open().Db.CollabMessages.FirstAsync(m => m.Id == parent)).ReplyCount.Should().Be(2);
    }
}
