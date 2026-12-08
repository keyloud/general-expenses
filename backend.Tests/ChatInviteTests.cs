using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeneralExpenses.Api;
using GeneralExpenses.Api.Auth;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed partial class PostgresTests
{
    [PostgresFact]
    public async Task CreatingOwnedReceiptBindsFirstParticipantAndKeepsOneTokenAcrossRetries()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Виталий" },
            new GeneralExpenses.Api.Data.UserEntity { Id = 202, Name = "Гость", Username = "guest" });
        await db.SaveChangesAsync();
        var request = new CreateReceiptRequest { RequestId = Guid.NewGuid(), Title = "Ужин" };
        var created = await Task.WhenAll(database.Run(s => s.CreateOwnedAsync(request), 101),
            database.Run(s => s.CreateOwnedAsync(request), 101));
        Assert.Equal(created[0].Id, created[1].Id);
        var receipt = created[0];
        var owner = Assert.Single(receipt.Participants);
        Assert.Equal("Виталий", owner.Name);
        Assert.Equal(owner.Id, receipt.MyParticipantId);
        Assert.True(owner.Joined);

        var invitations = new InvitationStore(db, new TestUser(101));
        var savedToken = await db.Receipts.Where(r => r.Id == receipt.Id).Select(r => r.SharedInviteToken).SingleAsync();
        Assert.Matches("^[A-Za-z0-9_-]{32}$", savedToken!);
        Assert.Equal(receipt.Id, (await invitations.PreviewShared(savedToken!, default)).JoinedReceiptId);
        Assert.Equal(savedToken, (await invitations.IssueShared(receipt.Id, default)).Token);
        var guest = new InvitationStore(db, new TestUser(202));
        Assert.Equal("Виталий", (await guest.PreviewShared(savedToken!, default)).OwnerName);
        await guest.AcceptShared(new(savedToken!, ""), default);
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() =>
            guest.RotateShared(receipt.Id, savedToken!, default))).Status);
        var updated = await invitations.RotateShared(receipt.Id, savedToken!, default);
        Assert.NotEqual(savedToken, updated.Token);
        Assert.Equal(updated, await invitations.RotateShared(receipt.Id, savedToken!, default));
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() =>
            guest.PreviewShared(savedToken!, default))).Status);
        Assert.Equal(receipt.Id, (await guest.PreviewShared(updated.Token, default)).JoinedReceiptId);
        Assert.Equal(2, (await database.Run(s => s.CreateOwnedAsync(request), 101)).Participants.Length);
    }

    [PostgresFact]
    public async Task SharedNameCheckNormalizesUnicodeAndSpacesAndRejectsControls()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.Add(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Йван Петров" });
        await db.SaveChangesAsync();
        var receipt = await new ReceiptStore(db, new TestUser(-1)).CreateOwnedAsync(new()
            { RequestId = Guid.NewGuid(), Title = "Обед", OwnerName = "  Йван   Петров  " });
        Assert.Equal("Йван Петров", Assert.Single(receipt.Participants).Name);
        var code = await new InvitationStore(db, new TestUser(-1)).IssueShared(receipt.Id, default);
        var guest = new InvitationStore(db, new TestUser(101));
        Assert.False((await guest.CheckSharedName(new(code.Token, null), default)).Available);
        Assert.False((await guest.CheckSharedName(new(code.Token, "  йван  петров "), default)).Available);
        var duplicate = await Assert.ThrowsAsync<ReceiptException>(() => guest.AcceptShared(new(code.Token, null), default));
        Assert.Equal(409, duplicate.Status);
        Assert.Equal("PARTICIPANT_NAME_ALREADY_EXISTS", duplicate.Code);
        Assert.Equal(400, (await Assert.ThrowsAsync<ReceiptException>(() =>
            guest.AcceptShared(new(code.Token, "Гость\n"), default))).Status);
    }

    [PostgresFact]
    public async Task SharedJoinAndFinalConfirmationUseTheSameReceiptRevision()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Автор" },
            new GeneralExpenses.Api.Data.UserEntity { Id = 202, Name = "Гость" });
        await db.SaveChangesAsync();
        var receipt = await database.Run(s => s.CreateOwnedAsync(new() { RequestId = Guid.NewGuid(), Title = "Чай" }), 101);
        receipt = await database.Run(s => s.AddAsync(Item(receipt, "Чай", 19000), receiptId: receipt.Id), 101);
        receipt = await database.Run(s => s.SelectAsync(receipt.Items[0].Id, receipt.MyParticipantId!,
            Select(receipt), receiptId: receipt.Id), 101);
        var code = await new InvitationStore(db, new TestUser(101)).IssueShared(receipt.Id, default);
        var latest = receipt;
        var outcomes = await Task.WhenAll(
            Succeeds(async () => await database.Run(s => s.FinishAsync(latest.Id, Version(latest)), 101)),
            Succeeds(async () =>
            {
                await using var joining = database.Context();
                await new InvitationStore(joining, new TestUser(202)).AcceptShared(new(code.Token, null), default);
            }));
        Assert.Single(outcomes, success => success);
        var after = await database.Run(s => s.ReadAsync(receiptId: latest.Id), 101);
        Assert.Equal(outcomes[0], after.IsCompleted);
        Assert.Equal(outcomes[0] ? 1 : 2, after.Participants.Length);
        Assert.Equal(19000, after.Result.Totals[receipt.MyParticipantId!]);
        Assert.Equal(latest.Revision + 1, after.Revision);

        static async Task<bool> Succeeds(Func<Task> action)
        {
            try { await action(); return true; }
            catch (ReceiptException error) when (error.Status == 409) { return false; }
        }
    }

    [Fact]
    public async Task SharedInvitationUsesBrandedPhotoAndFallsBackToHtmlWithTheSameDirectLink()
    {
        var transport = new PrepareTransport(rejectPhoto: true);
        var services = new ServiceCollection();
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => transport);
        using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Telegram:BotToken"] = "test-only", ["Telegram:MiniAppUrl"] = "https://app.example/" }).Build();
        var share = new TelegramInvitationShare(provider.GetRequiredService<IHttpClientFactory>(), config, new TestUser(101));
        const string code = "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345";
        Assert.Equal("prepared-id", (await share.PrepareShared(code, new("Кофе & торт", "Аня <3"), default)).Id);
        Assert.Equal(2, transport.Calls.Count);
        var photo = transport.Calls[0].GetProperty("result");
        var article = transport.Calls[1].GetProperty("result");
        Assert.Equal("photo", photo.GetProperty("type").GetString());
        Assert.Equal("https://app.example/brand/invite.jpg", photo.GetProperty("photo_url").GetString());
        Assert.Equal("article", article.GetProperty("type").GetString());
        Assert.Equal(photo.GetProperty("caption").GetString(),
            article.GetProperty("input_message_content").GetProperty("message_text").GetString());
        Assert.Contains("<b>Аня &lt;3", photo.GetProperty("caption").GetString());
        Assert.Contains("Кофе &amp; торт", photo.GetProperty("caption").GetString());
        foreach (var call in transport.Calls)
        {
            Assert.True(call.GetProperty("allow_user_chats").GetBoolean());
            Assert.False(call.GetProperty("allow_group_chats").GetBoolean());
            var button = call.GetProperty("result").GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal("success", button.GetProperty("style").GetString());
            Assert.Equal("https://app.example/#/join/" + code, button.GetProperty("url").GetString());
        }
    }

    [PostgresFact]
    public async Task SharedLinkAddsGuestsWithoutSeatLimitAndKeepsOnePlacePerAccount()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        const int guestCount = 14;
        db.Users.AddRange(Enumerable.Range(100, guestCount + 1).Select(id =>
            new GeneralExpenses.Api.Data.UserEntity { Id = id, Name = $"Гость {id}", Username = id == 100 ? "first_guest" : null }));
        await db.SaveChangesAsync();
        var owner = new TestUser(-1);
        var store = new ReceiptStore(db, owner);
        var request = new CreateReceiptRequest { RequestId = Guid.NewGuid(), Title = "Кофе", Participants = [] };
        var receipt = await store.CreateAsync(request);
        Assert.Empty(receipt.Participants);
        receipt = await store.AddAsync(Item(receipt, "Кофе", 30000), receiptId: receipt.Id);
        var receiptId = receipt.Id;
        var code = await new InvitationStore(db, owner).IssueShared(receiptId, default);
        var guest = new InvitationStore(db, new TestUser(100));
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() => guest.IssueShared(receiptId, default))).Status);
        Assert.Equal("first_guest", (await guest.PreviewShared(code.Token, default)).SuggestedName);
        Assert.Equal(receiptId, (await guest.AcceptShared(new(code.Token, " "), default)).ReceiptId);
        Assert.Equal(receiptId, (await guest.PreviewShared(code.Token, default)).JoinedReceiptId);
        Assert.Equal(receiptId, (await guest.AcceptShared(new(code.Token, "Другое имя"), default)).ReceiptId);

        var second = new InvitationStore(db, new TestUser(101));
        Assert.False((await second.CheckSharedName(new(code.Token, " FIRST_GUEST "), default)).Available);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            second.AcceptShared(new(code.Token, " FIRST_GUEST "), default))).Status);
        Assert.Equal("Гость 101", (await second.PreviewShared(code.Token, default)).SuggestedName);
        for (var id = 101; id < 100 + guestCount; id++)
            await new InvitationStore(db, new TestUser(id)).AcceptShared(new(code.Token, null), default);

        await using var reopened = database.Context();
        var publishedAgain = await new InvitationStore(reopened, owner).IssueShared(receiptId, default);
        Assert.Equal(code, publishedAgain);
        var replay = await new ReceiptStore(reopened, owner).CreateAsync(request);
        Assert.Equal(receiptId, replay.Id);
        Assert.Equal(guestCount, replay.Participants.Length);
        Assert.Equal("first_guest", replay.Participants[0].Name);
        Assert.Equal("Гость 113", replay.Participants[^1].Name);
    }

    [PostgresFact]
    public async Task OwnerDistributesForLocalParticipantsAndAClaimedSeatKeepsItsPortions()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Создатель" }, new UserEntity { Id = 202, Name = "Аня" });
        await db.SaveChangesAsync();
        var creation = new CreateReceiptRequest { RequestId = Guid.NewGuid(), Title = "Встреча" };
        var receipt = await database.Run(store => store.CreateOwnedAsync(creation), 101);
        var id = receipt.Id;
        var ownerId = Assert.Single(receipt.Participants).Id;
        LocalParticipantRequest Local(string name) => new() { Name = name, InstanceId = receipt.InstanceId, Revision = receipt.Revision };
        async Task<ReceiptDto> AddAsAdmin(string name)
        {
            await using var connection = database.Context();
            return await new ReceiptStore(connection, new TestUser(101, true)).AddLocalParticipantAsync(id, Local(name), default);
        }
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(store => store.AddLocalParticipantAsync(id, Local("Аня"), default), 101))).Status);
        receipt = await AddAsAdmin("  Аня  ");
        var anya = Assert.Single(receipt.Participants, person => person.IsLocal);
        Assert.Equal("Аня", anya.Name);
        var duplicate = await Assert.ThrowsAsync<ReceiptException>(() => AddAsAdmin("аНЯ"));
        Assert.Equal("PARTICIPANT_NAME_ALREADY_EXISTS", duplicate.Code);
        receipt = await AddAsAdmin("Ира");
        var ira = receipt.Participants.Single(p => p.Name == "Ира").Id;
        receipt = await database.Run(store => store.AddAsync(new ItemRequest
        {
            InstanceId = receipt.InstanceId, Revision = receipt.Revision, Name = "Вода", Amount = 60000, Quantity = 6, ByPortion = true
        }, receiptId: id), 101);
        var item = Assert.Single(receipt.Items).Id;
        Task<ReceiptDto> Allocate(long user, string participant, int count) => database.Run(store => store.SelectAsync(item, participant,
            new() { InstanceId = receipt.InstanceId, Revision = receipt.Revision, Selected = count > 0, Count = count }, receiptId: id), user);
        receipt = await Allocate(101, ownerId, 1);
        receipt = await database.Run(store => store.FinishAsync(id, Version(receipt)), 101);
        receipt = await Allocate(101, anya.Id, 2);
        receipt = await Allocate(101, ira, 3);
        receipt = await database.Run(store => store.ConfirmLocalParticipantAsync(id, anya.Id, Version(receipt), true, default), 101);
        Assert.True(receipt.Participants.Single(p => p.Id == anya.Id).Finished);

        var invite = await new InvitationStore(db, new TestUser(101)).IssueShared(id, default);
        var ordinaryGuest = new InvitationStore(db, new TestUser(202));
        Assert.Empty((await ordinaryGuest.PreviewShared(invite.Token, default)).LocalParticipants);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() =>
            ordinaryGuest.AcceptShared(new(invite.Token, null, anya.Id), default))).Status);
        var guest = new InvitationStore(db, new TestUser(202, true));
        Assert.Equal(new[] { anya.Id, ira }, (await guest.PreviewShared(invite.Token, default)).LocalParticipants.Select(p => p.Id));
        await guest.AcceptShared(new(invite.Token, null, anya.Id), default);
        receipt = await database.Run(store => store.ReadAsync(receiptId: id), 202);
        Assert.Equal(anya.Id, receipt.MyParticipantId);
        Assert.Equal(3, receipt.Participants.Length);
        var claimed = receipt.Participants.Single(p => p.Id == anya.Id);
        Assert.True(claimed.Joined);
        Assert.False(claimed.IsLocal);
        Assert.False(claimed.Finished);
        Assert.Equal(2, receipt.Items[0].Counts![anya.Id]);
        Assert.Equal(20000, receipt.Result.Totals[anya.Id]);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => Allocate(101, anya.Id, 1))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => Allocate(202, ira, 1))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store =>
            store.ConfirmLocalParticipantAsync(id, anya.Id, Version(receipt), true, default), 101))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store =>
            store.AddLocalParticipantAsync(id, Local("Лена"), default), 202))).Status);

        receipt = await Allocate(202, anya.Id, 1);
        receipt = await Allocate(101, ira, 4);
        receipt = await database.Run(store => store.ConfirmLocalParticipantAsync(id, ira, Version(receipt), true, default), 101);
        receipt = await database.Run(store => store.FinishAsync(id, Version(receipt)), 202);
        Assert.True(receipt.IsCompleted);
        Assert.Equal(40000, receipt.Result.Totals[ira]);
        var messages = await db.Messages.AsNoTracking().Where(message => message.ReceiptId == id).OrderBy(message => message.ChatId).ToArrayAsync();
        Assert.Equal(new long[] { 101, 202 }, messages.Select(message => message.ChatId));
        Assert.Equal(10000, SettlementMessages.Read(messages[1].Text).Amount);
        var replay = await database.Run(store => store.CreateOwnedAsync(creation), 101);
        Assert.Equal(3, replay.Participants.Length);
    }

    [PostgresFact]
    public async Task BrowserGuestReturnsToTheirSeatAndOwnerCanRemoveADuplicate()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        var owner = new TestUser(-1);
        var store = new ReceiptStore(db, owner);
        var receipt = await store.CreateOwnedAsync(new() { RequestId = Guid.NewGuid(), Title = "Встреча" });
        var token = (await new InvitationStore(db, owner).IssueShared(receipt.Id, default)).Token;
        var first = new TestUser(-2, IsGuest: true);
        var invite = new InvitationStore(db, first);
        Assert.Null((await invite.PreviewShared(token, default, anonymous: true)).JoinedReceiptId);
        await invite.AcceptShared(new(token, "Аня", NotificationChannel: "none"), default);
        await invite.AcceptShared(new(token, "Аня", NotificationChannel: "none"), default);
        var firstStore = new ReceiptStore(db, first);
        var firstSeat = (await firstStore.ReadAsync(receiptId: receipt.Id)).MyParticipantId;
        Assert.NotNull(firstSeat);
        Assert.Equal(receipt.Id, (await invite.PreviewShared(token, default)).JoinedReceiptId);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() =>
            firstStore.CreateOwnedAsync(new() { RequestId = Guid.NewGuid(), Title = "Гостевой счёт" }))).Status);

        var second = new TestUser(-3, IsGuest: true);
        await new InvitationStore(db, second).AcceptShared(new(token, "Аня", NotificationChannel: "none"), default);
        receipt = await store.ReadAsync(receiptId: receipt.Id);
        var duplicate = Assert.Single(receipt.Participants, person => person.Name == "Аня (2)");
        receipt = await store.RemoveParticipantAsync(receipt.Id, duplicate.Id, Version(receipt), default);
        Assert.Contains(receipt.Participants, person => person.Id == firstSeat);
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() =>
            new ReceiptStore(db, second).ReadAsync(receiptId: receipt.Id))).Status);
    }

    [PostgresFact]
    public async Task OneGuestCanClaimALocalSeatAndAnotherCanStillJoinUnderTheirOwnName()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Первый", Username = "first_guest" },
            new UserEntity { Id = 202, Name = "Второй", Username = "second_guest" });
        await db.SaveChangesAsync();
        var owner = new TestUser(-1);
        var store = new ReceiptStore(db, owner);
        var receipt = await store.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Встреча", Participants = ["Старое именное место"] });
        receipt = await new ReceiptStore(db, new TestUser(-1, true)).AddLocalParticipantAsync(receipt.Id,
            new() { InstanceId = receipt.InstanceId, Revision = receipt.Revision, Name = "Подготовленное место" }, default);
        var seat = Assert.Single(receipt.Participants, p => p.IsLocal);
        var token = (await new InvitationStore(db, owner).IssueShared(receipt.Id, default)).Token;
        Assert.Equal(seat.Id, Assert.Single((await new InvitationStore(db, new TestUser(101, true)).PreviewShared(token, default)).LocalParticipants).Id);

        var claims = await Task.WhenAll(TryClaim(101), TryClaim(202));
        Assert.Single(claims, result => result is null);
        Assert.Single(claims, result => result == "LOCAL_PARTICIPANT_UNAVAILABLE");
        var winner = claims[0] is null ? 101 : 202;
        var other = winner == 101 ? 202 : 101;
        await using var fresh = database.Context();
        Assert.Equal(receipt.Id, (await new InvitationStore(fresh, new TestUser(winner)).AcceptShared(new(token, null, seat.Id), default)).ReceiptId);
        var guest = new InvitationStore(fresh, new TestUser(other));
        Assert.Empty((await guest.PreviewShared(token, default)).LocalParticipants);
        await guest.AcceptShared(new(token, null), default);
        var joined = await database.Run(s => s.ReadAsync(receiptId: receipt.Id), other);
        Assert.NotEqual(seat.Id, joined.MyParticipantId);
        Assert.Equal(other == 101 ? "first_guest" : "second_guest", joined.Participants.Single(p => p.Id == joined.MyParticipantId).Name);

        async Task<string?> TryClaim(long user)
        {
            await using var connection = database.Context();
            try { await new InvitationStore(connection, new TestUser(user, true)).AcceptShared(new(token, null, seat.Id), default); }
            catch (ReceiptException error) when (error.Status == 409) { return error.Code; }
            return null;
        }
    }

    [PostgresFact]
    public async Task ConcurrentSharedJoinsWithSameNameAddOnlyOneParticipantAndCloseWithReceipt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Аня" },
            new GeneralExpenses.Api.Data.UserEntity { Id = 202, Name = "Борис" });
        await db.SaveChangesAsync();
        var owner = new TestUser(-1, true);
        var store = new ReceiptStore(db, owner);
        var receipt = await store.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Кофе", Participants = [] });
        var code = await new InvitationStore(db, owner).IssueShared(receipt.Id, default);
        var joins = await Task.WhenAll(TryJoin(101, "Аня"), TryJoin(202, " АНЯ "));
        Assert.Single(joins, result => result);
        var winner = joins[0] ? 101 : 202;
        var other = joins[0] ? 202 : 101;
        receipt = await database.Run(s => s.ReadAsync(receiptId: receipt.Id));
        var person = Assert.Single(receipt.Participants);
        receipt = await database.Run(s => s.AddAsync(Item(receipt, "Кофе", 30000), receiptId: receipt.Id));
        receipt = await database.Run(s => s.SelectAsync(receipt.Items[0].Id, person.Id,
            new() { InstanceId = receipt.InstanceId, Revision = receipt.Revision, AdminMode = true, Selected = true }, receiptId: receipt.Id));
        receipt = await database.Run(s => s.AdminConfirmAsync(receipt.Id, null, Version(receipt), true));
        Assert.True(receipt.IsCompleted);
        await using var reopened = database.Context();
        var outsider = new InvitationStore(reopened, new TestUser(other));
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            outsider.AcceptShared(new(code.Token, "Борис"), default))).Status);
        var member = new InvitationStore(reopened, new TestUser(winner));
        Assert.Equal(receipt.Id, (await member.PreviewShared(code.Token, default)).JoinedReceiptId);

        async Task<bool> TryJoin(long id, string name)
        {
            await using var concurrent = database.Context();
            try
            {
                await new InvitationStore(concurrent, new TestUser(id)).AcceptShared(new(code.Token, name), default);
                return true;
            }
            catch (ReceiptException e) when (e.Status == 409) { return false; }
        }
    }

    [PostgresFact]
    public async Task SharedStartOpensNameFormBeforeCreatingAnyParticipant()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        var code = await new InvitationStore(db, new TestUser(-1)).IssueShared("demo", default);
        var telegram = new ChatTransport("/start join_" + code.Token);
        var services = new ServiceCollection();
        services.AddScoped(_ => database.Context());
        services.AddScoped<ICurrentUser>(_ => new TestUser(0));
        services.AddScoped<InvitationStore>();
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => telegram);
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = "test-only", ["Telegram:MiniAppUrl"] = "https://app.example/"
        }).Build();
        using var bot = new TelegramChatBot(provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<TelegramChatBot>.Instance);
        await bot.StartAsync(default);
        try { await telegram.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await bot.StopAsync(default); }
        Assert.Equal(3, telegram.Replies.Count);
        foreach (var reply in telegram.Replies)
        {
            var button = reply.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal("Присоединиться к счёту", button.GetProperty("text").GetString());
            Assert.Equal("https://app.example/?join=" + code.Token, button.GetProperty("web_app").GetProperty("url").GetString());
        }
        Assert.Equal(2, await db.Users.CountAsync(u => u.Id > 0 &&
            u.WriteAccess == GeneralExpenses.Api.Data.TelegramWriteAccess.Allowed));
        Assert.Equal(0, (await database.Run(s => s.ReadAsync())).Revision);
    }

    [PostgresFact]
    public async Task OnlyOwnerCanPrepareActiveInvitationForPrivateUserChats()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.Add(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Автор" });
        await db.SaveChangesAsync();
        var owner = new TestUser(101);
        var receipt = await new ReceiptStore(db, owner).CreateAsync(new()
            { RequestId = Guid.NewGuid(), Title = "Кофе", Participants = ["Аня"] });
        var invites = new InvitationStore(db, owner);
        var code = await invites.Issue(receipt.Id, receipt.Participants.Single().Id, default);
        var guest = new InvitationStore(db, new TestUser(202));
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() => guest.ReadForSharing(code.Token, default))).Status);

        var transport = new PrepareTransport();
        var services = new ServiceCollection();
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => transport);
        using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Telegram:BotToken"] = "test-only" }).Build();
        var share = new TelegramInvitationShare(provider.GetRequiredService<IHttpClientFactory>(), config, owner);
        var invitation = await invites.ReadForSharing(code.Token, default);
        Assert.Equal("prepared-id", (await share.Prepare(code.Token, invitation, default)).Id);
        var body = transport.Payload;
        Assert.Equal(101, body.GetProperty("user_id").GetInt64());
        Assert.True(body.GetProperty("allow_user_chats").GetBoolean());
        foreach (var flag in new[] { "allow_bot_chats", "allow_group_chats", "allow_channel_chats" })
            Assert.False(body.GetProperty(flag).GetBoolean());
        var result = body.GetProperty("result");
        Assert.Contains("Кофе", result.GetProperty("input_message_content").GetProperty("message_text").GetString());
        Assert.Equal("https://t.me/porovnu_expenses_bot?start=invite_" + code.Token,
            result.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0].GetProperty("url").GetString());
        Assert.Equal(invitation, await invites.ReadForSharing(code.Token, default));
        await invites.Issue(receipt.Id, receipt.Participants.Single().Id, default);
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() => invites.ReadForSharing(code.Token, default))).Status);
    }

    private sealed class PrepareTransport(bool rejectPhoto = false) : HttpMessageHandler
    {
        public JsonElement Payload { get; private set; }
        public List<JsonElement> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/savePreparedInlineMessage", request.RequestUri!.AbsolutePath);
            Payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Calls.Add(Payload);
            if (rejectPhoto && Payload.GetProperty("result").GetProperty("type").GetString() == "photo")
                return new(HttpStatusCode.BadRequest);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true, result = new { id = "prepared-id" } }) };
        }
    }

    [PostgresFact]
    public async Task StartInPrivateChatAddsReceiptBeforeFirstMiniAppLogin()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        var code = await new InvitationStore(db, new TestUser(-1)).Issue("demo", "anya", default);
        var telegram = new ChatTransport("/start invite_" + code.Token);
        var services = new ServiceCollection();
        services.AddScoped(_ => database.Context());
        services.AddScoped<ICurrentUser>(_ => new CurrentUser(new Microsoft.AspNetCore.Http.HttpContextAccessor(), new ConfigurationBuilder().Build()));
        services.AddScoped<InvitationStore>();
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => telegram);
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = "test-only", ["Telegram:MiniAppUrl"] = "https://app.example/"
        }).Build();
        using var bot = new TelegramChatBot(provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<TelegramChatBot>.Instance);
        await bot.StartAsync(default);
        try { await telegram.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await bot.StopAsync(default); }
        Assert.Equal(3, telegram.Replies.Count); // Групповой /start проигнорирован.
        foreach (var reply in telegram.Replies.Take(2))
        {
            Assert.Equal(101, reply.GetProperty("chat_id").GetInt64());
            Assert.Contains("Ужин с друзьями", reply.GetProperty("text").GetString());
            var button = reply.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal("Открыть чек", button.GetProperty("text").GetString());
            Assert.Equal("https://app.example/?receipt=demo", button.GetProperty("web_app").GetProperty("url").GetString());
        }
        Assert.DoesNotContain("Ужин с друзьями", telegram.Replies[2].GetProperty("text").GetString());
        Assert.True(await db.Users.AnyAsync(u => u.Id == 202 &&
            u.WriteAccess == GeneralExpenses.Api.Data.TelegramWriteAccess.Allowed));
        var receipt = await database.Run(s => s.ReadAsync(), 101);
        Assert.Equal("anya", receipt.MyParticipantId);
        Assert.Equal(1, receipt.Revision);
    }

    [PostgresFact]
    public async Task AdminCanRecoverCombinedSettlementFromPrivateChat()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.Add(new GeneralExpenses.Api.Data.UserEntity { Id = 101, Name = "Автор", Username = "owner" });
        await db.SaveChangesAsync();
        var admin = new ReceiptStore(db, new TestUser(101, true));
        var receipt = await admin.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Вечер",
            Participants = ["Автор", "Аня", "Ира", "Борис", "Даша", "Рома"] });
        receipt = await admin.IdentifyOwnerAsync(receipt.Id, receipt.Participants[0].Id);
        receipt = await admin.AddAsync(Item(receipt, "Ужин", 60000), receiptId: receipt.Id);
        receipt = await admin.SelectAsync(receipt.Items[0].Id, receipt.Participants[1].Id,
            Select(receipt), receiptId: receipt.Id);
        receipt = await admin.AdminConfirmAsync(receipt.Id, null, Version(receipt), true);
        Assert.True(receipt.IsCompleted);
        Assert.True(receipt.CanRequestAdminSettlement);
        var message = await db.Messages.SingleAsync();
        Assert.Equal(101, message.ChatId);
        Assert.Null(message.OwnerLink);
        Assert.Equal(SettlementMessages.SummaryFormat, message.ParseMode);
        var summary = SettlementMessages.ReadSummary(message.Text);
        Assert.Contains(summary.Sections, section => section.Participant == "Аня" && section.Amount == 60000);
        Assert.Contains(summary.Sections, section => section.Participant == "Рома" && section.Amount == 0);
        var ownSeat = receipt.Participants[0].Id;
        var guestSeat = receipt.Participants[1].Id;
        var delivery = await admin.ReadAdminDeliveryAsync(receipt.Id, default);
        Assert.Equal(new ReceiptDeliveryStatus("pending", IsSummary: true), delivery.Participants[ownSeat]);
        Assert.Equal("unlinked", delivery.Participants[guestSeat].Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() =>
            new ReceiptStore(db, new TestUser(101)).ReadAdminDeliveryAsync(receipt.Id, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() =>
            new ReceiptStore(db, new TestUser(202, true)).ReadAdminDeliveryAsync(receipt.Id, default))).Status);
        var telegram = new ChatTransport("/start settlement_" + receipt.Id);
        var services = new ServiceCollection();
        services.AddScoped(_ => database.Context());
        services.AddScoped<ICurrentUser>(_ => new TestUser(0));
        services.AddScoped<ReceiptStore>();
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => telegram);
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = "test-only", ["Telegram:MiniAppUrl"] = "https://app.example/"
        }).Build();
        using var rejectedClient = new HttpClient(new RejectedSettlement()) { BaseAddress = new Uri("https://test.invalid/") };
        using var worker = new SettlementSender(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>(), config, NullLogger<SettlementSender>.Instance);
        Assert.True(await worker.DeliverNext(db, rejectedClient, default));
        Assert.Empty(await db.Messages.ToArrayAsync());
        Assert.Equal("failed", (await admin.ReadAdminDeliveryAsync(receipt.Id, default)).Participants[ownSeat].Status);
        Assert.True((await admin.ReadAsync(receiptId: receipt.Id)).IsPaid);
        Assert.True(Assert.Single(await admin.ListAsync()).IsPaid);

        using var bot = new TelegramChatBot(provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<TelegramChatBot>.Instance);
        await bot.StartAsync(default);
        try { await telegram.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await bot.StopAsync(default); }

        Assert.Equal(3, telegram.Replies.Count);
        foreach (var reply in telegram.Replies.Take(2))
        {
            Assert.Equal(101, reply.GetProperty("chat_id").GetInt64());
            var html = reply.GetProperty("rich_message").GetProperty("html").GetString();
            Assert.Equal(SettlementMessages.Render(summary, rich: true), html);
            Assert.Contains("<h1>600,00 ₽</h1>", html);
            Assert.Contains("<table bordered striped compact>", html);
            Assert.False(reply.TryGetProperty("reply_markup", out _));
        }
        Assert.Equal(202, telegram.Replies[2].GetProperty("chat_id").GetInt64());
        Assert.Equal("Сводка по этому счёту недоступна.", telegram.Replies[2].GetProperty("text").GetString());
        Assert.Empty(await db.Messages.ToArrayAsync());
    }

    private sealed class RejectedSettlement : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
    }

    // Подменяем только сеть Telegram. Бот, транзакции и список счетов настоящие.
    private sealed class ChatTransport(string command) : HttpMessageHandler
    {
        public List<JsonElement> Replies { get; } = [];
        public TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (request.RequestUri!.Segments[^1] is "sendMessage" or "sendRichMessage")
            {
                Replies.Add(body);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
            }
            if (body.GetProperty("offset").GetInt64() == 0)
            {
                var updates = new[] { (1, 101, "group"), (2, 101, "private"), (3, 101, "private"), (4, 202, "private") };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                    ok = true, result = updates.Select(u => new {
                        update_id = u.Item1, message = new {
                            text = command, chat = new { id = u.Item2, type = u.Item3 },
                            from = new { id = u.Item2, first_name = "Тест", is_bot = false }
                        }
                    })
                }) };
            }
            if (body.GetProperty("offset").GetInt64() == 5) Acknowledged.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        }
    }
}
