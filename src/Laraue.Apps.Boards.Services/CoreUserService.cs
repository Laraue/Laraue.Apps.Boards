using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Onboarding;
using Laraue.Apps.Boards.Services.Metrics;
using Laraue.Apps.Boards.Services.Identity;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Identity.Internal.Contracts;
using Laraue.Core.DateTime.Services.Abstractions;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.Services;

public interface ICoreUserService
{
    /// <summary>
    /// First step of signing a Telegram account up: resolves (or creates) its Laraue.Apps.Identity user
    /// and the profile the user is shown by in their personal organization. Calls Identity and writes
    /// nothing to the Boards database, so call it outside a transaction; finish with
    /// <see cref="CreateIfTelegramIdNotExists"/>.
    /// </summary>
    Task<NewUserIdentity> ResolveTelegramIdentity(TelegramUserProfile profile, CancellationToken cancellationToken);

    /// <summary>
    /// Second step, after <see cref="ResolveTelegramIdentity"/>: creates a Boards user (plus their
    /// personal organization and personal Telegram chat) for a Telegram account seen for
    /// the first time, or returns the existing user's id. Must be called within a transaction.
    /// </summary>
    /// <param name="signUpVia">Whether the account is being created by signing in on the web (or in the Mini App) or
    /// by writing to the bot: stored on the user and decides the Telegram hint card (BRD-398).</param>
    Task<Guid> CreateIfTelegramIdNotExists(
        TelegramUserProfile profile,
        NewUserIdentity identity,
        SignUpVia signUpVia,
        CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="ResolveTelegramIdentity"/>. The caller must have verified the
    /// Google ID token already.
    /// </summary>
    Task<NewUserIdentity> ResolveGoogleIdentity(GoogleUserProfile profile, CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="CreateIfTelegramIdNotExists"/>. A Google-only user has no
    /// Telegram account, so no personal Telegram chat is linked. Must be called within a transaction.
    /// </summary>
    Task<Guid> CreateIfGoogleSubjectNotExists(
        GoogleUserProfile profile,
        NewUserIdentity identity,
        CancellationToken cancellationToken);

    /// <summary>
    /// Email/password counterpart of <see cref="ResolveTelegramIdentity"/> (BRD-383): sets the password of the
    /// Laraue.Apps.Identity email/password account, creating its global user if the email is new. Only for
    /// accounts Boards itself configures (demo accounts) - there's no sign-up with a password.
    /// </summary>
    Task<NewUserIdentity> ResolvePasswordIdentity(
        string email,
        string password,
        CancellationToken cancellationToken);

    /// <summary>
    /// Email/password counterpart of <see cref="CreateIfTelegramIdNotExists"/>: creates a Boards user with a
    /// personal organization for the global user, or returns the existing (not deleted) one. Such a user has
    /// neither a Telegram nor a Google account; they're found by <see cref="User.GlobalUserId"/>. Must be called
    /// within a transaction.
    /// </summary>
    Task<Guid> CreateIfGlobalUserNotExists(
        string email,
        NewUserIdentity identity,
        CancellationToken cancellationToken);

    /// <summary>
    /// First step of connecting a Telegram account to the existing user <paramref name="userId"/> (e.g.
    /// one who signed up with Google): checks the user doesn't have another Telegram account and that
    /// another user who has this one has no data, then links it in Laraue.Apps.Identity (moving it from
    /// that empty user there). Writes nothing to the Boards database, so call it outside a transaction;
    /// if it returns <see cref="AccountLinkOutcome.Linked"/>, finish with
    /// <see cref="LinkTelegramAccountInBoards"/>. The caller must have verified the Telegram login data.
    /// </summary>
    Task<AccountLinkOutcome> LinkTelegramAccountInIdentity(
        Guid userId,
        TelegramUserProfile profile,
        CancellationToken cancellationToken);

    /// <summary>
    /// Second step, after <see cref="LinkTelegramAccountInIdentity"/> returned
    /// <see cref="AccountLinkOutcome.Linked"/>: moves the Telegram account to the user in Boards (taking
    /// it and its personal chat from an empty previous user, if any) and links the user's personal
    /// Telegram chat to their personal organization, as Telegram sign-up does. Safe to repeat. Must be
    /// called within a transaction.
    /// </summary>
    Task<AccountLinkInBoardsResult> LinkTelegramAccountInBoards(
        Guid userId,
        TelegramUserProfile profile,
        CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="LinkTelegramAccountInIdentity"/>. The caller must have verified
    /// the Google ID token.
    /// </summary>
    Task<AccountLinkOutcome> LinkGoogleAccountInIdentity(
        Guid userId,
        GoogleUserProfile profile,
        CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="LinkTelegramAccountInBoards"/>. Must be called within a transaction.
    /// </summary>
    Task<AccountLinkInBoardsResult> LinkGoogleAccountInBoards(
        Guid userId,
        GoogleUserProfile profile,
        CancellationToken cancellationToken);
}

public class CoreUserService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    UserIdentityService.UserIdentityServiceClient identityClient,
    BoardsMetrics metrics) : ICoreUserService
{
    public async Task<NewUserIdentity> ResolveTelegramIdentity(
        TelegramUserProfile profile,
        CancellationToken cancellationToken)
    {
        // Resolve/create the global Laraue identity before touching our own DB - if
        // Laraue.Apps.Identity is unreachable, registration fails outright rather than creating a
        // Boards user with no global identity.
        var globalUser = await GetGlobalUserAsync(profile, cancellationToken);

        return new NewUserIdentity(
            globalUser.Id,
            await identityClient.GetNewMemberProfileAsync(globalUser.Id, cancellationToken),
            globalUser.SignUpSource);
    }

    public async Task<Guid> CreateIfTelegramIdNotExists(
        TelegramUserProfile profile,
        NewUserIdentity identity,
        SignUpVia signUpVia,
        CancellationToken cancellationToken)
    {
        // Two chats of one new user can be handled at once. A concurrent MERGE doesn't see the other one's row
        // and fails on the unique index, so the registrations of one account run one after another.
        await context.Database.PgAdvisoryXactLock($"telegram-user-{profile.TelegramId}", cancellationToken);

        var timestamp = dateTimeProvider.UtcNow;

        var user = new User
        {
            Id = Guid.NewGuid(),
            TelegramId = profile.TelegramId,
            CreatedAt = timestamp,
            GlobalUserId = identity.GlobalUserId,
            SignUpSource = identity.SignUpSource,
            SignUpVia = signUpVia,
        };
        
        var insertedCount = await context.Users
            .Merge()
            .Using([user])
            .On((t, s) => t.TelegramId == s.TelegramId)
            .InsertWhenNotMatched()
            .MergeAsync(cancellationToken);

        if (insertedCount == 0)
        {
            // Registered already, e.g. by a concurrent call that held the lock before this one.
            return await context.Users
                .Where(x => x.TelegramId == profile.TelegramId)
                .Select(x => x.Id)
                .FirstAsyncEF(cancellationToken);
        }

        // The chat's destination is a plain id with no navigation, so the workspace is saved first to get it. Both
        // writes are in the caller's transaction.
        var workspace = await CreatePersonalWorkspace(
            user.Id,
            OrganizationDefaults.GetPersonalOrganizationSlug(profile.UserName),
            profile.LanguageCode,
            signUpVia == SignUpVia.Bot ? TelegramHintVariant.SignedUpViaBot : TelegramHintVariant.TelegramConnected,
            timestamp,
            identity.Profile,
            cancellationToken);

        context.LinkedTelegramChats.Add(new LinkedTelegramChat
        {
            ExternalChatId = profile.TelegramId,
            Title = profile.UserName ?? profile.FirstName,
            OrganizationId = workspace.Organization.Id,
            DestinationType = LinkDestinationType.Status,
            DestinationId = workspace.DefaultStatus.Id,
            OwnerId = user.Id,
            SaveMode = SaveMode.EachMessage,
            // New users see where a message went: the bot replies with the card's link (BRD-361).
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = timestamp,
        });

        await context.SaveChangesAsync(cancellationToken);

        metrics.RecordOrganizationCreated(OrganizationType.Personal);

        return user.Id;
    }

    public async Task<NewUserIdentity> ResolveGoogleIdentity(
        GoogleUserProfile profile,
        CancellationToken cancellationToken)
    {
        // Same "no Boards user without a global identity" rule as the Telegram flow.
        var globalUser = await GetGlobalUserAsync(profile, cancellationToken);

        return new NewUserIdentity(
            globalUser.Id,
            await identityClient.GetNewMemberProfileAsync(globalUser.Id, cancellationToken),
            globalUser.SignUpSource);
    }

    public async Task<Guid> CreateIfGoogleSubjectNotExists(
        GoogleUserProfile profile,
        NewUserIdentity identity,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var timestamp = dateTimeProvider.UtcNow;

        var emailLocalPart = GetEmailLocalPart(profile.Email);

        var user = new User
        {
            Id = Guid.NewGuid(),
            GoogleSubject = profile.GoogleSubject,
            CreatedAt = timestamp,
            GlobalUserId = identity.GlobalUserId,
            SignUpSource = identity.SignUpSource,
            SignUpVia = SignUpVia.Web,
        };

        var insertedCount = await context.Users
            .Merge()
            .Using([user])
            .On((t, s) => t.GoogleSubject == s.GoogleSubject)
            .InsertWhenNotMatched()
            .MergeAsync(cancellationToken);

        if (insertedCount == 0)
        {
            // Lost a race with a concurrent registration of the same Google account.
            return await context.Users
                .Where(x => x.GoogleSubject == profile.GoogleSubject)
                .Select(x => x.Id)
                .FirstAsyncEF(cancellationToken);
        }

        await CreatePersonalWorkspace(
            user.Id,
            OrganizationDefaults.GetPersonalOrganizationSlug(emailLocalPart),
            profile.LanguageCode,
            TelegramHintVariant.ConnectTelegram,
            timestamp,
            identity.Profile,
            cancellationToken);

        metrics.RecordOrganizationCreated(OrganizationType.Personal);

        return user.Id;
    }

    public async Task<NewUserIdentity> ResolvePasswordIdentity(
        string email,
        string password,
        CancellationToken cancellationToken)
    {
        var response = await identityClient.SetPasswordAccountAsync(
            new SetPasswordAccountRequest { Email = email, Password = password },
            cancellationToken: cancellationToken);
        var globalUserId = Guid.Parse(response.UserId);

        return new NewUserIdentity(
            globalUserId,
            await identityClient.GetNewMemberProfileAsync(globalUserId, cancellationToken),
            response.HasSource ? response.Source : null);
    }

    public async Task<Guid> CreateIfGlobalUserNotExists(
        string email,
        NewUserIdentity identity,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        // Several users can share a global id (a merged user stays as a soft-deleted row), so only a live one counts.
        var existingUserId = await context.ActiveUsers()
            .Where(x => x.GlobalUserId == identity.GlobalUserId)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (existingUserId is { } userId)
        {
            return userId;
        }

        var timestamp = dateTimeProvider.UtcNow;
        var user = new User
        {
            Id = Guid.NewGuid(),
            CreatedAt = timestamp,
            GlobalUserId = identity.GlobalUserId,
            SignUpSource = identity.SignUpSource,
            SignUpVia = SignUpVia.Web,
        };
        context.Users.Add(user);

        await CreatePersonalWorkspace(
            user.Id,
            OrganizationDefaults.GetPersonalOrganizationSlug(GetEmailLocalPart(email)),
            languageCode: null,
            TelegramHintVariant.ConnectTelegram,
            timestamp,
            identity.Profile,
            cancellationToken);

        metrics.RecordOrganizationCreated(OrganizationType.Personal);

        return user.Id;
    }

    public async Task<AccountLinkOutcome> LinkTelegramAccountInIdentity(
        Guid userId,
        TelegramUserProfile profile,
        CancellationToken cancellationToken)
    {
        var user = await context.Users
            .Where(x => x.Id == userId)
            .Select(x => new { x.GlobalUserId, x.TelegramId })
            .FirstAsyncEF(cancellationToken);

        if (user.TelegramId == profile.TelegramId)
        {
            return AccountLinkOutcome.Linked;
        }

        if (user.TelegramId is not null)
        {
            return AccountLinkOutcome.UserHasOtherAccount;
        }

        var ownerId = await context.Users
            .Where(x => x.TelegramId == profile.TelegramId)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (ownerId is not null && await HasDataAsync(ownerId.Value, cancellationToken))
        {
            return AccountLinkOutcome.OwnerHasData;
        }

        var request = new LinkTelegramAccountRequest
        {
            UserId = user.GlobalUserId.ToString(),
            TelegramId = profile.TelegramId,
        };
        if (profile.UserName is { } userName) request.TelegramUsername = userName;
        if (profile.FirstName is { } firstName) request.TelegramFirstName = firstName;
        if (profile.LastName is { } lastName) request.TelegramLastName = lastName;
        if (profile.LanguageCode is { } languageCode) request.TelegramLanguageCode = languageCode;

        return ToOutcome(await identityClient.LinkTelegramAccountAsync(request, cancellationToken: cancellationToken));
    }

    public async Task<AccountLinkInBoardsResult> LinkTelegramAccountInBoards(
        Guid userId,
        TelegramUserProfile profile,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        // Serializes concurrent links of the same user or account (e.g. a double-submitted connect), so the
        // second one sees the first one's result instead of failing on the unique personal chat.
        await context.LockUsers(x => x.Id == userId || x.TelegramId == profile.TelegramId, cancellationToken);

        var previousOwner = await context.Users
            .Where(x => x.Id != userId && x.TelegramId == profile.TelegramId)
            .Select(x => new { x.Id, HasOtherAccount = x.GoogleSubject != null })
            .FirstOrDefaultAsyncEF(cancellationToken);
        Guid? mergedUserId = null;
        if (previousOwner is { HasOtherAccount: false })
        {
            await SoftDeleteMergedUserAsync(previousOwner.Id, userId, cancellationToken);
            mergedUserId = previousOwner.Id;
        }

        await context.LinkedTelegramChats
            .Where(x => x.OwnerId != userId && x.ExternalChatId == profile.TelegramId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.Users
            .Where(x => x.Id != userId && x.TelegramId == profile.TelegramId)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.TelegramId, (long?)null), cancellationToken);
        await context.Users
            .Where(x => x.Id == userId)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.TelegramId, profile.TelegramId), cancellationToken);

        var hasPersonalChat = await context.LinkedTelegramChats
            .AnyAsync(x => x.OwnerId == userId && x.ExternalChatId == profile.TelegramId, cancellationToken);
        var personalStatus = await GetPersonalOrganizationDefaultStatusAsync(userId, cancellationToken);
        if (hasPersonalChat || personalStatus is null)
        {
            return new AccountLinkInBoardsResult(mergedUserId);
        }

        context.LinkedTelegramChats.Add(new LinkedTelegramChat
        {
            ExternalChatId = profile.TelegramId,
            Title = profile.UserName ?? profile.FirstName,
            OrganizationId = personalStatus.OrganizationId,
            DestinationType = LinkDestinationType.Status,
            DestinationId = personalStatus.StatusId,
            OwnerId = userId,
            SaveMode = SaveMode.EachMessage,
            // New users see where a message went: the bot replies with the card's link (BRD-361).
            ReplyMode = ReplyMode.IssueLink,
            LinkedAt = dateTimeProvider.UtcNow,
        });
        await context.SaveChangesAsync(cancellationToken);

        return new AccountLinkInBoardsResult(mergedUserId);
    }

