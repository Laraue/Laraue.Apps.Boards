using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// What sign-up puts in the new personal organization instead of the setup window (BRD-398): the "My tasks" space
/// and a "Getting started" board with five hint cards.
/// </summary>
[Collection("IntegrationTest")]
public class SignUpOnboardingTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<SpacesController> _spacesController = host.Controller<SpacesController>();
    private readonly Proxy<OrganizationsController> _organizationsController =
        host.Controller<OrganizationsController>();

    [Fact]
    public async Task SignUp_ShouldCreateGettingStartedBoard_WhenSignedUpWithTelegramOnWeb()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(101, "web_user", "Web", "User", "en"));

        var workspace = await LoadWorkspace(testScope, userId);

        Assert.NotNull(workspace.Organization.SetupCompletedAt);
        Assert.Equal(SignUpVia.Web, workspace.User.SignUpVia);

        Assert.Equal("My tasks", workspace.Space.Name);
        Assert.Equal("TSK", workspace.Space.Key);
        Assert.Equal("Backlog", workspace.Backlog.Name);

        Assert.Equal("Getting started", workspace.Board.Name);
        Assert.Equal(EpicStatus.New, workspace.Board.Status);
        Assert.Equal(
            [
                ("To Do", StatusCategory.Created),
                ("In Progress", StatusCategory.InProgress),
                ("Done", StatusCategory.Completed),
            ],
            workspace.Board.Statuses!
                .OrderBy(x => x.SortOrder)
                .Select(x => (x.Name, x.Category)));

        Assert.Equal(
            [
                (1, OnboardingHint.Drag, "Drag this card to Done"),
                (2, OnboardingHint.Telegram, "Forward a message to @msgboard_bot and it becomes an issue"),
                (3, OnboardingHint.OpenIssue, "Open this issue and leave a comment"),
                (4, OnboardingHint.CreateIssue, "Add your first issue"),
                (5, OnboardingHint.Invite, "Invite a colleague"),
            ],
            workspace.Cards.Select(x => (x.Number, x.Hint, x.Issue.Title)));

        Assert.All(workspace.Cards, card =>
        {
            Assert.Equal("To Do", card.StatusName);
            Assert.Equal(IssueCreatedVia.Onboarding, card.Issue.CreatedVia);
            Assert.Equal(userId, card.Issue.OwnerId);
            Assert.Equal(userId, card.Issue.AssigneeId);
        });

        // Connected, but never wrote to the bot.
        Assert.StartsWith("Forward any message to [@msgboard_bot]", workspace.TelegramCard.Issue.Content);
        // Where forwarded messages land is a link to the space's backlog.
        var organizationKey = $"{workspace.Organization.Slug}-{workspace.Organization.SlugPostfix}";
        Assert.Contains(
            $"[the backlog of \"My tasks\"](/organizations/{organizationKey}/spaces/TSK/backlog)",
            workspace.TelegramCard.Issue.Content);
    }

    [Fact]
    public async Task SignUp_ShouldWriteBoardInRussian_WhenSignInLanguageIsRussian()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(102, "ru_user", "Иван", null, "ru"));

        var workspace = await LoadWorkspace(testScope, userId);

        Assert.Equal("Мои задачи", workspace.Space.Name);
        Assert.Equal("TSK", workspace.Space.Key);
        Assert.Equal("Бэклог", workspace.Backlog.Name);
        Assert.Equal("Знакомство", workspace.Board.Name);
        Assert.Equal(
            ["К выполнению", "В работе", "Готово"],
            workspace.Board.Statuses!
                .OrderBy(x => x.SortOrder)
                .Select(x => x.Name));
        Assert.Equal("Перетащите эту карточку в «Готово»", workspace.Cards[0].Issue.Title);
        Assert.StartsWith("Перешлите боту [@msgboard_bot]", workspace.TelegramCard.Issue.Content);
    }

    [Fact]
    public async Task SignUp_ShouldAskToConnectTelegram_WhenSignedUpWithGoogle()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new GoogleUserProfile("google-onboarding", "user@example.com", "User", "User", null, "en"));

        var workspace = await LoadWorkspace(testScope, userId);

        Assert.Equal(SignUpVia.Web, workspace.User.SignUpVia);
        Assert.Equal("To Do", workspace.TelegramCard.StatusName);
        Assert.StartsWith("1. Connect Telegram", workspace.TelegramCard.Issue.Content);
    }

    [Fact]
    public async Task SignUp_ShouldCreateTelegramCardDone_WhenSignedUpViaBot()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(103, "bot_user", "Bot", "User", "en"),
            SignUpVia.Bot);

        var workspace = await LoadWorkspace(testScope, userId);

        Assert.Equal(SignUpVia.Bot, workspace.User.SignUpVia);
        Assert.Equal("Done", workspace.TelegramCard.StatusName);
        Assert.StartsWith("You already use the bot", workspace.TelegramCard.Issue.Content);
        // Their messages are issues already, so the card is about adding one in the app.
        var createIssueCard = Assert.Single(workspace.Cards, x => x.Hint == OnboardingHint.CreateIssue);
        Assert.Equal("Add an issue in the app", createIssueCard.Issue.Title);
        Assert.StartsWith("The messages you send the bot become issues.", createIssueCard.Issue.Content);
        Assert.All(
            workspace.Cards.Where(x => x.Hint != OnboardingHint.Telegram),
            card => Assert.Equal("To Do", card.StatusName));

        // One card done, the rest not: the board is under way.
        Assert.Equal(EpicStatus.Active, workspace.Board.Status);
    }

    [Fact]
    public async Task SignUp_ShouldNumberUsersFirstIssueAfterHintCards_Always()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(104, "first_issue", "First", "Issue", "en"));

        var workspace = await LoadWorkspace(testScope, userId);
        Assert.Equal(
            5,
            await testScope.Database.SpaceCounters
                .Where(x => x.SpaceId == workspace.Space.Id)
                .Select(x => x.LastNumber)
                .SingleAsync());

        var issueKey = await _spacesController
            .WithOrganizationAuthorization(workspace.Organization.Id, userId)
            .Execute(x => x.CreateBacklogIssue(
                "TSK",
                new CreateBacklogIssueRequest
                {
                    Title = "My first issue",
                    Content = "",
                    AssigneeId = userId,
                }));

        Assert.Equal("TSK-6", issueKey);
    }

    [Fact]
    public async Task GetOrganization_ShouldReturnOnboardingBoard_WhenUserHasNoOwnIssues()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();
        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(105, "new_user", "New", "User", "en"));
        var workspace = await LoadWorkspace(testScope, userId);

        var organization = await GetOrganization(workspace.Organization.Id, userId);

        Assert.NotNull(organization.OnboardingBoard);
        Assert.Equal(workspace.Board.Id, organization.OnboardingBoard.Id);
        Assert.Equal("TSK", organization.OnboardingBoard.SpaceKey);
    }

    [Fact]
    public async Task GetOrganization_ShouldNotReturnOnboardingBoard_WhenUserCreatedOwnIssue()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();
        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(106, "active_user", "Active", "User", "en"));
        var workspace = await LoadWorkspace(testScope, userId);

        await _spacesController
            .WithOrganizationAuthorization(workspace.Organization.Id, userId)
            .Execute(x => x.CreateBacklogIssue(
                "TSK",
                new CreateBacklogIssueRequest
                {
                    Title = "My first issue",
                    Content = "",
                    AssigneeId = userId,
                }));

        var organization = await GetOrganization(workspace.Organization.Id, userId);

        Assert.Null(organization.OnboardingBoard);
    }

    [Fact]
    public async Task GetOrganization_ShouldReturnOnboardingBoard_WhenOwnIssueCameFromTelegram()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();
        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(108, "bot_user", "Bot", "User", "en"));
        var workspace = await LoadWorkspace(testScope, userId);

        await _spacesController
            .WithOrganizationAuthorization(workspace.Organization.Id, userId)
            .Execute(x => x.CreateBacklogIssue(
                "TSK",
                new CreateBacklogIssueRequest
                {
                    Title = "A message sent to the bot",
                    Content = "",
                    AssigneeId = userId,
                }));
        // Created as the bot creates them: someone who signs up by writing to the bot has one before opening the app.
        await testScope.Database.Issues
            .Where(x => x.OwnerId == userId && x.CreatedVia == IssueCreatedVia.Web)
            .ExecuteUpdateAsync(x => x.SetProperty(issue => issue.CreatedVia, IssueCreatedVia.Telegram));

        var organization = await GetOrganization(workspace.Organization.Id, userId);

        Assert.NotNull(organization.OnboardingBoard);
        Assert.Equal(workspace.Board.Id, organization.OnboardingBoard.Id);
    }

    [Fact]
    public async Task GetOrganization_ShouldNotReturnOnboardingBoard_WhenBoardIsDeleted()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();
        var userId = await service.SignUpAsync(
            testScope.Database,
            new TelegramUserProfile(107, "tidy_user", "Tidy", "User", "en"));
        var workspace = await LoadWorkspace(testScope, userId);

        await testScope.Database.Epics
            .Where(x => x.Id == workspace.Board.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, DateTime.UtcNow));

        var organization = await GetOrganization(workspace.Organization.Id, userId);

        Assert.Null(organization.OnboardingBoard);
    }

    private async Task<OrganizationDto> GetOrganization(long organizationId, Guid userId)
    {
        var organization = await _organizationsController
            .WithOrganizationAuthorization(organizationId, userId)
            .Execute(x => x.GetOrganization());

        return organization!;
    }

    private static async Task<Workspace> LoadWorkspace(WebApiTestHostScope testScope, Guid userId)
    {
        var database = testScope.Database;

        var user = await database.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
        var organization = await database.Organizations
            .AsNoTracking()
            .SingleAsync(x => x.OwnerId == userId && x.Type == OrganizationType.Personal);
        var space = await database.Spaces.AsNoTracking().SingleAsync(x => x.OrganizationId == organization.Id);
        var epics = await database.Epics
            .AsNoTracking()
            .Include(x => x.Statuses)
            .Where(x => x.SpaceId == space.Id)
            .ToListAsync();

        var cards = await database.IssueOnboardingHints
            .AsNoTracking()
            .Where(x => x.Issue!.Status!.Epic!.SpaceId == space.Id)
            .Select(x => new HintCard(
                x.Hint,
                x.Issue!,
                x.Issue!.Status!.Name,
                database.IssueNumbers
                    .Where(n => n.IssueId == x.IssueId)
                    .Select(n => n.Number)
                    .Single()))
            .ToListAsync();

        return new Workspace(
            user,
            organization,
            space,
            epics.Single(x => x.IsDefault),
            epics.Single(x => !x.IsDefault),
            cards
                .OrderBy(x => x.Issue.LexoRank, StringComparer.Ordinal)
                .ToList());
    }

    private sealed record HintCard(OnboardingHint Hint, Issue Issue, string StatusName, int Number);

    private sealed record Workspace(
        User User,
        Organization Organization,
        Space Space,
        Epic Backlog,
        Epic Board,
        IReadOnlyList<HintCard> Cards)
    {
        public HintCard TelegramCard => Cards.Single(x => x.Hint == OnboardingHint.Telegram);
    }
}
