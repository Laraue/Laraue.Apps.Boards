using Laraue.Apps.Boards.TelegramServices;
using Laraue.Apps.Boards.TelegramServices.Services.Messages;
using Laraue.Telegram.NET.Abstractions.Request;
using Laraue.Telegram.NET.Core.Routing;
using Laraue.Telegram.NET.Core.Routing.Attributes;

namespace Laraue.Apps.Boards.TelegramHost.Controllers;

public class TourController(IBotTourService tourService) : TelegramController
{
    [TelegramCallbackRoute(TelegramRoutes.Tour)]
    public Task HandlePage(
        RequestContext requestContext,
        [FromPath(TelegramRoutes.Parameters.Page)] int page,
        CancellationToken cancellationToken)
    {
        return tourService.HandlePage(requestContext.Update.CallbackQuery!, page, cancellationToken);
    }

    [TelegramCallbackRoute(TelegramRoutes.TourDone)]
    public Task HandleDone(RequestContext requestContext, CancellationToken cancellationToken)
    {
        return tourService.HandleDone(requestContext.Update.CallbackQuery!, cancellationToken);
    }
}