    public async Task<AccountLinkOutcome> LinkGoogleAccountInIdentity(
        Guid userId,
        GoogleUserProfile profile,
        CancellationToken cancellationToken)
    {
        var user = await context.Users
            .Where(x => x.Id == userId)
            .Select(x => new { x.GlobalUserId, x.GoogleSubject })
            .FirstAsyncEF(cancellationToken);

        if (user.GoogleSubject == profile.GoogleSubject)
        {
            return AccountLinkOutcome.Linked;
        }

        if (user.GoogleSubject is not null)
        {
            return AccountLinkOutcome.UserHasOtherAccount;
        }

        var ownerId = await context.Users
            .Where(x => x.GoogleSubject == profile.GoogleSubject)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (ownerId is not null && await HasDataAsync(ownerId.Value, cancellationToken))
        {
            return AccountLinkOutcome.OwnerHasData;
        }

        var request = new LinkGoogleAccountRequest
        {
            UserId = user.GlobalUserId.ToString(),
            GoogleSubject = profile.GoogleSubject,
        };
        if (profile.Email is { } email) request.Email = email;
        if (profile.Name is { } name) request.Name = name;
        if (profile.GivenName is { } givenName) request.GivenName = givenName;
        if (profile.FamilyName is { } familyName) request.FamilyName = familyName;

        return ToOutcome(await identityClient.LinkGoogleAccountAsync(request, cancellationToken: cancellationToken));
    }

