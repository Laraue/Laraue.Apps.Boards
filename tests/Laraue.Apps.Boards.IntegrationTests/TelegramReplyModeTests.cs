using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Telegram.NET.Testing;
using LinqToDB.EntityFrameworkCore;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// BRD-361: a new user's personal chat answers a saved message with the card's link instead of a 👍; chats linked
/// before keep reactions.
/// </summary>
public class TelegramReplyModeTests : TelegramIntegrationTest
{
    // A private chat's id is the user's own Telegram id.
    private static Chat DefaultUserChat => new() { Id = DefaultUser.Id, Type = ChatType.Private };

    [Fact]
    public async Task HandleTextMessage_ShouldStartNewPersonalChatInLinkMode_WhenUserSignsUp()
    {
        using var host = GetTelegramTestHost();

        await SendText(host, 1, "First note");

        var db = host.CreateScope().GetDatabaseContext();
        var linkedChat = Assert.Single(await db.LinkedTelegramChats.ToListAsyncLinqToDB());
        Assert.Equal(ReplyMode.IssueLink, linkedChat.ReplyMode);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldReplyWithLink_WhenChatIsInLinkMode()
    {
        using var host = GetTelegramTestHost();

        await SendText(host, 1, "First note");

        Assert.Empty(host.Requests().OfType<SetMessageReactionRequest>());

        var reply = Replies(host).Single();
        Assert.Equal(1, reply.ReplyParameters?.MessageId);
        Assert.Contains("First note", reply.Text);

        var row = Assert.Single(Assert.IsType<InlineKeyboardMarkup>(reply.ReplyMarkup).InlineKeyboard);
        var openButton = Assert.Single(row);
        Assert.Equal("🔗 Open issue", openButton.Text);
        Assert.NotNull(openButton.Url);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldReplyWithLinkToEachNewCard_WhenChatIsInLinkMode()
    {
        using var host = GetTelegramTestHost();

        await SendText(host, 1, "First note");
        await SendText(host, 2, "Second note");

        Assert.Empty(host.Requests().OfType<SetMessageReactionRequest>());

        var replies = Replies(host);
        Assert.Equal([1, 2], replies.Select(x => x.ReplyParameters?.MessageId));
    }

    [Fact]
    public async Task HandleEditedMessage_ShouldReactWithHeart_WhenChatIsInLinkMode()
    {
        using var host = GetTelegramTestHost();

        await SendText(host, 1, "First note");
        await host.SendUpdateAsync(new Update
        {
            EditedMessage = new Message
            {
                From = DefaultUser,
                Id = 1,
                Text = "First note, edited",
                Chat = DefaultUserChat,
            }
        });

        // Only the new card got a reply - an edit is confirmed with a reaction, not another link.
        Assert.Single(Replies(host));

        var reaction = host.Requests().Single<SetMessageReactionRequest>();
        Assert.Equal("❤", Assert.IsType<ReactionTypeEmoji>(Assert.Single(reaction.Reaction!)).Emoji);
    }

    [Fact]
    public async Task HandleTextMessage_ShouldReactOnly_WhenExistingChatKeepsDefaultReplyMode()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        // A chat linked before BRD-361: the column's default, Reaction.
        var userId = await testScope.CreateUser(x => x.TelegramId = DefaultUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = DefaultUser.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await SendText(host, 1, "Old user note");

        Assert.Empty(Replies(host));
        var reaction = host.Requests().Single<SetMessageReactionRequest>();
        Assert.Equal("👍", Assert.IsType<ReactionTypeEmoji>(Assert.Single(reaction.Reaction!)).Emoji);
    }

    [Fact]
    public async Task HandleSave_ShouldReactInsteadOfLinking_WhenChatIsInReactionMode()
    {
        using var host = GetTelegramTestHost();
        var testScope = host.CreateTestScope();

        var userId = await testScope.CreateUser(x => x.TelegramId = AdminUser.Id);
        var organization = await testScope.InitializeOrganization(userId);
        var chat = new Chat { Id = 900, Type = ChatType.Group };
        testScope.Database.Add(new LinkedTelegramChat
        {
            ExternalChatId = chat.Id,
            OrganizationId = organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = organization.GetStatus(0, 0, 0).Id,
            OwnerId = userId,
            SaveMode = SaveMode.BotMentionedMessages,
            ReplyMode = ReplyMode.Reaction,
            LinkedAt = DateTime.UtcNow,
        });
        await testScope.Database.SaveChangesAsync();

        await host.SendUpdateAsync(new Update
        {
            Message = new Message { From = AdminUser, Id = 5, Text = "Hello world", Chat = chat },
        });

        await SendSave(host, chat, commandId: 6, repliedId: 5);
        await SendSave(host, chat, commandId: 7, repliedId: 5);

        // Both saves are confirmed on the saved message itself: 👍 for the new card, ❤ for the repeat that
        // updated it. No link reply.
        Assert.Empty(Replies(host));

        var reactions = host.Requests().OfType<SetMessageReactionRequest>().ToList();
        Assert.All(reactions, x => Assert.Equal(5, x.MessageId));
        Assert.Equal(
            ["👍", "❤"],
            reactions.Select(x => Assert.IsType<ReactionTypeEmoji>(Assert.Single(x.Reaction!)).Emoji));

        var db = host.CreateScope().GetDatabaseContext();
        Assert.Single(await db.Issues.ToListAsyncLinqToDB());
    }

    private static Task SendSave(AppTelegramTestHost host, Chat chat, int commandId, int repliedId)
    {
        return host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = AdminUser,
                Id = commandId,
                Text = "/save",
                Chat = chat,
                ReplyToMessage = new Message { Id = repliedId, Chat = chat },
            }
        });
    }

    private static Task SendText(AppTelegramTestHost host, int messageId, string text)
    {
        return host.SendUpdateAsync(new Update
        {
            Message = new Message
            {
                From = DefaultUser,
                Id = messageId,
                Text = text,
                Chat = DefaultUserChat,
            }
        });
    }

    /// <summary>
    /// The messages the bot sent, without the one-time introduction (BRD-408) that follows a new user's first card.
    /// </summary>
    private static List<SendMessageRequest> Replies(AppTelegramTestHost host)
    {
        return host.Requests().OfType<SendMessageRequest>().Where(x => !x.Text.StartsWith("🎉")).ToList();
    }
}
