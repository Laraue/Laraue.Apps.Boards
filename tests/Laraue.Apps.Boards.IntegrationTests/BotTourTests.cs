using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Telegram.NET.Testing;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Laraue.Telegram.NET.Testing.Mocks;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using User = Telegram.Bot.Types.User;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// BRD-408: an introduction sent once after a user's first card, and /help - the tour of the bot's features, one
/// message paged with Back / Next.
/// </summary>
public class BotTourTests : TelegramIntegrationTest
{
    private const int TourMessageId = 500;

    private static Chat DefaultUserChat => new() { Id = DefaultUser.Id, Type = ChatType.Private };

    [Fact]
    public async Task HandleTextMessage_ShouldSendIntroductionOnce_WhenUserSavesTheFirstMessages()
    {
        using var host = GetTelegramTestHost();

        await SendNotes(host, DefaultUser, DefaultUserChat, 3);

        var intro = Assert.Single(Intros(host));
        Assert.Equal(DefaultUser.Id, intro.ChatId.Identifier);
        Assert.StartsWith("🎉 Nice, your first card is saved to «", intro.Text);
        Assert.Contains("deleting the message keeps the card", intro.Text);
        Assert.Contains("/help", intro.Text);
        // Where the card went: the space's backlog, and the landing for more.
        var buttons = Assert.IsType<InlineKeyboardMarkup>(intro.ReplyMarkup).InlineKeyboard.SelectMany(x => x).ToList();
        Assert.Equal(["📋 Open board", "📖 Read more"], buttons.Select(x => x.Text));
        Assert.Contains("/spaces/", buttons[0].Url);
        Assert.EndsWith("/backlog", buttons[0].Url);
        Assert.Equal("https://boards.example.com", buttons[1].Url);

        var db = host.CreateScope().GetDatabaseContext();
        var message = Assert.Single(await db.UserBotMessages.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(BotMessageKind.Tour, message.Kind);
        Assert.Equal(BotMessageStatus.Sent, message.Status);
    }

    [Fact]
    public async Task HandleHelpCommand_ShouldSendFirstHint_WhenUserAsksAnyTime()
    {
        using var host = GetTelegramTestHost();

        // Even before the introduction: the command doesn't save a card.
        await host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "/help",
                Chat = DefaultUserChat,
                Date = DateTime.UtcNow,
                Entities = [new MessageEntity { Type = MessageEntityType.BotCommand, Offset = 0, Length = 6 }],
            },
        });

        var hint = Assert.Single(Tours(host));
        Assert.Equal(DefaultUser.Id, hint.ChatId.Identifier);
        Assert.StartsWith("⚙️ Chat modes", hint.Text);
        Assert.EndsWith("1 / 3", hint.Text);
        var rows = Assert.IsType<InlineKeyboardMarkup>(hint.ReplyMarkup).InlineKeyboard.ToList();
        // The docs link, then Next only (no Back on the first hint).
        Assert.Equal(
            "https://boards.example.com/documentation/integrations/telegram-chat-settings#use-cases",
            Assert.Single(rows[0]).Url);
        Assert.Equal("/tour/2", Assert.Single(rows[1]).CallbackData);
        // "Got it" is on every hint.
        Assert.Equal(["/tour-done"], rows[2].Select(x => x.CallbackData));
        Assert.Empty(Intros(host));
    }

    [Fact]
    public async Task HandleTextMessage_ShouldNotSendIntroduction_WhenUserHadItBefore()
    {
        using var host = GetTelegramTestHost();

        // An existing user: the first note signs them up and sends the tour; the row is the "had it" mark.
        await SendNotes(host, DefaultUser, DefaultUserChat, 1);
        Assert.Single(Intros(host));

        await SendNotes(host, DefaultUser, DefaultUserChat, 2, firstId: 2);

        Assert.Single(Intros(host));
    }

    [Fact]
    public async Task HandleGroupMessage_ShouldNotSendIntroduction_WhenCardIsFromAGroup()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(ownerId);
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = -100777,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = ownerId,
            SaveMode = SaveMode.EachMessage,
            ReplyMode = ReplyMode.Reaction,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await SendNotes(host, AdminUser, new Chat { Id = -100777, Type = ChatType.Group, Title = "Team" }, 2);

        Assert.Empty(Intros(host));
        var db = host.CreateScope().GetDatabaseContext();
        Assert.Empty(await db.UserBotMessages.AsNoTracking().ToListAsyncLinqToDB());
    }

    [Fact]
    public async Task HandleTextMessage_ShouldSendRussianIntroduction_WhenUserWritesInRussian()
    {
        using var host = GetTelegramTestHost();
        var user = DefaultUser;
        user.LanguageCode = "ru";

        await SendNotes(host, user, DefaultUserChat, 1);

        var intro = Assert.Single(Intros(host));
        Assert.StartsWith("🎉 Отлично, первая карточка сохранена в «", intro.Text);
        Assert.Contains("/help", intro.Text);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldRecordFailedIntroductionAndStillSave_WhenBotCannotWriteToUser()
    {
        using var host = GetTelegramTestHost();
        // The mocked client runs this before every request: refuse the introduction, as Telegram does for a user who
        // blocked the bot.
        ((TelegramBotClientMock)host.CreateScope().ServiceProvider.GetRequiredService<ITelegramBotClient>())
            .OnMakingApiRequest +=
            (_, args, _) => args.Request is SendMessageRequest request && request.Text.StartsWith("🎉")
                ? throw new ApiRequestException("Forbidden: bot was blocked by the user", 403)
                : ValueTask.CompletedTask;

        await SendNotes(host, DefaultUser, DefaultUserChat, 2);

        var db = host.CreateScope().GetDatabaseContext();
        var message = Assert.Single(await db.UserBotMessages.AsNoTracking().ToListAsyncLinqToDB());
        Assert.Equal(BotMessageStatus.Failed, message.Status);
        // Both notes became cards, though the introduction could not be sent.
        Assert.Equal(2, await db.Issues.CountAsync(x => x.TelegramMessage != null));
    }

    [Fact]
    public async Task HandleTourCallback_ShouldShowNextAndPreviousHints_WhenButtonsTapped()
    {
        using var host = GetTelegramTestHost();

        await PressAsync(host, DefaultUser, "/tour/2");

        var second = host.Requests().OfType<EditMessageTextRequest>().Single();
        Assert.Equal(TourMessageId, second.MessageId);
        Assert.StartsWith("👥 A separate chat", second.Text);
        Assert.Contains("add the bot", second.Text);
        Assert.DoesNotContain("/link", second.Text);
        Assert.EndsWith("2 / 3", second.Text);
        var rows = Assert.IsType<InlineKeyboardMarkup>(second.ReplyMarkup).InlineKeyboard.ToList();
        Assert.Equal(
            "https://boards.example.com/documentation/integrations/telegram-chat-settings#team-group",
            Assert.Single(rows[0]).Url);
        Assert.Equal(["/tour/1", "/tour/3"], rows[1].Select(x => x.CallbackData));
        Assert.Equal(["/tour-done"], rows[2].Select(x => x.CallbackData));

        await PressAsync(host, DefaultUser, "/tour/1");

        var first = host.Requests().OfType<EditMessageTextRequest>().Last();
        Assert.StartsWith("⚙️ Chat modes", first.Text);
        Assert.Contains("first space", first.Text);
        Assert.Contains("/link", first.Text);
        Assert.EndsWith("1 / 3", first.Text);
    }

    [Fact]
    public async Task HandleTourCallback_ShouldOfferBackAndGotIt_WhenLastHintIsShown()
    {
        using var host = GetTelegramTestHost();

        await PressAsync(host, DefaultUser, "/tour/3");

        var last = host.Requests().OfType<EditMessageTextRequest>().Single();
        Assert.StartsWith("🔎 Inline search", last.Text);
        Assert.EndsWith("3 / 3", last.Text);
        var rows = Assert.IsType<InlineKeyboardMarkup>(last.ReplyMarkup).InlineKeyboard.ToList();
        // A button puts the bot's name into the input (an empty query) next to the docs link.
        var searchRow = rows[0].ToArray();
        Assert.Equal("🔎 Try it", searchRow[0].Text);
        Assert.Equal(string.Empty, searchRow[0].SwitchInlineQueryCurrentChat);
        Assert.Equal(
            "https://boards.example.com/documentation/integrations/telegram-inline-search",
            searchRow[1].Url);
        // Nothing after the last hint, so Back only, then "Got it".
        Assert.Equal("/tour/2", Assert.Single(rows[1]).CallbackData);
        var gotIt = Assert.Single(rows[2]);
        Assert.Equal("/tour-done", gotIt.CallbackData);
        Assert.Equal("Got it", gotIt.Text);
    }

    [Fact]
    public async Task HandleTourCallback_ShouldDeleteTheMessage_WhenGotItTapped()
    {
        using var host = GetTelegramTestHost();

        await PressAsync(host, DefaultUser, "/tour-done");

        var deleted = host.Requests().OfType<DeleteMessageRequest>().Single();
        Assert.Equal(TourMessageId, deleted.MessageId);
        Assert.Equal(DefaultUser.Id, deleted.ChatId.Identifier);
    }

    [Fact]
    public async Task HandleTourCallback_ShouldClampPage_WhenPageIsOutOfRange()
    {
        using var host = GetTelegramTestHost();

        await PressAsync(host, DefaultUser, "/tour/99");

        Assert.EndsWith("3 / 3", host.Requests().OfType<EditMessageTextRequest>().Single().Text);
    }

    [Fact]
    public async Task HandleTourCallback_ShouldIgnoreThePress_WhenAnotherUserTapsTheButton()
    {
        using var host = GetTelegramTestHost();

        // The tour was sent to DefaultUser's private chat; someone else taps a button on a forward of it.
        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "1",
                From = MemberUser,
                Message = new Message { Id = TourMessageId, Chat = DefaultUserChat },
                Data = "/tour/3",
            },
        });
        await host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "2",
                From = MemberUser,
                Message = new Message { Id = TourMessageId, Chat = DefaultUserChat },
                Data = "/tour-done",
            },
        });

        Assert.Empty(host.Requests().OfType<EditMessageTextRequest>());
        Assert.Empty(host.Requests().OfType<DeleteMessageRequest>());
    }

    private static Task PressAsync(AppTelegramTestHost host, User from, string data)
    {
        return host.SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(),
                From = from,
                Message = new Message { Id = TourMessageId, Chat = new Chat { Id = from.Id, Type = ChatType.Private } },
                Data = data,
            },
        });
    }

    private static async Task SendNotes(AppTelegramTestHost host, User from, Chat chat, int count, int firstId = 1)
    {
        for (var id = firstId; id < firstId + count; id++)
        {
            await host.SendUpdateAsync(new Update
            {
                Message = new Message { From = from, Id = id, Text = $"Note {id}", Chat = chat, Date = DateTime.UtcNow },
            });
        }
    }

    private static List<SendMessageRequest> Tours(AppTelegramTestHost host)
    {
        return host.Requests().OfType<SendMessageRequest>().Where(x => x.Text.Contains(" / 3")).ToList();
    }

    private static List<SendMessageRequest> Intros(AppTelegramTestHost host)
    {
        return host.Requests().OfType<SendMessageRequest>().Where(x => x.Text.StartsWith("🎉")).ToList();
    }
}