    public async Task<AccountLinkInBoardsResult> LinkGoogleAccountInBoards(
        Guid userId,
        GoogleUserProfile profile,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        await context.LockUsers(x => x.Id == userId || x.GoogleSubject == profile.GoogleSubject, cancellationToken);

        var previousOwner = await context.Users
            .Where(x => x.Id != userId && x.GoogleSubject == profile.GoogleSubject)
            .Select(x => new { x.Id, HasOtherAccount = x.TelegramId != null })
            .FirstOrDefaultAsyncEF(cancellationToken);
        Guid? mergedUserId = null;
        if (previousOwner is { HasOtherAccount: false })
        {
            await SoftDeleteMergedUserAsync(previousOwner.Id, userId, cancellationToken);
            mergedUserId = previousOwner.Id;
        }

        await context.Users
            .Where(x => x.Id != userId && x.GoogleSubject == profile.GoogleSubject)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.GoogleSubject, (string?)null), cancellationToken);
        await context.Users
            .Where(x => x.Id == userId)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.GoogleSubject, profile.GoogleSubject), cancellationToken);

        return new AccountLinkInBoardsResult(mergedUserId);
    }

    /// <summary>
    /// Maps Identity's link result. <c>MOVED</c> counts as linked: Boards already checked the previous
    /// owner has no data before calling (see <see cref="HasDataAsync"/>).
    /// </summary>
    private static AccountLinkOutcome ToOutcome(LinkAccountResponse response)
    {
        return response.Result switch
        {
            LinkAccountResult.Linked or LinkAccountResult.Moved => AccountLinkOutcome.Linked,
            LinkAccountResult.OwnerUsedByAnotherService => AccountLinkOutcome.OwnerUsedByAnotherService,
            LinkAccountResult.UserHasOtherAccount => AccountLinkOutcome.UserHasOtherAccount,
            _ => throw new InvalidOperationException($"Unexpected Identity link result '{response.Result}'."),
        };
    }

    /// <summary>
    /// Whether the user has done anything in Boards - if not, one of their sign-in accounts can be moved
    /// to another user without losing anything. What sign-up created doesn't count: their personal
    /// Telegram chat (the chat whose id is their own Telegram id) and a personal organization that still has only
    /// the one space sign-up created, its default board and single status, no attributes and no other members.
    /// Organization history only records issues and comments, so changes to that structure are
    /// checked directly.
    /// </summary>
    private async Task<bool> HasDataAsync(Guid userId, CancellationToken cancellationToken)
    {
        var telegramId = await context.Users
            .Where(x => x.Id == userId)
            .Select(x => x.TelegramId)
            .FirstAsyncEF(cancellationToken);

        // The "Getting started" board and its hint cards come with every account (BRD-398), so they aren't data: a
        // board is one when it holds a hint card. Whatever the user did with them - a move, a comment - is in history
        // and still counts.
        return await context.Issues.AnyAsync(
                x => (x.OwnerId == userId || x.AssigneeId == userId) && x.CreatedVia != IssueCreatedVia.Onboarding,
                cancellationToken)
            || await context.IssueComments.AnyAsync(x => x.OwnerId == userId, cancellationToken)
            || await context.OrganizationLogs.AnyAsync(x => x.OwnerId == userId, cancellationToken)
            || await context.OrganizationUsers.AnyAsync(
                x => x.UserId == userId && x.Organization!.OwnerId != userId, cancellationToken)
            || await context.Organizations.AnyAsync(
                x => x.OwnerId == userId && x.Type != OrganizationType.Personal, cancellationToken)
            || await context.Spaces.CountAsync(
                x => x.Organization!.OwnerId == userId, cancellationToken) > 1
            || await context.Epics.AnyAsync(
                x => x.Space!.Organization!.OwnerId == userId
                    && !x.IsDefault
                    && !x.Statuses!.Any(s => s.Issues!.Any(i => i.CreatedVia == IssueCreatedVia.Onboarding)),
                cancellationToken)
            || await context.Statuses.CountAsync(
                x => x.Epic!.Space!.Organization!.OwnerId == userId
                    && !x.Epic.Statuses!.Any(s => s.Issues!.Any(i => i.CreatedVia == IssueCreatedVia.Onboarding)),
                cancellationToken) > 1
            || await context.Attributes.AnyAsync(x => x.Organization!.OwnerId == userId, cancellationToken)
            || await context.OrganizationUsers.AnyAsync(
                x => x.Organization!.OwnerId == userId && x.UserId != userId, cancellationToken)
            || await context.ApiKeys.AnyAsync(x => x.CreatedByUserId == userId, cancellationToken)
            || await context.Retros.AnyAsync(x => x.OwnerId == userId, cancellationToken)
            || await context.RetroParticipants.AnyAsync(x => x.UserId == userId, cancellationToken)
            || await context.RetroCards.AnyAsync(x => x.AuthorId == userId, cancellationToken)
            || await context.RetroCardVotes.AnyAsync(x => x.UserId == userId, cancellationToken)
            || await context.LinkedTelegramChats.AnyAsync(
                x => x.OwnerId == userId && x.ExternalChatId != telegramId, cancellationToken);
    }

    /// <summary>
    /// The previous owner is losing their last sign-in account to <paramref name="userId"/>, so nobody
    /// can use their account any more: soft-deletes the user, with <paramref name="userId"/> as the deleter.
    /// Their personal organization stays as is - nobody else is a member of it (see <see cref="HasDataAsync"/>),
    /// so it can't be reached any more. Laraue.Apps.Identity records which user they were absorbed into.
    /// Bumps their <see cref="User.TokenVersion"/>, ending the sessions still signed in as them (BRD-222).
    /// </summary>
    private async Task SoftDeleteMergedUserAsync(Guid previousOwnerId, Guid userId, CancellationToken cancellationToken)
    {
        await context.Users
            .Where(x => x.Id == previousOwnerId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(u => u.DeletedAt, dateTimeProvider.UtcNow)
                .SetProperty(u => u.DeletedByUserId, userId)
                .SetProperty(u => u.TokenVersion, u => u.TokenVersion + 1),
                cancellationToken);
    }

    /// <summary>
    /// The first status of the backlog in the personal organization's oldest active space - the space sign-up
    /// created, unless the user deleted it. Null when the personal organization has no active space.
    /// </summary>
    private Task<PersonalStatus?> GetPersonalOrganizationDefaultStatusAsync(Guid userId, CancellationToken cancellationToken)
    {
        return context.ActiveStatuses()
            .Where(x => x.Epic!.IsDefault
                && x.Epic.DeletedAt == null
                && x.Epic.Space!.DeletedAt == null
                && x.Epic.Space.Organization!.OwnerId == userId
                && x.Epic.Space.Organization.Type == OrganizationType.Personal
                && x.Epic.Space.Organization.DeletedAt == null)
            .OrderBy(x => x.Epic!.Space!.CreatedAt)
            .ThenBy(x => x.Epic!.SpaceId)
            .ThenBy(x => x.SortOrder)
            .Select(x => new PersonalStatus(x.Epic!.Space!.OrganizationId, x.Id))
            .FirstOrDefaultAsyncEF(cancellationToken);
    }

    private sealed record PersonalStatus(long OrganizationId, long StatusId);

    /// <summary>
    /// Creates (and saves, in the caller's transaction) what every newly registered user gets regardless of how
    /// they signed in: a personal organization named in the sign-in method's language, with the "Getting started"
    /// board and its hint cards in place of the setup window (BRD-398, <see cref="OnboardingWorkspace"/>). Returns
    /// the personal organization's default status.
    /// </summary>
    private async Task<PersonalWorkspace> CreatePersonalWorkspace(
        Guid userId,
        string slug,
        string? languageCode,
        TelegramHintVariant telegramHint,
        DateTime timestamp,
        MemberProfile ownerProfile,
        CancellationToken cancellationToken)
    {
        var organization = OrganizationDefaults.GetNewOrganizationEntity(
            userId,
            slug,
            OrganizationDefaults.GetPersonalOrganizationName(languageCode),
            Palette.RandomColor(),
            timestamp,
            isPersonal: true,
            ownerProfile);

        // Nothing is left to set up: the board does what the setup window did.
        organization.SetupCompletedAt = timestamp;

        var space = organization.Spaces!.Single();
        var defaultStatus = space.Epics!.Single().Statuses!.Single();
        var onboarding = OnboardingWorkspace.AddTo(organization, userId, languageCode, telegramHint, timestamp);

        context.Organizations.Add(organization);
        context.IssueOnboardingHints.AddRange(onboarding.Hints);
        await context.SaveChangesAsync(cancellationToken);

        // The space's issue numbers continue after the cards' (SpaceCounterService upserts this row).
        context.SpaceCounters.Add(new SpaceCounter { SpaceId = space.Id, LastNumber = onboarding.IssueCount });
        await context.SaveChangesAsync(cancellationToken);

        return new PersonalWorkspace(organization, defaultStatus);
    }

    /// <param name="DefaultStatus">Where the personal chat saves: the default space's backlog.</param>
    private sealed record PersonalWorkspace(Organization Organization, DataAccess.Models.Status DefaultStatus);

    private static string? GetEmailLocalPart(string? email)
    {
        var atIndex = email?.IndexOf('@') ?? -1;

        return atIndex > 0 ? email![..atIndex] : null;
    }

    /// <summary>
    /// Calls Laraue.Apps.Identity to resolve (or create) this Telegram account's global user id.
    /// Lets any failure (including <see cref="Grpc.Core.RpcException"/>) propagate - a Boards user
    /// isn't created without one.
    /// </summary>
    private async Task<GlobalUser> GetGlobalUserAsync(TelegramUserProfile profile, CancellationToken cancellationToken)
    {
        var request = new CreateUserIfNotExistsRequest
        {
            TelegramId = profile.TelegramId,
        };

        if (profile.UserName is { } userName) request.TelegramUsername = userName;
        if (profile.FirstName is { } firstName) request.TelegramFirstName = firstName;
        if (profile.LastName is { } lastName) request.TelegramLastName = lastName;
        if (profile.LanguageCode is { } languageCode) request.TelegramLanguageCode = languageCode;
        // Sent as seen: Identity works out the source, normalizes it and returns what it stored - the Boards copy too.
        SetSignUpOrigin(profile.SignUp, x => request.Source = x, x => request.LandingUrl = x, x => request.Referrer = x);

        var response = await identityClient.CreateUserIfNotExistsAsync(request, cancellationToken: cancellationToken);

        return new GlobalUser(Guid.Parse(response.UserId), response.HasSource ? response.Source : null);
    }

    /// <summary>
    /// Google counterpart of <see cref="GetGlobalUserAsync(TelegramUserProfile, CancellationToken)"/>.
    /// </summary>
    private async Task<GlobalUser> GetGlobalUserAsync(GoogleUserProfile profile, CancellationToken cancellationToken)
    {
        var request = new CreateUserIfNotExistsByGoogleRequest
        {
            GoogleSubject = profile.GoogleSubject,
        };

        if (profile.Email is { } email) request.Email = email;
        if (profile.Name is { } name) request.Name = name;
        if (profile.GivenName is { } givenName) request.GivenName = givenName;
        if (profile.FamilyName is { } familyName) request.FamilyName = familyName;
        SetSignUpOrigin(profile.SignUp, x => request.Source = x, x => request.LandingUrl = x, x => request.Referrer = x);

        var response = await identityClient.CreateUserIfNotExistsByGoogleAsync(request, cancellationToken: cancellationToken);

        return new GlobalUser(Guid.Parse(response.UserId), response.HasSource ? response.Source : null);
    }

    /// <param name="SignUpSource">Where the user came to Boards from, as Identity stored it.</param>
    private sealed record GlobalUser(Guid Id, string? SignUpSource);

    /// <summary>
    /// Copies the non-empty parts of <paramref name="origin"/> onto an Identity create request (the generated request
    /// types share no interface, hence the setters).
    /// </summary>
    private static void SetSignUpOrigin(
        SignUpOrigin? origin,
        Action<string> setSource,
        Action<string> setLandingUrl,
        Action<string> setReferrer)
    {
        if (!string.IsNullOrWhiteSpace(origin?.Source)) setSource(origin.Source);
        if (!string.IsNullOrWhiteSpace(origin?.LandingUrl)) setLandingUrl(origin.LandingUrl);
        if (!string.IsNullOrWhiteSpace(origin?.Referrer)) setReferrer(origin.Referrer);
    }
}

