using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.TelegramServices;
using Laraue.Apps.Boards.TelegramServices.Services.GroupChats;
using Laraue.Apps.Boards.TelegramServices.Services.Messages;
using Laraue.Apps.Boards.TelegramServices.Services.Search;
using Laraue.Telegram.NET.Authentication.Extensions;
using Laraue.Telegram.NET.Core;
using Laraue.Telegram.NET.Core.Extensions;
using Laraue.Telegram.NET.Core.Middleware;
using Laraue.Telegram.NET.Core.Routing.Middleware;
using Laraue.Telegram.NET.Localization;
using Laraue.Telegram.NET.Localization.Extensions;
using Laraue.Telegram.NET.UpdatesQueue.EFCore.PostgreSql.Extensions;

namespace Laraue.Apps.Boards.TelegramHost;

public static class WebApplicationBuilderExtensions
{
    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddTelegramOptions(string sectionName)
        {
            // TelegramNetOptions comes from Laraue.Telegram.NET and has no data annotations to validate,
            // so its one required value is checked explicitly.
            builder.AddValidatedOptions<TelegramNetOptions>(
                sectionName,
                o => !string.IsNullOrWhiteSpace(o.Token),
                $"{sectionName}:Token is required.");
            
            return builder;
        }
        
        public WebApplicationBuilder AddApplicationServices()
        {
            builder
                .AddCoreServices()

                // Files of messages saved to cards are kept in Storage like any upload (BRD-413).
                .AddStorageClient()
                .AddAiContentSummarizer();

            builder.AddValidatedOptions<AppOptions>(nameof(AppOptions));
            builder.AddValidatedOptions<WebAppOptions>(nameof(AppOptions));
            
            builder.Services
                .AddTelegramCore()
                .AddEfCorePostgreSqlUpdatesQueue<DatabaseContext>()
                .AddTelegramMiddleware<HandleExceptionsMiddleware>()
                .AddTelegramMiddleware<AutoCallbackResponseMiddleware>()
                .AddTelegramMiddleware<TouchUserMiddleware>()
                .AddTelegramMiddleware<HandlePrivateMessagesMiddleware>()
                .AddTelegramMiddleware<HandleGroupMessageMiddleware>()
                // The library's default provider: the language of the sender's Telegram app, sent with
                // every update, or the default one when it isn't available.
                .AddTelegramRequestLocalization()
                .Configure<TelegramRequestLocalizationOptions>(opt =>
                {
                    opt.AvailableLanguages = InterfaceLanguage.Available
                        .Select(x => x.Code)
                        .ToArray();
                    opt.DefaultLanguage = InterfaceLanguage.Default.Code;
                })
                .AddTelegramAuthentication<Guid, TelegramUserQueryService, RequestContext>();

            builder.Services
                .AddScoped<ITelegramMessageService, TelegramMessageService>()
                .AddScoped<ITelegramMessageServiceRepository, TelegramMessageServiceRepository>()
                .AddScoped<ITelegramCommandsService, TelegramCommandsService>()
                .AddScoped<ITelegramSaveMessageService, TelegramSaveMessageService>()
                .AddScoped<ISaveCommandService, SaveCommandService>()
                .AddScoped<IInfoCommandService, InfoCommandService>()
                .AddScoped<IDeleteCommandService, DeleteCommandService>()
                .AddScoped<IIssuePreviewBuilder, IssuePreviewBuilder>()
                .AddScoped<ILinkDestinationReader, LinkDestinationReader>()
                .AddSingleton<IChatSettingsDocs, ChatSettingsDocs>()
                .AddScoped<IBotTipsService, BotTipsService>()
                .AddScoped<IBotTourService, BotTourService>()
                .AddScoped<IDestinationOptionsReader, DestinationOptionsReader>()
                .AddScoped<IBacklogStatusReader, BacklogStatusReader>()
                .AddScoped<ISaveDestinationPicker, SaveDestinationPicker>()
                .AddSingleton<IIssueLinkParser, IssueLinkParser>()
                .AddSingleton<IEphemeralReplySender, EphemeralReplySender>();

            builder.Services
                .AddScoped<ICoreIssuesService, CoreIssuesService>()
                .AddScoped<ICoreEpicsService, CoreEpicsService>()
                .AddScoped<ICoreEpicStateService, CoreEpicStateService>()
                .AddScoped<ICoreStatusService, CoreStatusService>();

            builder.Services
                .AddScoped<ISearchService, SearchService>()
                .AddSingleton<IIssueUrlBuilder, IssueUrlBuilder>()
                .AddScoped<ITokenFilterRegistry, TokenFilterRegistry>()
                .AddScoped<IQueryTokenFilter, UpdatedTokenFilter>()
                .AddScoped<IQueryTokenFilter, AssigneeTokenFilter>()
                .AddScoped<IQueryTokenFilter, OrganizationTokenFilter>()
                .AddScoped<IQueryTokenFilter, IssueKeyTokenFilter>()
                .AddScoped<IQueryTokenFilter, SpaceTokenFilter>();

            builder.Services
                .AddScoped<IGroupChatService, GroupChatService>()
                .AddScoped<IGroupChatLinkService, GroupChatLinkService>()
                .AddScoped<IGroupChatAdminService, GroupChatAdminService>()
                .AddScoped<IChatMigrationService, ChatMigrationService>();
            
            builder.Services.AddControllers();

            return builder;
        }
    }
}