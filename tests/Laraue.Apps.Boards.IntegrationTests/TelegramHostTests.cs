using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.TelegramServices.Services.Search;
using Laraue.Telegram.NET.Testing;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.InlineQueryResults;
using Telegram.Bot.Types.ReplyMarkups;
using User = Telegram.Bot.Types.User;

namespace Laraue.Apps.Boards.IntegrationTests;

public class TelegramHostTests : TelegramIntegrationTest
{
    [Fact]
    public async Task HandleLink_ShouldRejectNonAdmin_WhenUserIsNotGroupAdmin()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "/link",
                Chat = GroupChat,
            }
        });

        // Non-admin must be rejected with the "admin required" notice, never reaching the
        // organization picker.
        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("User should be group admin", request.Text);
    }

    [Theory]
    [InlineData("ru", "Пользователь должен быть администратором группы")]
    [InlineData("en", "User should be group admin")]
    [InlineData("de", "User should be group admin")]
    [InlineData(null, "User should be group admin")]
    public async Task HandleLink_ShouldReplyInTelegramLanguage_WhenLanguageIsAvailable(
        string? languageCode,
        string expectedText)
    {
        using var host = GetTelegramTestHost();
        var user = MemberUser;
        user.LanguageCode = languageCode;

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = user,
                Id = 1,
                Text = "/link",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(expectedText, request.Text);
    }

    [Fact]
    public async Task HandleLink_ShouldFollowCurrentTelegramLanguage_WhenItChangedAfterSignUp()
    {
        using var host = GetTelegramTestHost();
        var user = MemberUser;

        // The first update signs the user up in Russian; the next one comes from an English app.
        user.LanguageCode = "ru";
        await host.SendUpdateAsync(new Update
        {
            Message = new Message { From = user, Id = 1, Text = "/link", Chat = GroupChat }
        });
        user.LanguageCode = "en";
        await host.SendUpdateAsync(new Update
        {
            Message = new Message { From = user, Id = 2, Text = "/link", Chat = GroupChat }
        });

        var replies = host.Requests()
            .OfType<SendMessageRequest>()
            .Select(x => x.Text)
            .ToArray();
        Assert.Equal(
            ["Пользователь должен быть администратором группы", "User should be group admin"],
            replies);
    }

    [Fact]
    public async Task HandleLink_ShouldShowOrganizationPicker_WhenAdminAndNoExistingLink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        // Non-personal organization owner gets AdminAccessLevel.All, which includes the
        // LinkChats flag the picker filters on — see OrganizationDefaults.GetNewOrganizationEntity.
        var organization = await testScope.InitializeOrganization(userId);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/link",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Choose organization:", request.Text);

        var markup = Assert.IsType<InlineKeyboardMarkup>(request.ReplyMarkup);
        var rows = markup.InlineKeyboard.ToList();

        // One row per linkable organization, plus the trailing Cancel row.
        Assert.Equal(2, rows.Count);
        var orgButton = Assert.Single(rows[0]);
        Assert.Equal($"🏢 {organization.Name}", orgButton.Text);
        Assert.Equal($"/link/organization/{organization.Id}", orgButton.CallbackData);

        var cancelButton = Assert.Single(rows[1]);
        Assert.Equal("✖ Cancel", cancelButton.Text);
    }

    [Fact]
    public async Task HandleLink_ShouldShowOrganizationPicker_WhenCommandHasBotUsernameSuffix()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);

        // Telegram appends "@botusername" to commands sent in groups with more than one bot -
        // the route must still match, not just the bare "/link".
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/link@ai_saved_mesages_bot",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Choose organization:", request.Text);
    }

    [Fact]
    public async Task HandleLink_ShouldShowSettingsMenu_WhenChatAlreadyLinked()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = GroupChat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/link",
                Chat = GroupChat,
            }
        });

        // Repeating /link on an already-linked chat shows its settings, not the organization picker. The default
        // epic is the backlog, so its status is omitted from the destination string. A seeded chat has the
        // columns' defaults: every message, reaction.
        var space = organization.GetSpace(0);
        var epic = organization.GetEpic(0, 0);
        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            $"This chat saves to\n{organization.Name} → {space.Name} → {epic.Name}\n\nSaving: every message\nConfirmation: a 👍 reaction",
            request.Text.ReplaceLineEndings("\n"));

        // Each setting's button offers the value it would switch to.
        var rows = Assert.IsType<InlineKeyboardMarkup>(request.ReplyMarkup).InlineKeyboard
            .Select(row => Assert.Single(row))
            .Select(button => (button.Text, button.CallbackData))
            .ToList();
        Assert.Equal(
            [
                ("✋ Save only via /save", "/link/settings/save-mode/1"),
                ("🔗 Confirm with the card link", "/link/settings/reply-mode/1"),
                ("📍 Change destination", "/link/destination"),
                ("📖 Which to choose?", null),
                ("Unlink", "/link/unlink"),
                ("✖ Cancel", "/close-callback"),
            ],
            rows);
    }

    [Fact]
    public async Task LinkFlow_ShouldWalkOrgSpaceEpicStatus_AndPersistLink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        // Not calling AddStatus: any non-default space auto-seeds each of its epics with one
        // status named "New" (see OrganizationDefaults.GetNewStatusEntity), so leaving Sprint
        // 1's statuses unset keeps it at exactly that one status.
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddSpace(userId, "AAA", s => s
                .AddEpic(userId, e => e.WithName("Sprint 1"))));

        var defaultSpace = organization.GetSpace(0);
        var space = organization.GetSpace(1);
        // A non-first space gets an auto-created default "Backlog" epic (index 0) in addition
        // to whatever's added explicitly — see OrganizationInitializer.Initialize().
        var backlogEpic = organization.GetEpic(1, 0);
        var epic = organization.GetEpic(1, 1);
        var status = organization.GetStatus(1, 1, 0);

        const int messageId = 42;
        const long chatId = 777;
        var chat = new Chat { Id = chatId, Type = ChatType.Group, Title = "Test Group" };

        var organizationSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/organization/{organization.Id}");

        // GetAvailableSpaces returns every space the user can see in the organization, so the
        // pre-existing default space is listed alongside the one added for this test. It has
        // no ORDER BY, so — like InlineSearch_ShouldResolveSpaceToken_ForAllCases elsewhere in
        // this file — match the two space rows by content rather than assuming a position.
        organizationSelected.CheckMessage($"Choose a space in {organization.Name}:");
        var spaceMarkup = Assert.IsType<InlineKeyboardMarkup>(organizationSelected.ReplyMarkup);
        var spaceRows = spaceMarkup.InlineKeyboard.ToList();
        Assert.Equal(6, spaceRows.Count);
        var spaceButtons = spaceRows.Take(2).Select(Assert.Single).ToList();
        Assert.Contains(spaceButtons, btn => btn.Text == $"🗂️ {defaultSpace.Name}" && btn.CallbackData == $"/link/space/{defaultSpace.Id}");
        Assert.Contains(spaceButtons, btn => btn.Text == $"🗂️ {space.Name}" && btn.CallbackData == $"/link/space/{space.Id}");
        // BRD-365: the organization alone can be the destination - space, epic and status asked each time.
        Assert.Equal("❓ Ask for the space each time", Assert.Single(spaceRows[2]).Text);
        Assert.Equal($"/link/each-time/0/{organization.Id}", Assert.Single(spaceRows[2]).CallbackData);
        // BRD-377: what each choice means, in the docs.
        Assert.Equal("📖 Which to choose?", Assert.Single(spaceRows[3]).Text);
        Assert.Equal(
            "https://boards.example.com/documentation/integrations/telegram-chat-settings#destination",
            Assert.Single(spaceRows[3]).Url);
        Assert.Equal("← Back", Assert.Single(spaceRows[4]).Text);
        Assert.Equal("/link/back", Assert.Single(spaceRows[4]).CallbackData);
        Assert.Equal("✖ Cancel", Assert.Single(spaceRows[5]).Text);
        Assert.Equal("/close-callback", Assert.Single(spaceRows[5]).CallbackData);

        var spaceSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/space/{space.Id}");

        // Epics are ordered default-first (see HandleSpaceSelected), so the auto backlog
        // epic's row precedes the explicitly-added one.
        spaceSelected.CheckMessage($"Choose an epic in {organization.Name} → {space.Name}:");
        spaceSelected.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert($"📥 {backlogEpic.Name}", $"/link/epic/{backlogEpic.Id}")])
            .HasButtonsRow([new ButtonAssert($"📋 {epic.Name}", $"/link/epic/{epic.Id}")])
            .HasButtonsRow([new ButtonAssert("❓ Ask for the epic each time", $"/link/each-time/1/{space.Id}")])
            .HasButtonsRow([new ButtonAssert("📖 Which to choose?", null)])
            .HasButtonsRow([new ButtonAssert("← Back", $"/link/organization/{organization.Id}")])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));

        var epicSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/epic/{epic.Id}");

        epicSelected.CheckMessage($"Choose a status in {organization.Name} → {space.Name} → {epic.Name}:");
        epicSelected.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert($"🏷️ {status.Name}", $"/link/status/{status.Id}")])
            .HasButtonsRow([new ButtonAssert("❓ Ask for the status each time", $"/link/each-time/2/{epic.Id}")])
            .HasButtonsRow([new ButtonAssert("📖 Which to choose?", null)])
            .HasButtonsRow([new ButtonAssert("← Back", $"/link/space/{space.Id}")])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));

        var statusSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/status/{status.Id}");

        // Nothing is persisted yet — status selection leads to a save-mode picker, not an
        // immediate link.
        // The question names no destination - picked a step ago, and shown again when linked.
        Assert.StartsWith("Choose how the bot should save messages:", statusSelected.Text);
        Assert.Contains("Every message is great for solo chats.", statusSelected.Text);
        Assert.Contains("Only via /save works better for chats with different members.", statusSelected.Text);
        statusSelected.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert("💬 Every message", $"/link/save-mode/3/{status.Id}/0")])
            .HasButtonsRow([new ButtonAssert("✋ Only via /save", $"/link/save-mode/3/{status.Id}/1")])
            .HasButtonsRow([new ButtonAssert("📖 Which to choose?", null)])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.LinkedTelegramChats.ToListAsyncLinqToDB());

        var saveModeSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/save-mode/3/{status.Id}/1");

        // The save mode alone doesn't link yet: the bot asks how to confirm a saved message.
        Assert.StartsWith("How should the bot confirm a saved message?", saveModeSelected.Text);
        saveModeSelected.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert("🔗 Reply with the card link", $"/link/reply-mode/3/{status.Id}/1/1")])
            .HasButtonsRow([new ButtonAssert("👍 React with an emoji", $"/link/reply-mode/3/{status.Id}/1/0")])
            .HasButtonsRow([new ButtonAssert("📖 Which to choose?", null)])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));
        Assert.Empty(await db.LinkedTelegramChats.ToListAsyncLinqToDB());

        var replyModeSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/reply-mode/3/{status.Id}/1/0");

        Assert.Contains(organization.Name, replyModeSelected.Text);
        Assert.Contains(space.Name, replyModeSelected.Text);
        Assert.Contains(epic.Name, replyModeSelected.Text);
        Assert.Contains(status.Name, replyModeSelected.Text);
        Assert.Contains("Reply to a message and send /save to turn it into a card.", replyModeSelected.Text);

        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(chatId, linkedChat.ExternalChatId);
        Assert.Equal(organization.Id, linkedChat.OrganizationId);
        Assert.Equal(LinkDestinationType.Status, linkedChat.DestinationType);
        Assert.Equal(status.Id, linkedChat.DestinationId);
        Assert.Equal(userId, linkedChat.OwnerId);
        Assert.Equal("Test Group", linkedChat.Title);
        Assert.Equal(SaveMode.BotMentionedMessages, linkedChat.SaveMode);
        // What the user picked, not derived from the save mode.
        Assert.Equal(ReplyMode.Reaction, linkedChat.ReplyMode);
        Assert.NotNull(linkedChat.LinkedAt);
    }

    [Fact]
    public async Task LinkFlow_ShouldSkipStatusStep_WhenEpicIsDefaultBacklog()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);

        var space = organization.GetSpace(0);
        var epic = organization.GetEpic(0, 0); // default/backlog epic
        var status = organization.GetStatus(0, 0, 0);

        const int messageId = 42;
        const long chatId = 777;
        var chat = new Chat { Id = chatId, Type = ChatType.Group };

        var epicSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/epic/{epic.Id}");

        // Selecting the default/backlog epic skips straight to the save-mode picker for its
        // sole status instead of showing a status picker.
        // Straight to the save mode: its buttons carry the backlog's single status.
        Assert.StartsWith("Choose how the bot should save messages:", epicSelected.Text);
        epicSelected.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert("💬 Every message", $"/link/save-mode/3/{status.Id}/0")])
            .HasButtonsRow([new ButtonAssert("✋ Only via /save", $"/link/save-mode/3/{status.Id}/1")])
            .HasButtonsRow([new ButtonAssert("📖 Which to choose?", null)])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/save-mode/3/{status.Id}/0");

        var replyModeSelected = await host.SendCallbackAsync(
            AdminUser,
            chat,
            messageId,
            $"/link/reply-mode/3/{status.Id}/0/1");

        Assert.Contains("Every message sent here will be added as a card.", replyModeSelected.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(organization.Id, linkedChat.OrganizationId);
        Assert.Equal(LinkDestinationType.Status, linkedChat.DestinationType);
        Assert.Equal(status.Id, linkedChat.DestinationId);
        Assert.Equal(SaveMode.EachMessage, linkedChat.SaveMode);
        Assert.Equal(ReplyMode.IssueLink, linkedChat.ReplyMode);
    }

    [Fact]
    public async Task LinkFlow_ShouldRejectOrganizationCallback_WhenUserLacksLinkChatsPermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser();
        var adminUserId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        // AdminUser is a Telegram group admin (per FakeGroupChatAdminService) but only has
        // read access to this organization — not the LinkChats admin flag the org picker
        // filters by. Regression test for a bug where the callback's organizationId route
        // parameter wasn't checked against that same flag.
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(adminUserId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = $"/link/organization/{organization.Id}",
            }
        });

        // The framework answers every handled callback a second time with a blank
        // AnswerCallbackQuery to clear Telegram's loading spinner, so there are always two —
        // take the first (ours).
        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.Equal("User should be group admin", request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleLink_ShouldOfferOrganization_WhenAdminGrantedLinkChatsToMember()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId));

        // The same core call the member permissions page makes (AdminOrganizationsService).
        var scope = host.CreateScope();
        await scope.ServiceProvider
            .GetRequiredService<ICoreOrganizationsService>()
            .SetUserPermissions(
                organization.Users!.Single(x => x.UserId == memberId).Id,
                new UserPermissions { Admin = AdminAccessLevel.LinkChats },
                CancellationToken.None);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/link",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Choose organization:", request.Text);

        var markup = Assert.IsType<InlineKeyboardMarkup>(request.ReplyMarkup);
        var orgButton = Assert.Single(markup.InlineKeyboard.First());
        Assert.Equal($"/link/organization/{organization.Id}", orgButton.CallbackData);
    }

    // Note: HandleOrganizationSelected checks IsAllowedToLink (which requires the org to
    // exist and be linkable) before fetching the organization, so its own "not found" branch
    // is unreachable through a stale/tampered id alone — that path is already covered by
    // LinkFlow_ShouldRejectOrganizationCallback_WhenUserLacksLinkChatsPermission above. The
    // other three steps fetch first, so their not-found branches are directly reachable below.

    [Fact]
    public async Task HandleSpaceSelected_ShouldAnswerNotFound_WhenSpaceWasDeleted()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/space/999999",
            }
        });

        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.True(request.ShowAlert);
        Assert.Equal(
            "This item no longer exists — it may have been renamed, moved or deleted. Please start over with /link.",
            request.Text);
    }

    [Fact]
    public async Task HandleEpicSelected_ShouldAnswerNotFound_WhenEpicWasDeleted()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/epic/999999",
            }
        });

        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.True(request.ShowAlert);
        Assert.Equal(
            "This item no longer exists — it may have been renamed, moved or deleted. Please start over with /link.",
            request.Text);
    }

    [Fact]
    public async Task HandleStatusSelected_ShouldAnswerNotFound_WhenStatusWasDeleted()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/status/999999",
            }
        });

        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.True(request.ShowAlert);
        Assert.Equal(
            "This item no longer exists — it may have been renamed, moved or deleted. Please start over with /link.",
            request.Text);
    }

    [Fact]
    public async Task HandleSaveModeSelected_ShouldAnswerNotFound_WhenStatusWasDeleted()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/save-mode/3/999999/0",
            }
        });

        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.True(request.ShowAlert);
        Assert.Equal(
            "This item no longer exists — it may have been renamed, moved or deleted. Please start over with /link.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        // AdminUser's own registration auto-creates a LinkedTelegramChat for their private
        // chat (unrelated to this test); assert specifically that the *group* chat being
        // linked here got no row out of the not-found callback.
        Assert.DoesNotContain(
            await db.LinkedTelegramChats.ToListAsyncLinqToDB(),
            x => x.ExternalChatId == chat.Id);
    }

    [Fact]
    public async Task HandleUnlinkCommand_ShouldNotify_WhenChatIsNotLinked()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/unlink",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This chat is not linked to any organization or space yet. Use /link to link it.", request.Text);
    }

    [Fact]
    public async Task HandleUnlinkCommand_ShouldSoftDeleteLink_WhenChatIsLinked()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = GroupChat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/unlink",
                Chat = GroupChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This chat is no longer linked to any organization or space.", request.Text);

        // The row is kept — not deleted — so a future card referencing it stays valid; only
        // UnlinkedAt marks the link as no longer active.
        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(GroupChat.Id, linkedChat.ExternalChatId);
        Assert.NotNull(linkedChat.UnlinkedAt);
    }

    [Fact]
    public async Task HandleUnlinkCallback_ShouldSoftDeleteLink_WhenAuthorized()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/unlink",
            }
        });

        var request = host.Requests().Single<EditMessageTextRequest>();
        Assert.Equal("This chat is no longer linked to any organization or space.", request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(chat.Id, linkedChat.ExternalChatId);
        Assert.NotNull(linkedChat.UnlinkedAt);
    }

    [Fact]
    public async Task LinkFlow_ShouldReuseAndReactivateSameRow_WhenRelinkingAfterUnlink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            LinkedAt = DateTime.UtcNow,
            UnlinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // Re-linking a previously-unlinked chat mutates that same row back to active — there's
        // only ever one LinkedTelegramChats row per external chat. Linking happens only after the
        // save-mode and reply-mode pickers, so drive every step.
        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/status/{status.Id}");

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/save-mode/3/{status.Id}/0");

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/reply-mode/3/{status.Id}/0/0");

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(chat.Id, linkedChat.ExternalChatId);
        Assert.Null(linkedChat.UnlinkedAt);
    }

    [Fact]
    public async Task HandleUnlinkCallback_ShouldAnswerNotFound_WhenLinkWasRemovedConcurrently()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/unlink",
            }
        });

        var request = host.Requests().First<AnswerCallbackQueryRequest>();
        Assert.True(request.ShowAlert);
        Assert.Equal(
            "This item no longer exists — it may have been renamed, moved or deleted. Please start over with /link.",
            request.Text);
    }

    [Fact]
    public async Task HandleBackToOrganizations_ShouldEditToOrganizationPicker_WhenNotLinked()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 42, Chat = chat },
                Data = "/link/back",
            }
        });

        var request = host.Requests().Single<EditMessageTextRequest>();
        Assert.Equal("Choose organization:", request.Text);
        request.CheckButtonsSequentially(b => b
            .HasButtonsRow([new ButtonAssert($"🏢 {organization.Name}", $"/link/organization/{organization.Id}")])
            .HasButtonsRow([new ButtonAssert("✖ Cancel", "/close-callback")]));
    }

    [Fact]
    public async Task HandleSave_ShouldCreateCardFromRepliedMessage_WhenBotMentionedModeAndBareCommand()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 777, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // Recorded, but BotMentionedMessages mode means no card yet.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 5,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat },
            }
        });

        // /save replies with a link instead of a reaction - everyone in the chat already saw
        // the command, so a bare emoji on the original message wouldn't be enough context.
        var replyRequest = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(5, replyRequest.ReplyParameters!.MessageId);
        var markup = Assert.IsType<InlineKeyboardMarkup>(replyRequest.ReplyMarkup);
        var button = Assert.Single(Assert.Single(markup.InlineKeyboard));
        Assert.Equal("🔗 Open issue", button.Text);

        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Hello world", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task FirstMessage_ShouldSignUpWithTelegramHintDone_WhenSenderIsNew()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy milk",
                Chat = new Chat { Id = DefaultUser.Id, Type = ChatType.Private },
            }
        });

        var db = testScope.Database;
        var user = await db.Users.AsNoTracking().SingleAsync(x => x.TelegramId == DefaultUser.Id);
        Assert.Equal(SignUpVia.Bot, user.SignUpVia);

        // The user already does what the Telegram hint teaches (BRD-398), so it's created done.
        var telegramCardCategory = await db.IssueOnboardingHints
            .Where(x => x.Hint == OnboardingHint.Telegram && x.Issue!.OwnerId == user.Id)
            .Select(x => x.Issue!.Status!.Category)
            .SingleAsync();
        Assert.Equal(StatusCategory.Completed, telegramCardCategory);

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Buy milk", issue.Title);
    }

    [Fact]
    public async Task HandleSave_ShouldSetTitleDirectly_WhenSaveCommandHasTrailingText()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 778, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 5,
                Text = "Original text",
                Chat = chat,
            }
        });

        // The text after /save is the title - no AI involved.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save My own title",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat },
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Original text", issue.Content);
        Assert.Equal("My own title", issue.Title);
        Assert.True(issue.IsTitleSetExplicitly);
        var summarizer = Mock.Get(host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>());
        summarizer.Verify(
            x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        summarizer.Verify(x => x.GenerateTitleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleSave_ShouldTakeTheTitleFromTheFirstLine_WhenCommandIsBare()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = 901, Type = ChatType.Group };
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "## Fix login retry. It fails on the second attempt\nNeed logs please",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 2, Text = "/save", Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        // No AI: the title is the first sentence and the text after it is saved as written.
        Assert.Equal("It fails on the second attempt\nNeed logs please", issue.Content);
        Assert.Equal("## Fix login retry", issue.Title);
        Assert.False(issue.IsTitleSetExplicitly);
        var summarizer = Mock.Get(host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>());
        summarizer.Verify(
            x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        summarizer.Verify(x => x.GenerateTitleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleSave_ShouldTakeTitleAsTyped_WhenTextLooksLikeMarkdown()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = 902, Type = ChatType.Group };
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message { From = AdminUser, Id = 1, Text = "***", Chat = chat }
        });
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 2, Text = "/save", Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        // A title shows no markdown, so the text is taken as written.
        var issue = Assert.Single(await host.CreateScope().GetDatabaseContext().Issues.ToListAsyncLinqToDB());
        Assert.Equal("***", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task HandleSave_ShouldAskForTitle_WhenMessageHasOnlyAnAttachmentAndNoTitle()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = 904, Type = ChatType.Group };
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 1, Chat = chat,
                Photo =
                [
                    new PhotoSize { FileId = "preview1", FileUniqueId = "previewUnique1" },
                    new PhotoSize { FileId = "file1", FileUniqueId = "fileUnique1" },
                ],
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 2, Text = "/save", Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });
        Assert.Equal(
            "There's no text to make a title from - set one yourself: reply with /save and the title, e.g. /save Fix login bug.",
            host.Requests().Single<SendMessageRequest>().Text);
        Assert.Empty(await host.CreateScope().GetDatabaseContext().Issues.ToListAsyncLinqToDB());

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 3, Text = "/save Screenshot of the bug", Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Screenshot of the bug", issue.Title);
        Assert.Null(issue.Content);
        Assert.NotEmpty(await db.IssueAttachments.ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleAiSave_ShouldKeepGivenTitleAndRewriteText_WhenCommandHasTrailingText()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = 905, Type = ChatType.Group };
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message { From = AdminUser, Id = 1, Text = "messy notes about login", Chat = chat }
        });
        Mock.Get(host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>())
            .Setup(x => x.SummarizeAsync("messy notes about login", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiSummarizationResult(null, "- Login notes, tidied", InputTokensCount: 5, OutputTokensCount: 5));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser, Id = 2, Text = "/aisave My own title", Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("- Login notes, tidied", issue.Content);
        Assert.Equal("My own title", issue.Title);
        Assert.True(issue.IsTitleSetExplicitly);
    }

    [Fact]
    public async Task HandleSave_ShouldStripBotMention_WhenCommandHasBotUsernameSuffix()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 782, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 5,
                Text = "Original text",
                Chat = chat,
            }
        });

        // Telegram appends "@botusername" straight onto the command with no space - the
        // mention must not leak into the note.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save@ai_saved_mesages_bot My title",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat },
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Original text", issue.Content);
        Assert.Equal("My title", issue.Title);
    }

    [Fact]
    public async Task HandleSave_ShouldReplyNotNeeded_WhenChatIsInEachMessageMode()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 779, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 5,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This chat saves every message automatically, so /save isn't needed here.", request.Text);
    }

    [Fact]
    public async Task HandleSave_ShouldReplyNotAReply_WhenCommandHasNoReplyToMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 780, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save",
                Chat = chat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Reply to the message you want to save and send /save again.", request.Text);
        // Group errors are ephemeral (Bot API 10.2's receiver_user_id) - only the sender should
        // see them, not the whole chat.
        Assert.Equal(AdminUser.Id, request.ReceiverUserId);
    }

    [Fact]
    public async Task HandleSave_ShouldNotSetReceiverUserId_WhenCommandFailsInPrivateChat()
    {
        using var host = GetTelegramTestHost();

        // Ephemeral targeting only makes sense in groups - a private chat already has just the
        // one user talking to the bot, so there's no one else to hide the reply from.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/save",
                Chat = PrivateChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Reply to the message you want to save and send /save again.", request.Text);
        Assert.Null(request.ReceiverUserId);
    }

    [Fact]
    public async Task HandleSave_ShouldReplyMessageFromBot_WhenReplyingToBotsOwnMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 781, Type = ChatType.Group };
        var botUser = new User { Id = 999, IsBot = true, Username = "the_bot" };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat, From = botUser },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("That's my own message - reply to the original message you want to save instead.", request.Text);
    }

    [Fact]
    public async Task HandleSave_ShouldSaveWholeAlbum_WhenReplyingToAnyOfItsMessages()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 781, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // First album message carries the caption; the rest don't - matches how Telegram
        // albums normally work (caption only shows on one photo).
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Caption = "Album caption",
                MediaGroupId = "555",
                Photo =
                [
                    new PhotoSize { FileId = "previewId1", FileUniqueId = "previewUniqueId1" },
                    new PhotoSize { FileId = "fileId1", FileUniqueId = "fileUniqueId1" },
                ],
                Chat = chat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                MediaGroupId = "555",
                Photo =
                [
                    new PhotoSize { FileId = "previewId2", FileUniqueId = "previewUniqueId2" },
                    new PhotoSize { FileId = "fileId2", FileUniqueId = "fileUniqueId2" },
                ],
                Chat = chat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());

        // Reply to the SECOND photo, not the first - content must still come from the first
        // message, since that's where Telegram albums put the caption.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 3,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 2, Chat = chat },
            }
        });

        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Album caption", issue.Title);
        Assert.Null(issue.Content);

        var attachments = await db.IssueAttachments
            .Where(x => x.IssueId == issue.Id)
            .ToListAsyncLinqToDB();
        Assert.Equal(2, attachments.Count);
    }

    [Fact]
    public async Task HandleSave_ShouldReplyWithExistingLink_WhenMessageWasAlreadySaved()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 785, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        // First /save creates the card.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        // Second /save on the same message must not create a duplicate card - but should still
        // point back to the one that already exists.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 3,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        // Both /save calls reply with just the key/org/content preview card - no extra status
        // wording - so the second reply is only distinguishable by being the second one sent.
        var replyRequests = host.Requests().OfType<SendMessageRequest>().ToList();
        Assert.Equal(2, replyRequests.Count);
        var secondReply = replyRequests[1];
        Assert.Contains("Hello world", secondReply.Text);
        var markup = Assert.IsType<InlineKeyboardMarkup>(secondReply.ReplyMarkup);
        var button = Assert.Single(Assert.Single(markup.InlineKeyboard));
        Assert.Equal("🔗 Open issue", button.Text);
        Assert.NotEmpty(button.Url!);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleSave_ShouldIncludeSourceFooter_WhenChatTitleAndSenderAreKnown()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x =>
        {
            x.TelegramId = AdminUser.Id;
            x.DisplayName = AdminUser.Username;
        });
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 786, Type = ChatType.Group };
        var sentAt = new DateTime(2026, 10, 28, 3, 50, 0, DateTimeKind.Utc);

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            Title = "Support chat",
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
                Date = sentAt,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                Date = sentAt.AddMinutes(5),
                ReplyToMessage = new Message { Id = 1, Chat = chat, Date = sentAt },
            }
        });

        var replyRequest = Assert.Single(host.Requests().OfType<SendMessageRequest>());
        // UTC, labeled - a bot can't know the reader's time zone.
        Assert.Contains("💬 Support chat · admin\\_user · 2026\\-10\\-28 03:50 UTC_", replyRequest.Text);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldNotAutoUpdateCard_WhenEditedInBotMentionedMode()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 786, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Original text",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Original text", issue.Title);
        Assert.Null(issue.Content);

        // Editing the source message must not touch the card - unlike EachMessage mode, manual
        // mode only syncs on an explicit /save.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Edited text",
                Chat = chat,
            }
        });

        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Original text", issue.Title);
        Assert.Null(issue.Content);

        var storedMessage = Assert.Single(await db.TelegramMessages.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Edited text", storedMessage.Text);

        // A second /save picks up the edit.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 3,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Edited text", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task HandleSave_ShouldNotTriggerCommand_WhenSaveAppearsMidMessage()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 782, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // "/save" mid-message must not be treated as the command - the route is anchored to
        // the start of the text.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "please /save this later",
                Chat = chat,
            }
        });

        Assert.Empty(host.Requests().OfType<SendMessageRequest>());
        Assert.Empty(host.Requests().OfType<SetMessageReactionRequest>());

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var message = Assert.Single(await db.TelegramMessages.ToListAsyncLinqToDB());
        Assert.Equal("please /save this later", message.Text);
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleTextMessage_ShouldNotCreateIssue_WhenSenderLacksCreateIssuePermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        // Read-only member: no CanCreateIssues, unlike the org owner every other test acts as.
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 783, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        // Groups fail silently (same as an unlinked chat) - no reaction, no message.
        Assert.Empty(host.Requests().OfType<SendMessageRequest>());
        Assert.Empty(host.Requests().OfType<SetMessageReactionRequest>());

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleGroupMessage_ShouldSkipSilently_WhenMessageTypeIsUnsupported()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 794, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // Unsupported message types (stickers, polls, etc.) are just silently skipped, even in
        // a linked chat - no "not supported yet" notice.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Sticker = new Sticker { FileId = "stickerId1", FileUniqueId = "stickerUniqueId1" },
                Chat = chat,
            }
        });

        Assert.Empty(host.Requests().OfType<SendMessageRequest>());

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandlePrivateMessage_ShouldSkipSilently_WhenMessageTypeIsUnsupported()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Sticker = new Sticker { FileId = "stickerId1", FileUniqueId = "stickerUniqueId1" },
                Chat = PrivateChat,
            }
        });

        Assert.Empty(host.Requests().OfType<SendMessageRequest>());
    }

    [Fact]
    public async Task HandleGroupMessage_ShouldMigrateLinkedChat_WhenGroupIsUpgradedToSupergroup()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var oldChatId = 795L;
        var newChatId = -1009876543210L;

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = oldChatId,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        // Telegram posts this service message in the OLD chat, announcing the new supergroup id
        // that replaces it - the same event that fires when e.g. enabling/disabling Topics
        // triggers an automatic basic-group-to-supergroup upgrade.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = oldChatId, Type = ChatType.Group },
                MigrateToChatId = newChatId,
            }
        });

        Assert.Empty(host.Requests().OfType<SendMessageRequest>());

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(newChatId, linkedChat.ExternalChatId);

        // The link keeps working under the new id - auto-save picks up right where it left off.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "Hello from the supergroup",
                Chat = new Chat { Id = newChatId, Type = ChatType.Supergroup },
            }
        });

        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Hello from the supergroup", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldReplyTargetDeleted_WhenLinkedSpaceIsDeleted()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var telegramUser = new User { Id = 1001, Username = "deleted_space_user" };
        var userId = await testScope.CreateUser(x => x.TelegramId = telegramUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = telegramUser.Id, Type = ChatType.Private };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await testScope.Services
            .GetRequiredService<ICoreSpacesService>()
            .Delete(organization.GetSpace(0).Id, userId, CancellationToken.None);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = telegramUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            "The space or board this chat saves cards to was deleted. Use /link to choose another one.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleSave_ShouldReplyTargetDeleted_WhenLinkedSpaceIsDeleted()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(ownerId);

        var chat = new Chat { Id = 786, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await testScope.Services
            .GetRequiredService<ICoreSpacesService>()
            .Delete(organization.GetSpace(0).Id, ownerId, CancellationToken.None);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            "The space or board this chat saves cards to was deleted. Use /link to choose another one.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleSave_ShouldReplyForbidden_WhenSenderLacksCreateIssuePermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 784, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        // /save is an explicit command, unlike passive message recording - it always replies,
        // even in a group.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This action is not available - you don't have permission to create cards here.", request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleSave_ShouldReplyForbidden_WhenSenderIsNotOrganizationMember()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        var organization = await testScope.InitializeOrganization(ownerId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 785, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This action is not available - you don't have permission to create cards here.", request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleAiSave_ShouldCreateCardFromSummarizedContent_WhenBotMentionedModeAndBareCommand()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 778, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 5,
                Text = "fix login bug, fails on retry, need logs pls",
                Chat = chat,
            }
        });

        var summarizer = host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>();
        Mock.Get(summarizer)
            .Setup(x => x.SummarizeAsync(
                "fix login bug, fails on retry, need logs pls",
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiSummarizationResult(
                "Fix login bug",
                "- Login fails on retry\n- Add logging",
                InputTokensCount: 10,
                OutputTokensCount: 20));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 6,
                Text = "/aisave",
                Chat = chat,
                ReplyToMessage = new Message { Id = 5, Chat = chat },
            }
        });

        var replyRequest = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(5, replyRequest.ReplyParameters!.MessageId);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("- Login fails on retry\n- Add logging", issue.Content);
        Assert.Equal("Fix login bug", issue.Title);
        Assert.False(issue.IsTitleSetExplicitly);
    }

    [Fact]
    public async Task HandleAiSave_ShouldReplyForbidden_WhenSenderLacksCreateIssuePermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 785, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/aisave",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This action is not available - you don't have permission to create cards here.", request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleAiSave_ShouldReplyAiSummarizationUnavailable_WhenSummarizerFails()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 786, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var summarizer = host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>();
        Mock.Get(summarizer)
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiContentSummarizationException("AI summarization API request failed."));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/aisave",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            "AI summarization is temporarily unavailable - try /save with a title instead, e.g. /save Fix login bug, or try /aisave again later.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleAiSave_ShouldSendInsufficientBalanceNotice_WhenTokenBalanceInsufficient()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 787, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var billingTokenClient = host.CreateScope().ServiceProvider.GetRequiredService<IBillingTokenClient>();
        Mock.Get(billingTokenClient)
            .Setup(x => x.ReserveTokensAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InsufficientTokenBalanceException("insufficient balance"));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/aisave",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            "Not enough tokens left for AI summarization - try /save with a title instead to save without it, e.g. /save Fix login bug.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleAiSave_ShouldCancelReservation_WhenAiSummarizationFails()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 788, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var tokenTransactionId = Guid.NewGuid();
        var billingTokenClient = host.CreateScope().ServiceProvider.GetRequiredService<IBillingTokenClient>();
        Mock.Get(billingTokenClient)
            .Setup(x => x.ReserveTokensAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tokenTransactionId);

        var summarizer = host.CreateScope().ServiceProvider.GetRequiredService<IAiContentSummarizer>();
        Mock.Get(summarizer)
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiContentSummarizationException("AI summarization API request failed."));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/aisave",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        Mock.Get(billingTokenClient).Verify(
            x => x.CancelTokensReservationAsync(tokenTransactionId, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleLink_ShouldBypassGroupAdminCheck_WhenPrivateChat()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        // MemberUser is explicitly a non-admin per FakeGroupChatAdminService - in a group
        // chat this would be rejected. A private chat is the user talking to the bot 1-on-1,
        // so there is no separate "chat admin" to check; only the LinkChats organization
        // permission (granted here via org ownership) applies.
        var userId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        var organization = await testScope.InitializeOrganization(userId);

        var chat = new Chat { Id = MemberUser.Id, Type = ChatType.Private };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 1,
                Text = "/link",
                Chat = chat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Choose organization:", request.Text);

        var markup = Assert.IsType<InlineKeyboardMarkup>(request.ReplyMarkup);
        var rows = markup.InlineKeyboard.ToList();
        var orgButton = Assert.Single(rows[0]);
        Assert.Equal($"🏢 {organization.Name}", orgButton.Text);
        Assert.Equal($"/link/organization/{organization.Id}", orgButton.CallbackData);
    }

    [Fact]
    public async Task PrivateLinkFlow_ShouldReactivateOwnChatRow_WhenRelinkingToNewStatus()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        // A private chat's id equals the user's own Telegram id - matches what registration
        // (CoreUserService.CreateIfTelegramIdNotExists) would have used when auto-creating
        // this row.
        var chat = new Chat { Id = AdminUser.Id, Type = ChatType.Private };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
            UnlinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/status/{status.Id}");

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/save-mode/3/{status.Id}/1");

        await host.SendCallbackAsync(
            AdminUser,
            chat,
            42,
            $"/link/reply-mode/3/{status.Id}/1/1");

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(chat.Id, linkedChat.ExternalChatId);
        Assert.Equal(SaveMode.BotMentionedMessages, linkedChat.SaveMode);
        Assert.Equal(ReplyMode.IssueLink, linkedChat.ReplyMode);
        Assert.Null(linkedChat.UnlinkedAt);
    }

    [Theory]
    [InlineData("Ivan_99", "ivan99")]
    [InlineData("a_b", "user")]
    [InlineData(null, "user")]
    public async Task NewMessage_ShouldGivePersonalOrganizationValidSlug_WhenUsernameBreaksSlugRule(
        string? username,
        string expectedSlug)
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = new User
                {
                    Id = 778,
                    Username = username,
                },
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var userOrganization = Assert.Single(await db.Organizations.ToListAsyncLinqToDB());
        Assert.Equal(expectedSlug, userOrganization.Slug);
        Assert.True(OrganizationSlug.IsValid(userOrganization.Slug));
    }

    [Fact]
    public async Task NewMessage_ShouldInitializeUser_Always()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = new User
                {
                    Id = 777,
                    Username = "snake991",
                },
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        
        var user = Assert.Single(await db.Users.ToListAsyncLinqToDB());
        
        Assert.Equal(777, user.TelegramId);

        var userOrganization = Assert.Single(await db.Organizations.ToListAsyncLinqToDB());
        Assert.Equal("snake991", userOrganization.Slug);
        Assert.Equal(OrganizationType.Personal, userOrganization.Type);

        // Registration must explicitly create a LinkedTelegramChat for the user's own private
        // chat, reproducing the old implicit "save to personal org" behaviour but as an
        // explicit, relinkable row.
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(777, linkedChat.ExternalChatId);
        Assert.Equal(user.Id, linkedChat.OwnerId);
        Assert.Equal(SaveMode.EachMessage, linkedChat.SaveMode);
        Assert.NotNull(linkedChat.LinkedAt);
        Assert.Null(linkedChat.UnlinkedAt);

        var defaultStatus = await db.Statuses.SingleAsync(s =>
            s.Epic!.IsDefault && s.Epic.Space!.OrganizationId == userOrganization.Id);
        Assert.Equal(userOrganization.Id, linkedChat.OrganizationId);
        Assert.Equal(LinkDestinationType.Status, linkedChat.DestinationType);
        Assert.Equal(defaultStatus.Id, linkedChat.DestinationId);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldNotifyChatNotLinked_WhenNoActiveLink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        // Pre-existing user seeded directly (bypassing registration, which would otherwise
        // auto-create the link) so there is no LinkedTelegramChat row at all - simulates data
        // from before this feature existed, or a chat whose link was removed.
        var telegramUser = new User { Id = 999, Username = "no_link_user" };
        await testScope.CreateUser(x => x.TelegramId = telegramUser.Id);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = telegramUser,
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(
            "This chat is not linked to any organization or space yet. Use /link to link it.",
            request.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleTextMessage_ShouldCreateAndEditIssue_Always()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Test message", issue.Title);
        Assert.Null(issue.Content);
        
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Edited Test message",
                Chat = PrivateChat,
            }
        });
        
        issue = Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
        Assert.Equal("Edited Test message", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldKeepTitleAsTypedWithNoDescription_WhenMessageIsOneLine()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "[Sim] Magti",
                Chat = PrivateChat,
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("[Sim] Magti", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldPutSecondSentenceInDescription_WhenMessageHasTwoSentences()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy a SIM. Magti has the best coverage.",
                Chat = PrivateChat,
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Buy a SIM", issue.Title);
        Assert.Equal("Magti has the best coverage.", issue.Content);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldNotRepeatFirstLineInDescription_WhenMessageHasSeveralLines()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy a SIM\nMagti or Silknet",
                Chat = PrivateChat,
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Buy a SIM", issue.Title);
        Assert.Equal("Magti or Silknet", issue.Content);

        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy two SIMs\nMagti or Silknet",
                Chat = PrivateChat,
            }
        });

        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Buy two SIMs", issue.Title);
        Assert.Equal("Magti or Silknet", issue.Content);
    }

    [Fact]
    public async Task HandleEditedMessage_ShouldKeepWholeTextInDescription_WhenTitleWasSetByHand()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy a SIM\nMagti",
                Chat = PrivateChat,
            }
        });

        var db = host.CreateScope().GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        await db.Issues
            .Where(x => x.Id == issue.Id)
            .ExecuteUpdateAsync(x => x
                .SetProperty(i => i.Title, "Georgian SIM")
                .SetProperty(i => i.IsTitleSetExplicitly, true));

        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Buy a SIM\nMagti or Silknet",
                Chat = PrivateChat,
            }
        });

        // The renamed title doesn't come from the text, so the text is kept whole.
        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Georgian SIM", issue.Title);
        Assert.Equal("Buy a SIM\nMagti or Silknet", issue.Content);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldKeepCardAndExplain_WhenEditedWhileHandedToAgent()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        db.IssueAgentRuns.Add(new IssueAgentRun
        {
            IssueId = issue.Id,
            State = Laraue.Apps.Boards.DataAccess.Enums.AgentRunState.Ready,
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = issue.AssigneeId,
        });
        await db.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Edited Test message",
                Chat = PrivateChat,
            }
        });

        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Test message", issue.Title);
        Assert.Null(issue.Content);
        var reply = host.Requests().OfType<SendMessageRequest>().Last();
        Assert.Equal(
            "This card is handed to the agent and can't be changed until the run is finished or cancelled.",
            reply.Text);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldRecordHistory_WhenContentEditedViaTelegram()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());

        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Edited Test message",
                Chat = PrivateChat,
            }
        });

        var logs = await db.OrganizationLogs
            .Include(x => x.Items)
            .Where(x => x.EntityId == issue.Id && x.EntityType == LogEntityType.Issue)
            .OrderBy(x => x.CreatedAt)
            .ToArrayAsyncLinqToDB();

        // First log entry is issue creation; the edit should append a second, Update entry
        // recording the change - this used to be silently skipped for Telegram edits. A one-line
        // message is all title, so the title is what changes.
        Assert.Equal(2, logs.Length);
        var updateLog = logs[1];
        Assert.Equal(LogAction.Update, updateLog.Action);
        var titleItem = Assert.Single(updateLog.Items);
        Assert.Equal(PropertyType.Title, titleItem.PropertyType);
        Assert.Equal("Test message", titleItem.OldDisplayValue);
        Assert.Equal("Edited Test message", titleItem.NewDisplayValue);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldRecordAttachmentHistory_WhenAttachmentAddedViaTelegramEdit()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Test message",
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());

        // Same content, but the edit now attaches a photo - only the attachment should be logged.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Photo =
                [
                    new PhotoSize { FileId = "filePreviewId1", FileUniqueId = "filePreviewUniqueId1" },
                    new PhotoSize { FileId = "fileId1", FileUniqueId = "fileUniqueId1" },
                ],
                Caption = "Test message",
                Chat = PrivateChat,
            }
        });

        var updateLogs = await db.OrganizationLogs
            .Include(x => x.Items)
            .Where(x => x.EntityId == issue.Id && x.EntityType == LogEntityType.Issue && x.Action == LogAction.Update)
            .OrderBy(x => x.CreatedAt)
            .ToArrayAsyncLinqToDB();

        var attachmentItem = updateLogs
            .SelectMany(x => x.Items)
            .Single(x => x.PropertyType == PropertyType.Attachment);

        Assert.Null(attachmentItem.OldValueId);
        Assert.NotNull(attachmentItem.NewValueId);
    }

    [Fact]
    public async Task HandleImageMessage_ShouldCreateAndEditIssue_Always()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Photo =
                [
                    new PhotoSize
                    {
                        FileId = "filePreviewId1",
                        FileUniqueId = "filePreviewUniqueId1",
                    },
                    new PhotoSize
                    {
                        FileId = "fileId1",
                        FileUniqueId = "fileUniqueId1",
                    }
                ],
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Null(issue.Content);
        Assert.StartsWith("image-", issue.Title);
        
        var telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(2, telegramFiles.Length);
        
        var previewFile = telegramFiles[0];
        var originalFile = telegramFiles[1];
        Assert.Equal("filePreviewUniqueId1", previewFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId1", originalFile.ExternalFileUniqueId);
        
        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Image, attachment.Type);
        Assert.Equal(previewFile.FileId, attachment.PreviewFileId);
        Assert.Equal(originalFile.FileId, attachment.FileId);
        
        // Make the image update. Add text and change file.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Photo =
                [
                    new PhotoSize
                    {
                        FileId = "filePreviewId2",
                        FileUniqueId = "filePreviewUniqueId2",
                    },
                    new PhotoSize
                    {
                        FileId = "fileId2",
                        FileUniqueId = "fileUniqueId2",
                    }
                ],
                Caption = "Caption",
                Chat = PrivateChat,
            }
        });
        
        issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Null(issue.Content);
        Assert.Equal("Caption", issue.Title);
        
        telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(4, telegramFiles.Length);
        
        previewFile = telegramFiles[2];
        originalFile = telegramFiles[3];
        Assert.Equal("filePreviewUniqueId2", previewFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId2", originalFile.ExternalFileUniqueId);
        
        attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Image, attachment.Type);
        Assert.Equal(previewFile.FileId, attachment.PreviewFileId);
        Assert.Equal(originalFile.FileId, attachment.FileId);
    }
    
    [Fact]
    public async Task HandleImageMessage_ShouldUseSizeOf320PxAsPreview_WhenTelegramSendsIt()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Photo =
                [
                    new PhotoSize { FileId = "fileId90", FileUniqueId = "fileUniqueId90", Width = 90, Height = 60 },
                    new PhotoSize { FileId = "fileId320", FileUniqueId = "fileUniqueId320", Width = 320, Height = 213 },
                    new PhotoSize { FileId = "fileId800", FileUniqueId = "fileUniqueId800", Width = 800, Height = 533 },
                    new PhotoSize { FileId = "fileId1280", FileUniqueId = "fileUniqueId1280", Width = 1280, Height = 853 },
                ],
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        var previewFile = await db.TelegramFiles.AsNoTracking().SingleAsyncLinqToDB(x => x.FileId == attachment.PreviewFileId);
        var originalFile = await db.TelegramFiles.AsNoTracking().SingleAsyncLinqToDB(x => x.FileId == attachment.FileId);
        Assert.Equal("fileUniqueId320", previewFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId1280", originalFile.ExternalFileUniqueId);
    }

    [Fact]
    public async Task HandleImageMessage_ShouldUseOriginalAsPreview_WhenTelegramSendsOneSize()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Photo = [new PhotoSize { FileId = "fileId1", FileUniqueId = "fileUniqueId1", Width = 80, Height = 80 }],
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(attachment.FileId, attachment.PreviewFileId);
    }

    [Fact]
    public async Task HandleVideoMessage_ShouldCreateAndEditIssue_Always()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Video = new Video
                {
                    FileId = "fileId1",
                    FileUniqueId = "fileUniqueId1",
                    Thumbnail = new PhotoSize
                    {
                        FileId = "filePreviewUniqueId1",
                        FileUniqueId = "filePreviewUniqueId1",
                    }
                },
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Null(issue.Content);
        
        var telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(2, telegramFiles.Length);
        
        var previewFile = telegramFiles[0];
        var originalFile = telegramFiles[1];
        Assert.Equal("filePreviewUniqueId1", previewFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId1", originalFile.ExternalFileUniqueId);
        
        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Video, attachment.Type);
        Assert.Equal(previewFile.FileId, attachment.PreviewFileId);
        Assert.Equal(originalFile.FileId, attachment.FileId);
        
        // Make the video update. Add text and change file.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Video = new Video
                {
                    FileId = "fileId2",
                    FileUniqueId = "fileUniqueId2",
                    Thumbnail = new PhotoSize
                    {
                        FileId = "filePreviewUniqueId2",
                        FileUniqueId = "filePreviewUniqueId2",
                    }
                },
                Chat = PrivateChat,
            }
        });
        
        telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(4, telegramFiles.Length);
        
        previewFile = telegramFiles[2];
        originalFile = telegramFiles[3];
        Assert.Equal("filePreviewUniqueId2", previewFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId2", originalFile.ExternalFileUniqueId);
        
        attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Video, attachment.Type);
        Assert.Equal(previewFile.FileId, attachment.PreviewFileId);
        Assert.Equal(originalFile.FileId, attachment.FileId);
    }
    
    [Fact]
    public async Task HandleAlbumMessage_ShouldCreateAndEditIssue_Always()
    {
        using var host = GetTelegramTestHost();

        // Group is sending as batch of sequential updates
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Video = new Video
                {
                    FileId = "fileId1",
                    FileUniqueId = "fileUniqueId1",
                    Thumbnail = new PhotoSize
                    {
                        FileId = "filePreviewUniqueId1",
                        FileUniqueId = "filePreviewUniqueId1",
                    }
                },
                MediaGroupId = "777",
                Caption = "Caption1",
                Chat = PrivateChat,
            },
        });
        
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 2,
                Photo =
                [
                    new PhotoSize
                    {
                        FileId = "filePreviewId2",
                        FileUniqueId = "filePreviewUniqueId2",
                    },
                    new PhotoSize
                    {
                        FileId = "fileId2",
                        FileUniqueId = "fileUniqueId2",
                    }
                ],
                MediaGroupId = "777",
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        
        // One group should be merged into one issue
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Caption1", issue.Title);
        Assert.Null(issue.Content);
        
        var telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(4, telegramFiles.Length);
        
        var previewVideoFile = telegramFiles[0];
        var originalVideoFile = telegramFiles[1];
        var previewImageFile = telegramFiles[2];
        var originalImageFile = telegramFiles[3];
        
        Assert.Equal("filePreviewUniqueId1", previewVideoFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId1", originalVideoFile.ExternalFileUniqueId);
        Assert.Equal("filePreviewUniqueId2", previewImageFile.ExternalFileUniqueId);
        Assert.Equal("fileUniqueId2", originalImageFile.ExternalFileUniqueId);
        
        var attachments = await db.Attachments
            .Include(x => x.IssueAttachment)
            .OrderBy(x => x.Id)
            .AsNoTracking()
            .ToListAsyncLinqToDB();
        
        Assert.Equal(2, attachments.Count);
        var videoAttachment = attachments[0];
        var photoAttachment = attachments[1];
        
        Assert.Equal(AttachmentType.Video, videoAttachment.Type);
        Assert.Equal(previewVideoFile.FileId, videoAttachment.PreviewFileId);
        Assert.Equal(originalVideoFile.FileId, videoAttachment.FileId);
        
        Assert.Equal(AttachmentType.Image, photoAttachment.Type);
        Assert.Equal(previewImageFile.FileId, photoAttachment.PreviewFileId);
        Assert.Equal(originalImageFile.FileId, photoAttachment.FileId);
        
        Assert.Equal(issue.Id, photoAttachment.IssueAttachment!.IssueId);
        Assert.Equal(issue.Id, videoAttachment.IssueAttachment!.IssueId);
        
        // Change video with photo
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 2,
                Video = new Video
                {
                    FileId = "fileId3",
                    FileUniqueId = "fileUniqueId3",
                    Thumbnail = new PhotoSize
                    {
                        FileId = "filePreviewUniqueId3",
                        FileUniqueId = "filePreviewUniqueId3",
                    }
                },
                Caption = "UpdatedCaption",
                Chat = PrivateChat,
            },
        });
        
        attachments = await db.Attachments
            .Include(x => x.IssueAttachment)
            .OrderBy(x => x.Id)
            .AsNoTracking()
            .ToListAsyncLinqToDB();
        
        Assert.Equal(2, attachments.Count);
        photoAttachment = attachments[0];
        var photoAttachment2 = attachments[1];
        
        telegramFiles = await db.TelegramFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsyncLinqToDB();
        Assert.Equal(6, telegramFiles.Length);
        
        var previewPhoto2File = telegramFiles[4];
        var originalPhoto2File = telegramFiles[5];
        
        Assert.Equal(AttachmentType.Video, photoAttachment2.Type);
        Assert.Equal(previewPhoto2File.FileId, photoAttachment2.PreviewFileId);
        Assert.Equal(originalPhoto2File.FileId, photoAttachment2.FileId);
        
        Assert.Equal(AttachmentType.Video, photoAttachment.Type);
        Assert.Equal(previewVideoFile.FileId, photoAttachment.PreviewFileId);
        Assert.Equal(originalVideoFile.FileId, photoAttachment.FileId);
        
        Assert.Equal(issue.Id, photoAttachment.IssueAttachment!.IssueId);
        Assert.Equal(issue.Id, videoAttachment.IssueAttachment!.IssueId);
    }

    private static readonly byte[] PdfContent = "%PDF-1.4\n%test document"u8.ToArray();
    private static readonly byte[] MarkdownContent = "# Notes\n\nSome text."u8.ToArray();
    private static readonly byte[] ExecutableContent = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00];

    private const string UnsupportedTypeNotice = "wasn't saved: this file type isn't supported.";

    /// <summary>
    /// A document as Telegram sends it; downloading it gives <paramref name="content"/>.
    /// </summary>
    private static Document CreateDocument(AppTelegramTestHost host, string fileId, string fileName, byte[] content)
    {
        host.FileContents[fileId] = content;

        return new Document
        {
            FileId = fileId,
            FileUniqueId = fileId + "Unique",
            FileName = fileName,
            FileSize = content.Length,
        };
    }

    private static IEnumerable<SendMessageRequest> SkippedFileNotices(AppTelegramTestHost host)
    {
        return host.Requests()
            .OfType<SendMessageRequest>()
            .Where(x => x.Text.Contains("wasn't saved"));
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldSaveDocumentAttachmentNamedAfterFile_WhenDocumentIsSupported()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Document = CreateDocument(host, "docId1", "report.pdf", PdfContent),
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("report.pdf", issue.Title);
        Assert.Null(issue.Content);

        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Document, attachment.Type);
        Assert.Null(attachment.PreviewFileId);

        // Kept in Telegram by the file id it was sent with - nothing uploaded again.
        var telegramFile = Assert.Single(await db.TelegramFiles.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("docId1", telegramFile.ExternalFileId);
        Assert.Equal(attachment.FileId, telegramFile.FileId);
        Assert.Empty(host.Requests().OfType<SendDocumentRequest>());

        var file = await db.Files.AsNoTracking().SingleAsync(x => x.Id == attachment.FileId);
        Assert.Equal("report.pdf", file.Name);
        Assert.Equal("application/pdf", file.MimeType);

        Assert.Empty(SkippedFileNotices(host));
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldSaveCaptionAndDocument_WhenDocumentHasCaption()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Meeting notes",
                Document = CreateDocument(host, "docId1", "notes.md", MarkdownContent),
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Meeting notes", issue.Title);
        Assert.Null(issue.Content);

        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(AttachmentType.Document, attachment.Type);
        var file = await db.Files.AsNoTracking().SingleAsync(x => x.Id == attachment.FileId);
        Assert.Equal("text/markdown", file.MimeType);
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldNotifyAndCreateNoCard_WhenUnsupportedDocumentIsTheOnlyContent()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent),
                Chat = PrivateChat,
            },
        });

        var notice = Assert.Single(SkippedFileNotices(host));
        Assert.Equal(1, notice.ReplyParameters!.MessageId);
        Assert.Contains($"setup.exe {UnsupportedTypeNotice}", notice.Text);
        Assert.Contains("documents (PDF, DOCX, DOC, Markdown, TXT, JSON, up to 10 MB)", notice.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Empty(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldNotifyTooLarge_WhenDocumentExceedsTheLimit()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Document = new Document
                {
                    FileId = "docId1",
                    FileUniqueId = "docUniqueId1",
                    FileName = "scan.pdf",
                    FileSize = 11_000_000,
                },
                Chat = PrivateChat,
            },
        });

        var notice = Assert.Single(SkippedFileNotices(host));
        Assert.Contains("scan.pdf wasn't saved: the file is too large.", notice.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldSkipWithoutDownloading_WhenNameAndDeclaredTypeAreUnsupported()
    {
        using var host = GetTelegramTestHost();

        var document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent);
        document.MimeType = "application/x-msdownload";

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Document = document,
                Chat = PrivateChat,
            },
        });

        Assert.Contains($"setup.exe {UnsupportedTypeNotice}", Assert.Single(SkippedFileNotices(host)).Text);
        Assert.Empty(host.DownloadedFileIds);
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldNotDownloadAgain_WhenSkippedDocumentIsSentAgain()
    {
        using var host = GetTelegramTestHost();

        // Named like a supported type, so only its content rules it out.
        var document = CreateDocument(host, "docId1", "data.json", ExecutableContent);

        foreach (var messageId in new[] { 1, 2 })
        {
            await host.SendUpdateAsync(new Update
            {
                Message = new Message
                {
                    From = DefaultUser,
                    Id = messageId,
                    Document = document,
                    Chat = PrivateChat,
                },
            });
        }

        Assert.Equal(2, SkippedFileNotices(host).Count(x => x.Text.Contains($"data.json {UnsupportedTypeNotice}")));
        Assert.Equal(["docId1"], host.DownloadedFileIds);
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldNotDownloadAgain_WhenOnlyCaptionIsEdited()
    {
        using var host = GetTelegramTestHost();

        var document = CreateDocument(host, "docId1", "spec.pdf", PdfContent);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Spec",
                Document = document,
                Chat = PrivateChat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Spec v2",
                Document = document,
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Spec v2", issue.Title);
        Assert.Null(issue.Content);
        Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(["docId1"], host.DownloadedFileIds);
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldSaveTextSilently_WhenUnsupportedDocumentHasCaption()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Installer for the client",
                Document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent),
                Chat = PrivateChat,
            },
        });

        Assert.Empty(SkippedFileNotices(host));

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Installer for the client", issue.Title);
        Assert.Null(issue.Content);
        Assert.Empty(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleDocumentMessage_ShouldUpdateAttachmentSilently_WhenDocumentIsEdited()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Spec",
                Document = CreateDocument(host, "docId1", "spec.pdf", PdfContent),
                Chat = PrivateChat,
            },
        });

        // The document is replaced with another supported one.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Spec",
                Document = CreateDocument(host, "docId2", "spec.md", MarkdownContent),
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var attachment = Assert.Single(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        var file = await db.Files.AsNoTracking().SingleAsync(x => x.Id == attachment.FileId);
        Assert.Equal("spec.md", file.Name);
        Assert.Equal("text/markdown", file.MimeType);

        // Then with an unsupported one: the card keeps its text and loses the attachment, with no notice.
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Spec",
                Document = CreateDocument(host, "docId3", "spec.exe", ExecutableContent),
                Chat = PrivateChat,
            },
        });

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Spec", issue.Title);
        Assert.Null(issue.Content);
        Assert.Empty(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Empty(SkippedFileNotices(host));
    }

    [Fact]
    public async Task HandleAlbumMessage_ShouldSaveDocuments_WhenAlbumHasDocuments()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Caption = "Contract and notes",
                MediaGroupId = "888",
                Document = CreateDocument(host, "docId1", "contract.pdf", PdfContent),
                Chat = PrivateChat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 2,
                MediaGroupId = "888",
                Document = CreateDocument(host, "docId2", "notes.md", MarkdownContent),
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("Contract and notes", issue.Title);
        Assert.Null(issue.Content);

        var attachments = await db.Attachments
            .AsNoTracking()
            .Include(x => x.IssueAttachment)
            .ToListAsyncEF();
        Assert.Equal(2, attachments.Count);
        Assert.All(attachments, x => Assert.Equal(AttachmentType.Document, x.Type));
        Assert.All(attachments, x => Assert.Equal(issue.Id, x.IssueAttachment!.IssueId));
    }

    [Fact]
    public async Task HandleAlbumMessage_ShouldCreateCardOnFirstMessage_WhenAlbumStartsWithUnsupportedDocument()
    {
        using var host = GetTelegramTestHost();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                MediaGroupId = "889",
                Document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent),
                Chat = PrivateChat,
            },
        });

        // Nothing of the first message could be saved: no card yet, and the file is reported.
        Assert.Contains(UnsupportedTypeNotice, Assert.Single(SkippedFileNotices(host)).Text);

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 2,
                MediaGroupId = "889",
                Document = CreateDocument(host, "docId2", "readme.md", MarkdownContent),
                Chat = PrivateChat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 3,
                MediaGroupId = "889",
                Document = CreateDocument(host, "docId3", "spec.pdf", PdfContent),
                Chat = PrivateChat,
            },
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        // One card for the album, on its first message, so later members join it instead of making their own.
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        var firstMessage = await db.TelegramMessages.AsNoTracking().SingleAsync(x => x.ExternalMessageId == 1);
        Assert.Equal(firstMessage.Id, issue.TelegramMessageId);
        Assert.Equal("readme.md", issue.Title);

        Assert.Equal(2, await db.IssueAttachments.AsNoTracking().CountAsync(x => x.IssueId == issue.Id));
    }

    [Fact]
    public async Task HandleSave_ShouldTitleCardAfterFile_WhenRepliedMessageIsOnlyADocument()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 795, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Document = CreateDocument(host, "docId1", "report.pdf", PdfContent),
                Chat = chat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            },
        });

        var reply = host.Requests().Single<SendMessageRequest>();
        Assert.IsType<InlineKeyboardMarkup>(reply.ReplyMarkup);
        Assert.DoesNotContain("wasn't saved", reply.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("report.pdf", issue.Title);
        var issueAttachment = Assert.Single(await db.IssueAttachments.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(issue.Id, issueAttachment.IssueId);
    }

    [Fact]
    public async Task HandleSave_ShouldReportSkippedDocument_WhenRepliedMessageHasUnsupportedDocument()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 796, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Caption = "New installer",
                Document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent),
                Chat = chat,
            },
        });

        // Nothing is said until /save - the chat saves only on request.
        Assert.Empty(SkippedFileNotices(host));

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            },
        });

        // The card is saved with the caption, and the reply with its link says which file was left out.
        var reply = host.Requests().Single<SendMessageRequest>();
        Assert.IsType<InlineKeyboardMarkup>(reply.ReplyMarkup);
        Assert.Contains($"setup\\.exe {UnsupportedTypeNotice.Replace(".", "\\.")}", reply.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal("New installer", issue.Title);
        Assert.Null(issue.Content);
        Assert.Empty(await db.Attachments.AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleSave_ShouldReportSkippedDocument_WhenItWasTheOnlyContent()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 797, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Document = CreateDocument(host, "docId1", "setup.exe", ExecutableContent),
                Chat = chat,
            },
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            },
        });

        var reply = host.Requests().Single<SendMessageRequest>();
        Assert.StartsWith("There's nothing to save", reply.Text);
        Assert.Contains($"setup.exe {UnsupportedTypeNotice}", reply.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Empty(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task InlineSearch_ShouldLookupByExactKey_WhenKeyTokenGiven()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "AAA", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i
                            .WithContent("Hi")))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);

        // Exact key — should return exactly the seeded issue.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = DefaultUser,
                Query = $"key:{issueData.Key}"
            }
        });

        var foundRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        var foundResult = Assert.Single(foundRequest.Results);
        Assert.Equal(issueData.Key, foundResult.Id);

        // Same shape, wrong number — no such issue exists, should fall through to the
        // generic "no issues found" placeholder rather than erroring.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = DefaultUser,
                Query = "key:AAA-999"
            }
        });

        var missingRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var missingResult = Assert.Single(missingRequest.Results);
        Assert.Equal("no-issues", missingResult.Id);

        // Already-broken key shape (a second "-") — can never become valid by typing more,
        // so it's a filter-level validation error, not "no issues".
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = DefaultUser,
                Query = "key:AAA-12-34"
            }
        });

        var invalidRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var invalidResult = Assert.Single(invalidRequest.Results);
        Assert.Equal("key-error", invalidResult.Id);
    }

    [Theory]
    [InlineData("1", new[] { "BBB-1", "AAA-1", "AAA-2" })]
    [InlineData("aaa-1", new[] { "AAA-1", "AAA-2" })]
    public async Task InlineSearch_ShouldListIssueWithThatNumberFirst_WhenSearchTextIsANumberOrKey(
        string query,
        string[] expectedKeys)
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "AAA", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("Hi"))
                        .AddIssue(userId, 0, i => i.WithContent("Follow-up to AAA-1"))))
                .AddSpace(userId, "BBB", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("Other")))));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = query }
        });

        // Issues with that number come first (newest first), then the ones that only mention it.
        var request = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal(
            expectedKeys,
            request.Results
                .Select(x => x.Id));
    }

    [Fact]
    public async Task InlineSearch_ShouldShowOnlyTitle_WhenSearchTextMatchesContent()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);

        await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, i => i
                .WithContent("Some *long* body with the word return inside")
                .WithTitle("Login bug")));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "return" }
        });

        var request = host.Requests().Single<AnswerInlineQueryRequest>();
        var article = Assert.IsType<InlineQueryResultArticle>(Assert.Single(request.Results));
        var messageText = Assert.IsType<InputTextMessageContent>(article.InputMessageContent).MessageText;

        // Found by a word only the body has, but neither the dropdown entry nor the posted message shows the body.
        Assert.Equal("Login bug", article.Description);
        Assert.Contains("Login bug", messageText);
        Assert.DoesNotContain("long", messageText);
    }

    [Fact]
    public async Task InlineSearch_ShouldFindIssue_WhenSearchTextMatchesOnlyTitle()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);

        await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Some body").WithTitle("Login bug"))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Other body").WithTitle("Other")));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = DefaultUser,
                Query = "login",
            }
        });

        var request = host.Requests().Single<AnswerInlineQueryRequest>();
        var article = Assert.IsType<InlineQueryResultArticle>(Assert.Single(request.Results));
        var messageText = Assert.IsType<InputTextMessageContent>(article.InputMessageContent).MessageText;
        Assert.Contains("Login bug", messageText);
    }

    [Fact]
    public async Task InlineSearch_ShouldOrderByMostRecentlyCreatedFirst()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "AAA", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("widget one"))
                        .AddIssue(userId, 0, i => i.WithContent("widget two"))
                        .AddIssue(userId, 0, i => i.WithContent("widget three")))));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "widget" }
        });

        var request = host.Requests().Single<AnswerInlineQueryRequest>();
        var ids = request.Results.Cast<InlineQueryResultArticle>().Select(x => x.Id).ToList();

        Assert.Equal(
            new[]
            {
                organization.GetIssueData(1, 1, 0, 2).Key,
                organization.GetIssueData(1, 1, 0, 1).Key,
                organization.GetIssueData(1, 1, 0, 0).Key,
            },
            ids);
    }

    [Fact]
    public async Task InlineSearch_ShouldPaginate_WhenMoreIssuesMatchThanFitOnOnePage()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);

        // One more than PageSize (20), so the results span exactly two pages: 20 + 3.
        await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "AAA", s => s
                    .AddEpic(userId, e => Enumerable.Range(1, 23)
                        .Aggregate(e, (epic, i) => epic.AddIssue(userId, 0, b => b.WithContent($"widget {i}"))))));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "widget", Offset = "" }
        });

        var firstPage = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal(20, firstPage.Results.Count());
        Assert.Equal("20", firstPage.NextOffset);

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "widget", Offset = firstPage.NextOffset }
        });

        var secondPage = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal(3, secondPage.Results.Count());
        Assert.Equal(string.Empty, secondPage.NextOffset);

        // No overlap between the two pages.
        var firstPageIds = firstPage.Results.Cast<InlineQueryResultArticle>().Select(x => x.Id).ToHashSet();
        var secondPageIds = secondPage.Results.Cast<InlineQueryResultArticle>().Select(x => x.Id).ToHashSet();
        Assert.Empty(firstPageIds.Intersect(secondPageIds));
    }

    [Fact]
    public async Task InlineSearch_ShouldNotReturnIssuesFromInaccessibleOrganizations_Always()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = 777);
        var otherUserId = await testScope.CreateUser(x => x.TelegramId = 888);

        await testScope.InitializeOrganization(userId, org => org
            .AddUser(otherUserId, builder => builder
                .SetSpaceAccessLevel(1, level => level.CanRead = true))
            .AddSpace(userId, "SEC", s => s
                .AddEpic(userId, e => e
                    .AddIssue(userId, 0, i => i
                        .WithContent("Seen for both users"))))
            .AddIssueToDefaultStatus(userId, i => i.WithContent("Seen for owner only")));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = new User
                {
                    Id = 777,
                    Username = "user1",
                },
                Query = "seen"
            }
        });

        var ownerRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal(2, ownerRequest.Results.Count());

        // Other user only has read access to the "SEC" space (index 1) via the direct space
        // permission grant above — the default "DEF" space issue (index 0), visible only to the
        // owner, must not leak through even though it also matches the search text.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery
            {
                From = new User
                {
                    Id = 888,
                    Username = "user2",
                },
                Query = "seen"
            }
        });

        var otherUserRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var otherUserResult = Assert.Single(otherUserRequest.Results);
        Assert.Equal("SEC-1", otherUserResult.Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldResolveOrgToken_ForAllCases()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        // OrganizationInitializer always creates the org with Slug "slug" — see
        // OrganizationInitializer.Initialize(), so a single org is enough to exercise every
        // org: outcome without needing multiple distinctly-slugged organizations.
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, i => i.WithContent("OrgIssue")));

        // Empty value — Suggestions: full candidate list (unmarked) plus a hint.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:" }
        });

        var emptyRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        var emptyArticles = emptyRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(2, emptyArticles.Count); // the one org, unmarked, plus the wildcard hint
        var emptyOrgArticle = emptyArticles[0];
        var emptyHintArticle = emptyArticles[1];
        Assert.Equal($"org-{organization.Id}", emptyOrgArticle.Id);
        Assert.Equal("New Org", emptyOrgArticle.Title);
        Assert.Equal("org-hint", emptyHintArticle.Id);

        // Exact match (case-insensitive) — Applied immediately.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:SLUG" }
        });

        var exactRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var exactResult = Assert.Single(exactRequest.Results);
        Assert.Equal("DEF-1", exactResult.Id);

        // Non-exact, last token, prefix matches ≥1 candidate — Suggestions, ✅-marked.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:sl" }
        });

        var prefixRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var prefixArticles = prefixRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(2, prefixArticles.Count); // same full candidate list, now with the match marked
        var prefixOrgArticle = prefixArticles[0];
        var prefixHintArticle = prefixArticles[1];
        Assert.Equal($"org-{organization.Id}", prefixOrgArticle.Id);
        Assert.Equal("✅ New Org", prefixOrgArticle.Title);
        Assert.Equal("org-hint", prefixHintArticle.Id);

        // Trailing "*" — Applied immediately regardless of match count.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:sl*" }
        });

        var wildcardRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var wildcardResult = Assert.Single(wildcardRequest.Results);
        Assert.Equal("DEF-1", wildcardResult.Id);

        // Non-exact, followed by another token — best-effort prefix match, Applied. "deploy"
        // matches no issue content, so this falls through to "no issues" — but the description
        // proves the org prefix was actually applied rather than short-circuiting as a picker/error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:sl deploy" }
        });

        var followedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var followedArticle = Assert.IsType<InlineQueryResultArticle>(Assert.Single(followedRequest.Results));
        Assert.Equal("no-issues", followedArticle.Id);
        Assert.Contains("\"sl\"", followedArticle.Description);
        Assert.Contains("\"deploy\"", followedArticle.Description);

        // Zero-prefix-match, last token — Error immediately.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:zzz" }
        });

        var noMatchRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("org-error", Assert.Single(noMatchRequest.Results).Id);

        // Zero-prefix-match, explicit wildcard — still Error, even though wildcard normally
        // applies unconditionally.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "org:zzz*" }
        });

        var noMatchWildcardRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("org-error", Assert.Single(noMatchWildcardRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldResolveSpaceToken_ForAllCases()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "AAA", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("AaaIssue"))))
                .AddSpace(userId, "ABC", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("AbcIssue"))))
                .AddSpace(userId, "ZZZ", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, i => i.WithContent("ZzzIssue")))));

        var defSpaceId = organization.GetSpace(0).Id;
        var aaaSpaceId = organization.GetSpace(1).Id;
        var abcSpaceId = organization.GetSpace(2).Id;
        var zzzSpaceId = organization.GetSpace(3).Id;

        // Empty value — Suggestions: full candidate list plus hint.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:" }
        });

        var emptyRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        var emptyArticles = emptyRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(5, emptyArticles.Count); // DEF, AAA, ABC, ZZZ, plus the wildcard hint
        // The candidate list itself isn't sorted by the app, so address each entry by its own
        // id rather than by position — ToDictionary also fails fast on an unexpected duplicate.
        var emptyById = emptyArticles.ToDictionary(r => r.Id);
        var emptyDefArticle = emptyById[$"space-{defSpaceId}"];
        var emptyAaaArticle = emptyById[$"space-{aaaSpaceId}"];
        var emptyAbcArticle = emptyById[$"space-{abcSpaceId}"];
        var emptyZzzArticle = emptyById[$"space-{zzzSpaceId}"];
        var emptyHintArticle = emptyById["space-hint"];
        Assert.Equal("AdditionalSpace", emptyAaaArticle.Title);
        Assert.Equal("AdditionalSpace", emptyAbcArticle.Title);
        Assert.Equal("Default Space", emptyDefArticle.Title);
        Assert.Equal("AdditionalSpace", emptyZzzArticle.Title);
        Assert.Equal("space-hint", emptyHintArticle.Id);

        // Exact match — Applied immediately.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:AAA" }
        });

        var exactRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var exactResult = Assert.Single(exactRequest.Results);
        Assert.Equal("AAA-1", exactResult.Id);

        // Non-exact, last token, prefix matches ≥2 candidates ("AAA" and "ABC") — Suggestions,
        // both ✅-marked.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:A" }
        });

        var prefixRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var prefixArticles = prefixRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(5, prefixArticles.Count); // same full candidate list, now with matches marked
        var prefixById = prefixArticles.ToDictionary(r => r.Id);
        var prefixDefArticle = prefixById[$"space-{defSpaceId}"];
        var prefixAaaArticle = prefixById[$"space-{aaaSpaceId}"];
        var prefixAbcArticle = prefixById[$"space-{abcSpaceId}"];
        var prefixZzzArticle = prefixById[$"space-{zzzSpaceId}"];
        var prefixHintArticle = prefixById["space-hint"];
        Assert.Equal("Default Space", prefixDefArticle.Title); // doesn't start with "A" — unmarked
        Assert.Equal("✅ AdditionalSpace", prefixAaaArticle.Title);
        Assert.Equal("✅ AdditionalSpace", prefixAbcArticle.Title);
        Assert.Equal("AdditionalSpace", prefixZzzArticle.Title); // doesn't start with "A" — unmarked
        Assert.Equal("space-hint", prefixHintArticle.Id);

        // Trailing "*" — Applied immediately, matching both "AAA" and "ABC".
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:A*" }
        });

        var wildcardRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var wildcardIds = wildcardRequest.Results.Select(r => r.Id).OrderBy(id => id).ToList();
        Assert.Equal(["AAA-1", "ABC-1"], wildcardIds);

        // Non-exact, followed by another token — best-effort prefix, Applied.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:A deploy" }
        });

        var followedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var followedArticle = Assert.IsType<InlineQueryResultArticle>(Assert.Single(followedRequest.Results));
        Assert.Equal("no-issues", followedArticle.Id);
        Assert.Contains("\"A\"", followedArticle.Description);
        Assert.Contains("\"deploy\"", followedArticle.Description);

        // Zero-prefix-match, last token — Error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:QQQ" }
        });

        var noMatchRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("space-error", Assert.Single(noMatchRequest.Results).Id);

        // Zero-prefix-match, explicit wildcard — still Error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:QQQ*" }
        });

        var noMatchWildcardRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("space-error", Assert.Single(noMatchWildcardRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldMatchAssigneeByOrganizationName_OnlyInThatOrganization()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var memberId = await testScope.CreateUser(x => x.DisplayName = "member_default");

        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true))
            .AddIssueToDefaultStatus(memberId, i => i.WithContent("RenamedOrgIssue")));
        await testScope.InitializeOrganization(userId, o => o
            .AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true))
            .AddSpace(userId, "OTH", s => s
                .AddEpic(userId, e => e
                    .AddIssue(memberId, 0, i => i.WithContent("DefaultNameOrgIssue")))));

        await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == memberId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(ou => ou.DisplayName, "member_renamed")
                .SetProperty(ou => ou.Initials, "ME"));

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:member_renamed" }
        });

        var renamedResult = Assert.Single(host.Requests().Single<AnswerInlineQueryRequest>().Results);
        Assert.Equal("DEF-1", renamedResult.Id);

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:member_default" }
        });

        var defaultResult = Assert.Single(host.Requests().OfType<AnswerInlineQueryRequest>().Last().Results);
        Assert.Equal("OTH-1", defaultResult.Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldResolveAssigneeToken_ForAllCases()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var directUserId = await testScope.CreateUser(x => x.DisplayName = "direct_user");
        var noAccessUserId = await testScope.CreateUser(x => x.DisplayName = "noaccess_user");
        // A real user whose username happens to be "me" — must never win over the reserved
        // "assignee:me" match for the searching user.
        var meUserId = await testScope.CreateUser(x => x.DisplayName = "me");

        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                // Direct per-space grant only (no org-wide CanRead) on the default space (index 0).
                .AddUser(directUserId, b => b.SetSpaceAccessLevel(0, l => l.CanRead = true))
                // Plain org member — no org-wide CanRead, no direct grant on anything.
                .AddUser(noAccessUserId)
                .AddUser(meUserId, b => b.SetGlobalAccessLevel(g => g.CanRead = true))
                .AddSpace(userId, "SEC", s => s
                    .AddEpic(userId, e => e
                        .AddIssue(directUserId, 0, i => i.WithContent("SecIssue"))))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("OwnerIssue"))
                .AddIssue(0, 0, 0, meUserId, i => i.WithContent("MeUserIssue")));

        // Reserved exact match — always resolves to the searching user's own issues (DEF-1,
        // "OwnerIssue"), never falling through to an exact-username lookup that would instead
        // pick up the real "me"-named user's issue (DEF-2, "MeUserIssue"), and never including
        // SEC-1 which is assigned to someone else entirely.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:me" }
        });

        var meRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        var meResult = Assert.Single(meRequest.Results);
        Assert.Equal("DEF-1", meResult.Id);

        // Empty value — Suggestions: pinned "me" entry, plus candidates scoped to who can read
        // at least one space currently in play (both DEF and SEC, unscoped by default).
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:" }
        });

        var pickerRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var pickerArticles = pickerRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        // Pinned "me" always comes first, then candidates ordered by username
        // ("direct_user" < "me"), then the hint — this order is guaranteed by
        // AssigneeTokenFilter.BuildPicker itself, not incidental. noaccess_user has no read
        // access anywhere, so its absence is proven by the count alone.
        Assert.Equal(4, pickerArticles.Count);
        var pickerPinnedMeArticle = pickerArticles[0];
        var pickerDirectUserArticle = pickerArticles[1];
        var pickerMeUserArticle = pickerArticles[2];
        var pickerHintArticle = pickerArticles[3];
        Assert.Equal("assignee-me", pickerPinnedMeArticle.Id);
        Assert.Equal("me", pickerPinnedMeArticle.Title);
        Assert.Equal($"assignee-{directUserId}", pickerDirectUserArticle.Id);
        Assert.Equal("direct_user", pickerDirectUserArticle.Title);
        Assert.Equal($"assignee-{meUserId}", pickerMeUserArticle.Id);
        Assert.Equal("me", pickerMeUserArticle.Title);
        Assert.Equal("assignee-hint", pickerHintArticle.Id);

        // Exact username match — Applied immediately, returning directUser's own issue.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:direct_user" }
        });

        var exactRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("SEC-1", Assert.Single(exactRequest.Results).Id);

        // Non-exact, followed by another token — best-effort prefix, Applied. "blah" doesn't
        // match "SecIssue" content, so this falls through to "no issues" — but the description
        // proves the assignee prefix was actually applied.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:direct blah" }
        });

        var followedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var followedArticle = Assert.IsType<InlineQueryResultArticle>(Assert.Single(followedRequest.Results));
        Assert.Equal("no-issues", followedArticle.Id);
        Assert.Contains("direct", followedArticle.Description);
        Assert.Contains("blah", followedArticle.Description);

        // Non-exact, last token, prefix matches ≥1 — Suggestions, ✅-marked.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:direct" }
        });

        var prefixPickerRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var prefixPickerArticles = prefixPickerRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(4, prefixPickerArticles.Count); // same full candidate set, now with the match marked
        var prefixPickerPinnedMeArticle = prefixPickerArticles[0];
        var prefixPickerDirectUserArticle = prefixPickerArticles[1];
        var prefixPickerMeUserArticle = prefixPickerArticles[2];
        var prefixPickerHintArticle = prefixPickerArticles[3];
        Assert.Equal("assignee-me", prefixPickerPinnedMeArticle.Id);
        Assert.Equal("me", prefixPickerPinnedMeArticle.Title); // "me" doesn't start with "direct" — unmarked
        Assert.Equal($"assignee-{directUserId}", prefixPickerDirectUserArticle.Id);
        Assert.Equal("✅ direct_user", prefixPickerDirectUserArticle.Title);
        Assert.Equal($"assignee-{meUserId}", prefixPickerMeUserArticle.Id);
        Assert.Equal("me", prefixPickerMeUserArticle.Title); // unmarked, same reason
        Assert.Equal("assignee-hint", prefixPickerHintArticle.Id);

        // Zero-prefix-match, last token — Error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:zzz" }
        });

        var zeroRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("assignee-error", Assert.Single(zeroRequest.Results).Id);

        // Zero-match, explicit wildcard — still Error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee:zzz*" }
        });

        var zeroWildcardRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("assignee-error", Assert.Single(zeroWildcardRequest.Results).Id);

        // Sequential scoping: space: narrows the effective scope before assignee: runs, so the
        // direct-space-only user (whose grant is on DEF, not SEC) drops out of the picker.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "space:SEC assignee:" }
        });

        var scopedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var scopedArticles = scopedRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        // Pinned "me", the "me"-named user (org-wide access covers SEC too), and the hint —
        // that's every item; direct_user's grant is on DEF, not SEC, so it's correctly gone.
        Assert.Equal(3, scopedArticles.Count);
        var scopedPinnedMeArticle = scopedArticles[0];
        var scopedMeUserArticle = scopedArticles[1];
        var scopedHintArticle = scopedArticles[2];
        Assert.Equal("assignee-me", scopedPinnedMeArticle.Id);
        Assert.Equal($"assignee-{meUserId}", scopedMeUserArticle.Id);
        Assert.Equal("assignee-hint", scopedHintArticle.Id);

        // Order matters: with assignee: appearing before space: in the query, assignee: resolves
        // (and short-circuits as Suggestions) before space: ever narrows anything — so the
        // direct-space-only user is back in the picker.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "assignee: space:SEC" }
        });

        var unscopedOrderRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        var unscopedOrderArticles = unscopedOrderRequest.Results.Cast<InlineQueryResultArticle>().ToList();
        Assert.Equal(4, unscopedOrderArticles.Count); // same as the fully-unscoped picker above
        var unscopedOrderPinnedMeArticle = unscopedOrderArticles[0];
        var unscopedOrderDirectUserArticle = unscopedOrderArticles[1];
        var unscopedOrderMeUserArticle = unscopedOrderArticles[2];
        var unscopedOrderHintArticle = unscopedOrderArticles[3];
        Assert.Equal("assignee-me", unscopedOrderPinnedMeArticle.Id);
        Assert.Equal($"assignee-{directUserId}", unscopedOrderDirectUserArticle.Id);
        Assert.Equal($"assignee-{meUserId}", unscopedOrderMeUserArticle.Id);
        Assert.Equal("assignee-hint", unscopedOrderHintArticle.Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldResolveKeyToken_ForIncompleteAndEmptyShapes()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        await testScope.InitializeOrganization(userId);

        // Empty value — Preview: a format hint, nothing to pick from.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:" }
        });

        var emptyRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal("key-preview", Assert.Single(emptyRequest.Results).Id);

        // Still a valid prefix (letters only, no dash yet), last token — Preview.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:BRD" }
        });

        var prefixRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("key-preview", Assert.Single(prefixRequest.Results).Id);

        // Still valid (dash typed, no digits yet), last token — still Preview.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:BRD-" }
        });

        var dashRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("key-preview", Assert.Single(dashRequest.Results).Id);

        // Same incomplete shape, but followed by another token — the user has moved on, so
        // this is a genuine error rather than something still being typed.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:BRD- deploy" }
        });

        var followedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("key-error", Assert.Single(followedRequest.Results).Id);

        // Complete with a single digit — still a valid, complete shape, applies immediately.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:BRD-4" }
        });

        var completeRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("no-issues", Assert.Single(completeRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldResolveUpdToken_ForAllShapeCases()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        await testScope.InitializeOrganization(userId);

        // Empty value — Preview: format hint.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:" }
        });

        var emptyRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal("upd-preview", Assert.Single(emptyRequest.Results).Id);

        // Still valid (bare operator, no digits yet), last token — Preview.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:>" }
        });

        var operatorRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("upd-preview", Assert.Single(operatorRequest.Results).Id);

        // Still valid (digits typed, no unit yet), last token — Preview.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:7" }
        });

        var digitsRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("upd-preview", Assert.Single(digitsRequest.Results).Id);

        // Same incomplete shape, followed by another token — Error, the user has moved on.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:7 deploy" }
        });

        var followedRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("upd-error", Assert.Single(followedRequest.Results).Id);

        // Already broken (invalid unit) — Error regardless of position.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:7x" }
        });

        var invalidUnitRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("upd-error", Assert.Single(invalidUnitRequest.Results).Id);

        // Already broken (double operator) — Error.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:>>7d" }
        });

        var doubleOpRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("upd-error", Assert.Single(doubleOpRequest.Results).Id);

        // Complete shape — Applied immediately (no such issues exist, hence "no issues").
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:>7d" }
        });

        var completeRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("no-issues", Assert.Single(completeRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldInvertUpdAgeSemantics_WhenComparingRecentVsStale()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, i => i
                    .WithContent("RecentIssue")
                    .WithTimestamp(DateTime.UtcNow.AddDays(-1)))
                .AddIssueToDefaultStatus(userId, i => i
                    .WithContent("StaleIssue")
                    .WithTimestamp(DateTime.UtcNow.AddDays(-10))));

        // "<6d" means "updated less than 6 days ago" (recent) — must return the 1-day-old
        // issue, not the 10-day-old one, despite the stale issue's raw timestamp being smaller.
        // This exact inversion was implemented backwards once during development.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:<6d" }
        });

        var recentRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.Equal("DEF-1", Assert.Single(recentRequest.Results).Id);

        // ">6d" means "updated more than 6 days ago" (stale) — must return the 10-day-old issue.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "upd:>6d" }
        });

        var staleRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("DEF-2", Assert.Single(staleRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldShowPlaceholderForKeyLookupWithNoContent_ButExcludeFromFreeTextSearch()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, i => i.WithContent(string.Empty).WithTitle(string.Empty)));

        // Exact key lookup must still return the issue even though it has no content — shown
        // with a placeholder instead of being skipped.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "key:DEF-1" }
        });

        var keyRequest = host.Requests().Single<AnswerInlineQueryRequest>();
        var keyArticle = Assert.IsType<InlineQueryResultArticle>(Assert.Single(keyRequest.Results));
        Assert.Equal("DEF-1", keyArticle.Id);
        Assert.Contains("no description", keyArticle.Description);

        // Free-text search must NOT surface the same issue — empty content can never
        // ILIKE-match, so it's excluded rather than shown with a placeholder.
        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "Something" }
        });

        var freeTextRequest = host.Requests().Last<AnswerInlineQueryRequest>();
        Assert.Equal("no-issues", Assert.Single(freeTextRequest.Results).Id);
    }

    [Fact]
    public async Task InlineSearch_ShouldNotCreateIssue_WhenMessageIsViaBot()
    {
        using var host = GetTelegramTestHost();

        // A message sent by the user picking one of our own inline search results — Telegram
        // sets ViaBot for it. HandleAllMessagesMiddleware must treat this as already handled by
        // the search flow, not save it as a new/edited issue.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "Picked from inline search",
                ViaBot = new User { Id = 999, Username = "some_bot" },
                Chat = PrivateChat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();

        Assert.Empty(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task InlineSearch_ShouldReturnNoAccessibleSpaces_WhenUserHasNoOrganizationRelationship()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);

        await host.SendUpdateAsync(new Update
        {
            InlineQuery = new InlineQuery { From = DefaultUser, Query = "anything" }
        });

        var request = host.Requests().Single<AnswerInlineQueryRequest>();
        Assert.True(request.IsPersonal);
        Assert.Equal(0, request.CacheTime);
        Assert.Equal("no-spaces", Assert.Single(request.Results).Id);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyWithCard_WhenMessageAlreadySaved()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 787, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        // /info is read-only - it must not create/change anything, unlike /save.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var replyRequest = host.Requests().OfType<SendMessageRequest>().Single();
        Assert.Contains("Hello world", replyRequest.Text);
        var markup = Assert.IsType<InlineKeyboardMarkup>(replyRequest.ReplyMarkup);
        var button = Assert.Single(Assert.Single(markup.InlineKeyboard));
        Assert.Equal("🔗 Open issue", button.Text);

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        Assert.Single(await db.UserIssues().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyNoCardYet_WhenMessageTrackedButNeverSaved()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 788, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This message hasn't been saved as a card yet - reply to it with /save first.", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyMessageNotTracked_WhenReplyingToUntrackedMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 789, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("I couldn't find a saved card or an issue link in that message. An issue link looks like: https://boards.example.com/organizations/acme-a1b2/issues/BRD-185", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyNotAReply_WhenCommandHasNoReplyToMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 790, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/info",
                Chat = chat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Reply to the message you want info about and send /info again.", request.Text);
        // Group errors are ephemeral (Bot API 10.2's receiver_user_id) - only the sender should
        // see them, not the whole chat.
        Assert.Equal(AdminUser.Id, request.ReceiverUserId);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyMessageFromBot_WhenReplyingToBotsOwnMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 791, Type = ChatType.Group };
        var botUser = new User { Id = 998, IsBot = true, Username = "the_bot" };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat, From = botUser },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("That's my own message - reply to the original message you want info about instead.", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyForbidden_WhenSenderLacksReadPermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        // Org member with no read access at all - unlike the owner, who created/can see the card.
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId));
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 792, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This action is not available - you don't have permission to view this card.", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldRouteCorrectly_WhenCommandHasBotUsernameSuffix()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 793, Type = ChatType.Group };

        // Telegram appends "@botusername" to commands sent in groups with more than one bot -
        // the route must still match, not just the bare "/info".
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info@ai_saved_mesages_bot",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("I couldn't find a saved card or an issue link in that message. An issue link looks like: https://boards.example.com/organizations/acme-a1b2/issues/BRD-185", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyWithIssuePreview_WhenRepliedMessageContainsIssueLink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Existing card content").WithTitle("Existing card title")));

        var space = organization.Spaces[0];
        var orgKey = $"{organization.Slug}-{organization.SlugPostfix}";
        // The pasted link can point at any host - the bot only cares about the
        // /organizations/{orgKey}/issues/{key} path shape, then rebuilds the canonical URL
        // itself (which is why the assertion below uses a differently-shaped expected URL).
        var pastedIssueUrl = $"https://boards.example.com/organizations/{orgKey}/issues/{space.Key}-1";
        var expectedCanonicalUrl = $"https://boards.example.com/organizations/{orgKey}/issues/{space.Key}-1";

        var chat = new Chat { Id = 794, Type = ChatType.Group };

        // The replied-to message isn't itself a tracked TelegramMessage row - it's just a plain
        // chat message that happens to paste an issue link, e.g. someone sharing it manually.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message
                {
                    Id = 1,
                    Chat = chat,
                    Text = $"first task\n{pastedIssueUrl}",
                },
            }
        });

        var replyRequest = host.Requests().OfType<SendMessageRequest>().Single();
        Assert.Contains("Existing card title", replyRequest.Text);
        Assert.DoesNotContain("Existing card content", replyRequest.Text);
        var markup = Assert.IsType<InlineKeyboardMarkup>(replyRequest.ReplyMarkup);
        var button = Assert.Single(Assert.Single(markup.InlineKeyboard));
        Assert.Equal(expectedCanonicalUrl, button.Url);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyWithIssuePreview_WhenRepliedMessageContainsBoardViewIssueLink()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Existing card content").WithTitle("Existing card title")));

        var space = organization.Spaces[0];
        var orgKey = $"{organization.Slug}-{organization.SlugPostfix}";
        // The board view opens a specific issue via a query string rather than the issue's own
        // "/issues/{key}" page - the space/board path segments (BRD/149) aren't parsed, since the
        // issue key in "issue=" already carries the space key and number.
        var pastedBoardUrl = $"https://boards.example.com/organizations/{orgKey}/spaces/{space.Key}/149?issue={space.Key}-1";
        var expectedCanonicalUrl = $"https://boards.example.com/organizations/{orgKey}/issues/{space.Key}-1";

        var chat = new Chat { Id = 797, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message
                {
                    Id = 1,
                    Chat = chat,
                    Text = $"open this from the board\n{pastedBoardUrl}",
                },
            }
        });

        var replyRequest = host.Requests().OfType<SendMessageRequest>().Single();
        Assert.Contains("Existing card title", replyRequest.Text);
        Assert.DoesNotContain("Existing card content", replyRequest.Text);
        var markup = Assert.IsType<InlineKeyboardMarkup>(replyRequest.ReplyMarkup);
        var button = Assert.Single(Assert.Single(markup.InlineKeyboard));
        Assert.Equal(expectedCanonicalUrl, button.Url);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyIssueLinkNotFound_WhenLinkedIssueDoesNotExist()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);

        var space = organization.Spaces[0];
        var issueUrl = $"https://boards.example.com/organizations/{organization.Slug}-{organization.SlugPostfix}/issues/{space.Key}-999";

        var chat = new Chat { Id = 795, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message
                {
                    Id = 1,
                    Chat = chat,
                    Text = issueUrl,
                },
            }
        });

        // Deliberately the same generic message as the "exists but forbidden" case below -
        // distinguishing them would let a pasted link be used to probe whether a given issue key
        // exists in an organization the caller can't otherwise see.
        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal($"{space.Key}-999: not available.", request.Text);
    }

    [Fact]
    public async Task HandleInfo_ShouldReplyIssueLinkForbidden_WhenSenderLacksReadPermissionToLinkedIssue()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        // Org member with no read access at all - unlike the owner, who created/can see the card.
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o
                .AddUser(memberId)
                .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Existing card content").WithTitle("Existing card title")));

        var space = organization.Spaces[0];
        var issueUrl = $"https://boards.example.com/organizations/{organization.Slug}-{organization.SlugPostfix}/issues/{space.Key}-1";

        var chat = new Chat { Id = 796, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/info",
                Chat = chat,
                ReplyToMessage = new Message
                {
                    Id = 1,
                    Chat = chat,
                    Text = issueUrl,
                },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal($"{space.Key}-1: not available.", request.Text);
    }

    [Fact]
    public async Task HandleDelete_ShouldPromptConfirmation_WhenReplyHasCard()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 800, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());

        // /delete only prompts for confirmation - it must not delete anything by itself.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/delete",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var replyRequest = host.Requests().Single<SendMessageRequest>();
        Assert.Equal(1, replyRequest.ReplyParameters!.MessageId);
        Assert.Contains("Hello world", replyRequest.Text);

        var markup = Assert.IsType<InlineKeyboardMarkup>(replyRequest.ReplyMarkup);
        var rows = markup.InlineKeyboard.ToList();
        var confirmButton = Assert.Single(rows[0]);
        Assert.Equal("🗑 Delete", confirmButton.Text);
        Assert.Equal($"/delete/confirm/{issue.Id}", confirmButton.CallbackData);

        Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleDelete_ShouldReplyNotAReply_WhenCommandHasNoReplyToMessage()
    {
        using var host = GetTelegramTestHost();

        var chat = new Chat { Id = 801, Type = ChatType.Group };

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "/delete",
                Chat = chat,
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("Reply to the message whose card you want to delete and send /delete again.", request.Text);
    }

    [Fact]
    public async Task HandleDelete_ShouldReplyNoCardYet_WhenRepliedMessageHasNoCard()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 802, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/delete",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This message hasn't been saved as a card yet - reply to it with /save first.", request.Text);
    }

    [Fact]
    public async Task HandleDelete_ShouldReplyForbidden_WhenSenderLacksDeleteIssuePermission()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var memberId = await testScope.CreateUser(x => x.TelegramId = MemberUser.Id);
        // Member can read but not delete - unlike the owner, who created the card.
        var organization = await testScope.InitializeOrganization(
            ownerId,
            o => o.AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 803, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = MemberUser,
                Id = 2,
                Text = "/delete",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var request = host.Requests().Single<SendMessageRequest>();
        Assert.Equal("This action is not available - you don't have permission to delete this card.", request.Text);
    }

    [Fact]
    public async Task HandleDelete_ShouldDeleteIssue_WhenConfirmButtonTapped()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 804, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/delete",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var promptMessage = host.Requests().Single<SendMessageRequest>();
        var markup = Assert.IsType<InlineKeyboardMarkup>(promptMessage.ReplyMarkup);
        var confirmButton = Assert.Single(markup.InlineKeyboard.ToList()[0]);

        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 3, Chat = chat },
                Data = confirmButton.CallbackData,
            }
        });

        var editRequest = host.Requests().Single<EditMessageTextRequest>();
        Assert.Equal("🗑 Card deleted.", editRequest.Text);

        var deletedIssue = Assert.Single(await db.UserIssues().AsNoTracking().Where(x => x.Id == issue.Id).ToListAsyncLinqToDB());
        Assert.NotNull(deletedIssue.DeletedAt);
    }

    [Fact]
    public async Task HandleDelete_ShouldKeepIssue_WhenCancelButtonTapped()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var chat = new Chat { Id = 805, Type = ChatType.Group };

        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = status.Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 1,
                Text = "Hello world",
                Chat = chat,
            }
        });

        var scope = host.CreateScope();
        var db = scope.GetDatabaseContext();
        var issue = Assert.Single(await db.UserIssues().AsNoTracking().ToListAsyncLinqToDB());

        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = 2,
                Text = "/delete",
                Chat = chat,
                ReplyToMessage = new Message { Id = 1, Chat = chat },
            }
        });

        var promptMessage = host.Requests().Single<SendMessageRequest>();
        var markup = Assert.IsType<InlineKeyboardMarkup>(promptMessage.ReplyMarkup);
        // Confirm is row 0, Cancel (added by AddCancelButton) is the last row.
        var cancelButton = Assert.Single(markup.InlineKeyboard.ToList()[^1]);

        // Cancel reuses the shared close-callback-window handler - it just deletes the prompt.
        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = AdminUser,
                Message = new Message { Id = 3, Chat = chat },
                Data = cancelButton.CallbackData,
            }
        });

        Assert.Single(await db.UserIssues().AsNoTracking().Where(x => x.Id == issue.Id).ToListAsyncLinqToDB());
    }
}