/// <summary>
/// A signing-up user's Laraue.Apps.Identity id and the profile they're shown by in their personal
/// organization - resolved outside the database transaction the user is then created in.
/// <see cref="SignUpSource"/> is where they came to Boards from as Identity stored it - the value
/// <see cref="User.SignUpSource"/> gets (BRD-295).
/// </summary>
public sealed record NewUserIdentity(Guid GlobalUserId, MemberProfile Profile, string? SignUpSource = null);

/// <summary>
/// Result of a <c>Link…AccountInBoards</c> step. <paramref name="MergedUserId"/> is the previous owner
/// soft-deleted because the account was their last sign-in method, or null - their token version was
/// bumped, so a caller caching it should drop the cached value once the transaction commits.
/// </summary>
public sealed record AccountLinkInBoardsResult(Guid? MergedUserId);

/// <summary>
/// A Telegram user's profile as the sign-in method (Mini App, login widget, or the bot itself)
/// reported it. Used only while creating the user - forwarded to Laraue.Apps.Identity (the source of
/// truth for profiles) and used to derive the Boards-side display name, initials and personal
/// organization. Boards doesn't store it. <see cref="SignUp"/> - what was seen about where the user came from
/// (BRD-295), set only by the sign-up paths, not by account linking - goes to Identity, which returns the source the new
/// <see cref="User"/> keeps.
/// </summary>
public sealed record TelegramUserProfile(
    long TelegramId,
    string? UserName,
    string? FirstName,
    string? LastName,
    string? LanguageCode,
    SignUpOrigin? SignUp = null);

