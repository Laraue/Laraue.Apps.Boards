using Laraue.Apps.Boards.TelegramServices;
using Microsoft.Extensions.Options;
using Moq;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace Laraue.Apps.Boards.IntegrationTests;

public class TelegramCommandsServiceTests
{
    private const string AppUrl = "https://boards.example.com";

    [Fact]
    public async Task HandleStart_ShouldReplyWithoutButtons_WhenBotStarted()
    {
        var botClientMock = new Mock<ITelegramBotClient>();

        botClientMock
            .Setup(x => x.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Message());

        var service = new TelegramCommandsService(
            botClientMock.Object,
            Options.Create(new AppOptions
            {
                Url = AppUrl,
                Icons = new IconsUrls
                {
                    Issue = $"{AppUrl}/icons/issue.png",
                    Organization = $"{AppUrl}/icons/organization.png",
                    User = $"{AppUrl}/icons/user.png",
                    Hint = $"{AppUrl}/icons/hint.png",
                    Space = $"{AppUrl}/icons/space.png",
                },
            }));

        await service.HandleStart(
            new ReplyData(Guid.NewGuid(), 555, 1),
            CancellationToken.None);

        // A short greeting with nothing to press; the first card's introduction links the board and the landing.
        botClientMock.Verify(
            x => x.SendRequest(
                It.Is<SendMessageRequest>(r => r.ReplyMarkup == null && r.Text.Contains("/help")),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
