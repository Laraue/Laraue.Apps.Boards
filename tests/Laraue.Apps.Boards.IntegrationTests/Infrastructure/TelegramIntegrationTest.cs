using System.Collections.Concurrent;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Storage.Internal.Contracts;
using Laraue.Apps.Boards.TelegramHost;
using Laraue.Apps.Boards.TelegramServices.Services.GroupChats;
using Laraue.Apps.Identity.Internal.Contracts;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Laraue.Apps.Boards.IntegrationTests.Infrastructure;

[Collection("IntegrationTest")]
public abstract class TelegramIntegrationTest
{
    protected static AppTelegramTestHost GetTelegramTestHost()
    {
        var builder = WebApplication.CreateBuilder();

        builder.Configuration.AddJsonFile("appsettings.json");

        builder
            .AddTelegramOptions("Telegram")
            .AddApplicationServices()
            .AddDatabaseServices("Postgre");

        var fileStorageMock = new Mock<IFileStorage>();

        builder.Services.AddSingleton(fileStorageMock.Object);

        // Registered last to override the real implementation, which would otherwise hit
        // Telegram's GetChatMember API. AdminUser/MemberUser pick the outcome per test.
        builder.Services.AddScoped<IGroupChatAdminService, FakeGroupChatAdminService>();

        // Overrides the real HTTP-backed implementation, which would otherwise hit a real AI
        // provider. Defaults to echoing the input back as both title and content - tests that need other output should re-Setup
        // it (via Mock.Get on the resolved instance) for their own expectations.
        var aiContentSummarizerMock = new Mock<IAiContentSummarizer>();
        aiContentSummarizerMock.Setup(x => x.MaxOutputTokensCount).Returns(2048);
        aiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string notes, bool _, CancellationToken __) => new AiSummarizationResult(notes, notes, InputTokensCount: 10, OutputTokensCount: 10));
        builder.Services.AddSingleton(aiContentSummarizerMock.Object);

        // Overrides the real gRPC-backed client, which would otherwise try to reach a live
        // Laraue.Apps.Identity instance. Always resolves to a fresh global id - tests that care
        // about the returned id should re-Setup it (via Mock.Get on the resolved instance).
        var identityClientMock = new Mock<UserIdentityService.UserIdentityServiceClient>();
        identityClientMock
            .Setup(x => x.GetUserProfileAsync(
                It.IsAny<GetUserProfileRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns((GetUserProfileRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                GrpcTestHelpers.AsyncUnaryCallOf(TestUsers.GetIdentityProfile(request.UserId)));
        identityClientMock
            .Setup(x => x.CreateUserIfNotExistsAsync(
                It.IsAny<CreateUserIfNotExistsRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns((CreateUserIfNotExistsRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                GrpcTestHelpers.CreatedUser(request.HasSource ? request.Source : null));
        builder.Services.AddSingleton(identityClientMock.Object);

        // Overrides the real gRPC-backed implementation, which would otherwise try to reach a
        // live Billing service. Defaults to a random successful reservation - /aisave tests that
        // care about the reserve/commit/cancel calls made should re-Setup/Verify it themselves.
        var billingTokenClientMock = new Mock<IBillingTokenClient>();
        billingTokenClientMock
            .Setup(x => x.ReserveTokensAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
        builder.Services.AddSingleton(billingTokenClientMock.Object);

        // Overrides the real gRPC-backed implementation. Defaults to an unlimited subscription
        // (both limits null) so existing tests aren't tripped up by IUsageLimitService's checks -
        // tests asserting on plan/limit details should re-Setup it themselves.
        var billingSubscriptionClientMock = new Mock<IBillingSubscriptionClient>();
        var unlimitedSubscription = new ActiveSubscriptionInfo { Code = "test", IsPersonal = true, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) };
        billingSubscriptionClientMock
            .Setup(x => x.GetActiveSubscriptionAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlimitedSubscription);
        billingSubscriptionClientMock
            .Setup(x => x.GetActivePersonalSubscriptionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlimitedSubscription);
        builder.Services.AddSingleton(billingSubscriptionClientMock.Object);

        // Telegram file downloads (e.g. a document sent to the bot, checked by its content) get what a test put
        // in the host's FileContents instead of reaching Telegram.
        var fileContents = new Dictionary<string, byte[]>();
        var downloadedFileIds = new ConcurrentQueue<string>();
        builder.Services.AddHttpClient(Options.DefaultName)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeTelegramFileContentHttpMessageHandler(
                fileContents,
                downloadedFileIds));

        // Files of messages saved to cards are moved to Storage (BRD-413).
        var storageClient = new FakeStorageServiceClient();
        builder.Services.AddSingleton<StorageService.StorageServiceClient>(storageClient);
        builder.Services.AddHttpClient(StorageFilesService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeStorageHttpHandler(storageClient));

        return new AppTelegramTestHost(builder.Services, fileContents, downloadedFileIds);
    }

    protected static User DefaultUser => new()
    {
        Id = 1,
        Username = "test_user",
    };

    protected static User AdminUser => new()
    {
        Id = FakeGroupChatAdminService.AdminTelegramUserId,
        Username = "admin_user",
    };

    protected static User MemberUser => new()
    {
        Id = FakeGroupChatAdminService.MemberTelegramUserId,
        Username = "member_user",
    };

    protected static Chat PrivateChat => new()
    {
        Type = ChatType.Private,
    };

    protected static Chat GroupChat => new()
    {
        Type = ChatType.Group,
    };
}