/// <summary>
/// A Google account's profile, taken from an already-verified Google ID token. Like
/// <see cref="TelegramUserProfile"/>, used only while creating the user: forwarded to
/// Laraue.Apps.Identity and used to derive the Boards-side display name, initials and personal
/// organization, but not stored. <see cref="LanguageCode"/> isn't part of the ID token - it comes
/// from the signing-in client (e.g. the browser's language). <see cref="SignUp"/> as in <see cref="TelegramUserProfile"/>.
/// </summary>
public sealed record GoogleUserProfile(
    string GoogleSubject,
    string? Email,
    string? Name,
    string? GivenName,
    string? FamilyName,
    string? LanguageCode,
    SignUpOrigin? SignUp = null);

public enum AccountLinkOutcome
{
    /// <summary>The account is now connected to the user (it may have been already).</summary>
    Linked,

    /// <summary>The user already has a different account of this kind - one Telegram, one Google per user.</summary>
    UserHasOtherAccount,

    /// <summary>Another Boards user already has this account and has data, so it wasn't moved.</summary>
    OwnerHasData,

    /// <summary>
    /// Another Laraue app uses the account's current owner, so Identity didn't move it - moving it
    /// would lose that app's user.
    /// </summary>
    OwnerUsedByAnotherService,
}
