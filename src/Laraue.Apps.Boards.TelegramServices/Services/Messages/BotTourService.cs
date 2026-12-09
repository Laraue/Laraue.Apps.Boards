using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.TelegramServices.Resources;
using Laraue.Apps.Boards.TelegramServices.Services.GroupChats;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Telegram.NET.Core.Routing;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Laraue.Apps.Boards.TelegramServices.Services.Messages;

/// <summary>
/// The bot's tour (BRD-408): after a user's first card from their private chat the bot sends a short introduction
/// (once per user) that points to /help. /help, any time, sends one message with a hint; Back / Next edit that same
/// message to the previous or next hint. Tips (BRD-367) keep reacting to habits; this is the overview.
/// </summary>
public interface IBotTourService
{
    /// <summary>
    /// Called after a card from a Telegram message was created and confirmed. Sends the introduction if the user
    /// hasn't had it and the card came from their private chat; never throws (except on cancellation), so saving is never
    /// affected.
    /// </summary>
    /// <returns>Whether the introduction was sent now.</returns>
    Task<bool> AfterCardCreated(Guid userId, long externalChatId, CancellationToken cancellationToken);

    /// <summary>
    /// /help: sends the tour's first hint to the chat, whether or not the user saw the introduction.
    /// </summary>
    Task SendHelp(long chatId, CancellationToken cancellationToken);

    /// <summary>
    /// A Back / Next press: shows <paramref name="page"/> (1-based, clamped to the tour's pages) in the same message.
    /// </summary>
    Task HandlePage(CallbackQuery callbackQuery, int page, CancellationToken cancellationToken);

    /// <summary>
    /// "Got it", on every hint: closes the tour by deleting its message.
    /// </summary>
    Task HandleDone(CallbackQuery callbackQuery, CancellationToken cancellationToken);
}

