using Laraue.Apps.Boards.TelegramServices.Resources;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Laraue.Apps.Boards.TelegramServices;

public interface ITelegramCommandsService
{
    Task HandleStart(
        ReplyData replyData,
        CancellationToken cancellationToken);
}

public class TelegramCommandsService(
    ITelegramBotClient client,
    IOptions<AppOptions> options)
    : ITelegramCommandsService
{
    public Task HandleStart(ReplyData replyData, CancellationToken cancellationToken)
    {
        return client.SendMessage(
            replyData.TelegramId,
            Phrases.Start,
            linkPreviewOptions: new LinkPreviewOptions
            {
                IsDisabled = true,
            },
            cancellationToken: cancellationToken);
    }
}