public sealed class BotTourService(
    DatabaseContext context,
    ITelegramBotClient botClient,
    IChatSettingsDocs docs,
    IOptions<AppOptions> appOptions,
    IDateTimeProvider dateTimeProvider,
    ILogger<BotTourService> logger)
    : IBotTourService
{
    public const int PageCount = 3;

    public async Task<bool> AfterCardCreated(Guid userId, long externalChatId, CancellationToken cancellationToken)
    {
        try
        {
            return await SendIfFirst(userId, externalChatId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Sending the tour to user {UserId} failed", userId);
            return false;
        }
    }

    private async Task<bool> SendIfFirst(Guid userId, long externalChatId, CancellationToken cancellationToken)
    {
        // A group's id is negative; the tour goes only after a save from the user's own private chat.
        if (externalChatId < 0)
            return false;

        // The common case: the user already had it.
        if (await context.UserBotMessages.AnyAsync(
                x => x.UserId == userId && x.Kind == BotMessageKind.Tour,
                cancellationToken))
        {
            return false;
        }

        var telegramId = await context.Users
            .Where(x => x.Id == userId)
            .Select(x => x.TelegramId)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (telegramId is null || telegramId.Value != externalChatId)
            return false;

        // The card just saved tells where it went; without it there's nothing to say.
        var card = await context.ActiveIssues()
            .Where(x => x.TelegramMessage!.ExternalChatId == externalChatId && x.TelegramMessage.SenderId == userId)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new
            {
                SpaceName = x.IssueNumber!.Space!.Name,
                SpaceKey = x.IssueNumber.Space.Key,
                OrganizationSlug = x.IssueNumber.Space.Organization!.Slug,
                OrganizationSlugPostfix = x.IssueNumber.Space.Organization.SlugPostfix,
            })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (card is null)
            return false;

        // Claimed first, so two saves at once send it once.
        if (!await context.TryClaimBotMessage(userId, BotMessageKind.Tour, dateTimeProvider.UtcNow, cancellationToken))
            return false;

        try
        {
            var appUrl = appOptions.Value.Url.TrimEnd('/');
            var boardUrl = appUrl + WebAppPaths.SpaceBacklog(card.OrganizationSlug, card.OrganizationSlugPostfix, card.SpaceKey);

            await botClient.SendMessage(
                telegramId.Value,
                string.Format(Phrases.TourIntro, card.SpaceName),
                replyMarkup: new InlineKeyboardMarkup(
                    InlineKeyboardButton.WithUrl(Phrases.TourOpenBoard, boardUrl),
                    InlineKeyboardButton.WithUrl(Phrases.DocsReadMoreButton, appUrl)),
                cancellationToken: cancellationToken);

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "The tour introduction to user {UserId} wasn't delivered", userId);

            var error = ex.Message.Length > UserBotMessage.ErrorMaxLength
                ? ex.Message[..UserBotMessage.ErrorMaxLength]
                : ex.Message;

            await context.UserBotMessages
                .Where(x => x.UserId == userId && x.Kind == BotMessageKind.Tour)
                .ExecuteUpdateAsync(
                    u => u
                        .SetProperty(x => x.Status, BotMessageStatus.Failed)
                        .SetProperty(x => x.Error, error),
                    cancellationToken);

            return false;
        }
    }

    public async Task SendHelp(long chatId, CancellationToken cancellationToken)
    {
        await botClient.SendMessage(chatId, Text(1), replyMarkup: Keyboard(1), cancellationToken: cancellationToken);
    }

    public async Task HandlePage(CallbackQuery callbackQuery, int page, CancellationToken cancellationToken)
    {
        if (!IsTourRecipient(callbackQuery, out var message))
            return;

        page = Math.Clamp(page, 1, PageCount);

        try
        {
            await botClient.EditMessageText(
                message.Chat.Id,
                message.MessageId,
                Text(page),
                replyMarkup: Keyboard(page),
                cancellationToken: cancellationToken);
        }
        // A double tap asks for the page that is already shown.
        catch (ApiRequestException ex) when (ex.Message.Contains("message is not modified"))
        {
        }
    }

    public async Task HandleDone(CallbackQuery callbackQuery, CancellationToken cancellationToken)
    {
        if (!IsTourRecipient(callbackQuery, out var message))
            return;

        try
        {
            await botClient.DeleteMessage(message.Chat.Id, message.MessageId, cancellationToken);
        }
        // Telegram doesn't let a bot delete an old enough message (or one already deleted): take the buttons away.
        catch (ApiRequestException)
        {
            try
            {
                await botClient.EditMessageReplyMarkup(
                    message.Chat.Id,
                    message.MessageId,
                    replyMarkup: null,
                    cancellationToken: cancellationToken);
            }
            catch (ApiRequestException ex)
            {
                logger.LogInformation(ex, "The tour message {MessageId} couldn't be closed", message.MessageId);
            }
        }
    }

    /// <summary>
    /// The tour lives in the user's private chat, where the chat id is the user's own id: a press from anyone else
    /// (the message forwarded, or a button in another chat) is ignored.
    /// </summary>
    private static bool IsTourRecipient(CallbackQuery callbackQuery, out Message message)
    {
        message = callbackQuery.Message!;

        return callbackQuery.Message is not null && callbackQuery.From.Id == callbackQuery.Message.Chat.Id;
    }

    private static string Text(int page)
    {
        return $"{Title(page)}\n\n{HintText(page)}\n\n{string.Format(Phrases.TourProgress, page, PageCount)}";
    }

    private InlineKeyboardMarkup Keyboard(int page)
    {
        var rows = new List<InlineKeyboardButton[]>();

        // The hints about the chat's modes and about groups have docs sections.
        if (page == 1)
            rows.Add([docs.ReadMoreButton(ChatSettingsDocs.Anchors.UseCases)]);

        if (page == 2)
            rows.Add([docs.ReadMoreButton(ChatSettingsDocs.Anchors.TeamGroup)]);

        // The inline search hint: a button that puts the bot's name into the message input of this chat, so the user
        // doesn't type it (tapping @name in a text would open the bot's profile instead).
        if (page == 3)
            rows.Add(
            [
                InlineKeyboardButton.WithSwitchInlineQueryCurrentChat(Phrases.TourTrySearch, string.Empty),
                docs.InlineSearchReadMoreButton(),
            ]);

        var navigation = new List<InlineKeyboardButton>();

        if (page > 1)
            navigation.Add(PageButton(page - 1, Phrases.TourBack));

        if (page < PageCount)
            navigation.Add(PageButton(page + 1, Phrases.TourNext));

        rows.Add(navigation.ToArray());

        // On every hint, so the tour can be closed from wherever the user stops.
        rows.Add([new CallbackRoutePath(TelegramRoutes.TourDone).ToInlineKeyboardButton(Phrases.TourDone)]);

        return new InlineKeyboardMarkup(rows);
    }

    private static InlineKeyboardButton PageButton(int page, string text)
    {
        return new CallbackRoutePath(TelegramRoutes.Tour)
            .WithPathParameter(TelegramRoutes.Parameters.Page, page.ToString())
            .ToInlineKeyboardButton(text);
    }

    private static string Title(int page) => page switch
    {
        1 => Phrases.TourHint1Title,
        2 => Phrases.TourHint2Title,
        _ => Phrases.TourHint3Title,
    };

    private static string HintText(int page) => page switch
    {
        1 => Phrases.TourHint1Text,
        2 => Phrases.TourHint2Text,
        _ => Phrases.TourHint3Text,
    };
}
