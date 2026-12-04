using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DataAccess.Linq2DB.Extensions;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.WebApiServices;

public interface IOrganizationsService
{
    Task<OrganizationListDto[]> GetOrganizations(
        GetOrganizationsRequest request,
        CancellationToken cancellationToken);

    Task<OrganizationDto> GetOrganization(
        GetOrganizationRequest request,
        CancellationToken cancellationToken);

    Task<CreateOrganizationResponse> Create(
        CreateOrganizationRequest request,
        CancellationToken cancellationToken);

    Task Join(
        JoinOrganizationRequest request,
        CancellationToken cancellationToken);

    Task Leave(
        LeaveOrganizationRequest request,
        CancellationToken cancellationToken);

    Task<string> Login(
        LoginRequest request,
        CancellationToken cancellationToken);

    Task<VisibleUser[]> GetMembers(
        GetMembersRequest request,
        CancellationToken cancellationToken);

    Task<AttributeDto[]> GetAttributes(
        GetAttributesRequest request,
        CancellationToken cancellationToken);

    Task UpdateMemberProfile(
        UpdateMemberProfileRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Completes the organization setup window (BRD-293) so it isn't shown again. The web app renames the space and
    /// adds the demo data with the regular space, epic and issue endpoints first.
    /// </summary>
    Task CompleteSetup(
        CompleteOrganizationSetupRequest request,
        CancellationToken cancellationToken);
}

public class OrganizationsService(
    ICoreOrganizationsService coreOrganizationsService,
    ICoreSpacesService coreSpacesService,
    DatabaseContext context,
    IAuthService authService,
    IAccessService accessService,
    IUsageLimitService usageLimitService,
    ITokenVersionCache tokenVersionCache)
    : IOrganizationsService
{
    public async Task<OrganizationListDto[]> GetOrganizations(
        GetOrganizationsRequest request,
        CancellationToken cancellationToken)
    {
        var allOrganizations = await accessService.GetOrganizations(
            request.UserId,
            organizationUsers => organizationUsers
                .OrderByDescending(x => x.Organization!.Type)
                .ThenBy(x => x.Organization!.Name)
                .Select(x => new OrganizationListDto
                {
                    Id = x.Organization!.Id,
                    CanUpdate = x.AdminAccessLevel.HasFlag(AdminAccessLevel.UpdateOrganization),
                    CanDelete = x.Organization.Type != OrganizationType.Personal &&
                                x.AdminAccessLevel.HasFlag(AdminAccessLevel.DeleteOrganization),
                    CanLeave = x.Organization.OwnerId != x.UserId,
                    Name = x.Organization.Name,
                    Color = x.Organization.Color,
                    IsPersonal = x.Organization.Type == OrganizationType.Personal,
                    CanCreateSpaces = x.CanCreateSpaces,
                    Slug = x.Organization.Slug,
                    SlugPostfix = x.Organization.SlugPostfix,
                })
                .ToListAsyncEF(cancellationToken));

        return allOrganizations.ToArray();
    }

    public async Task<OrganizationDto> GetOrganization(GetOrganizationRequest request, CancellationToken cancellationToken)
    {
        var organization = await accessService.GetOrganizations(
            request.AuthData.UserId,
            organizations => organizations
                .Where(o => o.OrganizationId == request.AuthData.OrganizationId)
                .Select(x => new OrganizationDto
                {
                    Id = x.Organization!.Id,
                    CanCreateSpaces = x.CanCreateSpaces,
                    Name = x.Organization.Name,
                    Color = x.Organization.Color,
                    CanManage = x.AdminAccessLevel.HasFlag(AdminAccessLevel.Manage),
                    CanMassMove = x.AdminAccessLevel.HasFlag(AdminAccessLevel.MassMove),
                    CanManageAttributes = x.AdminAccessLevel.HasFlag(AdminAccessLevel.ManageAttributes),
                    CanViewBilling = x.AdminAccessLevel.HasFlag(AdminAccessLevel.ViewBilling),
                    Slug = x.Organization.Slug,
                    SlugPostfix = x.Organization.SlugPostfix,
                    MemberProfile = new MemberProfileDto
                    {
                        DisplayName = x.DisplayName,
                        Initials = x.Initials,
                        Color = x.Color,
                    },
                    // Set below, for the owner of an organization that isn't set up.
                    Setup = null,
                    // Set below, while the user's hint board is waiting for them.
                    OnboardingBoardId = null,
                })
                .FirstOrThrowNotFoundEFAsync($"Organization: {request.AuthData.OrganizationId} is not found", cancellationToken));

        organization.Preferences = await coreOrganizationsService.GetPreferences(
            request.AuthData.OrganizationId,
            request.AuthData.UserId,
            cancellationToken);

        organization.Setup = await GetSetup(request.AuthData, cancellationToken);
        organization.OnboardingBoardId = await GetOnboardingBoardId(request.AuthData, cancellationToken);

        return organization;
    }

    /// <summary>
    /// The "Getting started" board sign-up made for the user (BRD-398), while it's in this organization and they
    /// haven't created an issue of their own here: the web app opens it instead of the space page until then.
    /// </summary>
    private async Task<long?> GetOnboardingBoardId(
        OrganizationAuthData authData,
        CancellationToken cancellationToken)
    {
        var hasOwnIssues = await context.ActiveIssues()
            .Where(x => x.OwnerId == authData.UserId)
            .Where(x => x.CreatedVia != IssueCreatedVia.Onboarding)
            .Where(x => x.Status!.Epic!.Space!.OrganizationId == authData.OrganizationId)
            .AnyAsyncEF(cancellationToken);

        if (hasOwnIssues)
            return null;

        return await context.IssueOnboardingHints
            .Where(x => x.Issue!.OwnerId == authData.UserId)
            .Where(x => x.Issue!.DeletedAt == null)
            .Select(x => x.Issue!.Status!.Epic!)
            .Where(x => x.DeletedAt == null)
            .Where(x => x.Space!.DeletedAt == null)
            .Where(x => x.Space!.OrganizationId == authData.OrganizationId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);
    }

    public async Task<CreateOrganizationResponse> Create(CreateOrganizationRequest request, CancellationToken cancellationToken)
    {
        if (!OrganizationSlug.IsValid(request.Slug))
            throw new BadRequestException(nameof(CreateOrganizationRequest.Slug), ErrorMessages.InvalidOrganizationSlug);

        try
        {
            await usageLimitService.EnsureCanCreateOrganizationAsync(request.UserId, cancellationToken);
        }
        catch (OrganizationLimitExceededException)
        {
            throw new PaymentRequiredException(ErrorMessages.OrganizationLimitExceeded);
        }

        return await coreOrganizationsService.Create(
            request.UserId,
            request.Slug,
            request.Name,
            request.Color,
            cancellationToken);
    }

    public async Task Join(JoinOrganizationRequest request, CancellationToken cancellationToken)
    {
        var organizationId = await coreOrganizationsService.GetOrganizationIdByJoinCode(
            request.JoinCode,
            cancellationToken);

        if (organizationId == null)
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Organization code", request.JoinCode));

        if (await coreOrganizationsService.HasMember(
            organizationId.Value,
            request.UserId,
            cancellationToken))
            throw new NotAcceptableException(ErrorMessages.AlreadyOrganizationMember);

        await coreOrganizationsService.AddMember(
            organizationId.Value,
            request.UserId,
            cancellationToken);
    }

    public async Task Leave(LeaveOrganizationRequest request, CancellationToken cancellationToken)
    {
        var member = await context.ActiveOrganizationUsers()
            .Where(x => x.UserId == request.UserId)
            .Where(x => x.OrganizationId == request.OrganizationId)
            .Select(x => new { x.Id, IsOwner = x.Organization!.OwnerId == x.UserId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(ErrorMessages.UserNotFoundInOrganization);

        if (member.IsOwner)
            throw new ForbiddenException(ErrorMessages.OwnerAccessCannotBeRevoked);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreOrganizationsService.RemoveMember(member.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await tokenVersionCache.RemoveMember(request.UserId, request.OrganizationId, cancellationToken);
    }

    public async Task<string> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        await accessService.GetOrganizations(
            request.UserId,
            organizations => organizations
                .Where(o => o.OrganizationId == request.OrganizationId)
                .Where(o => o.Organization!.DeletedAt == null)
                .FirstOrThrowNotFoundEFAsync(
                    "Organization is not exists or user does not belong to organization",
                    cancellationToken));

        var tokenVersion = await context.Users
            .Where(x => x.Id == request.UserId)
            .Select(x => x.TokenVersion)
            .FirstAsync(cancellationToken);

        return authService.CreateOrganizationToken(request.OrganizationId, request.UserId, tokenVersion);
    }

    public async Task<VisibleUser[]> GetMembers(
        GetMembersRequest request,
        CancellationToken cancellationToken)
    {
        long[] spaceIds;
        if (request.SpaceKey is not null)
        {
            var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
                request.AuthData.OrganizationId,
                request.SpaceKey,
                cancellationToken);

            spaceIds = [spaceId];
        }
        else
        {
            spaceIds = await accessService.GetAvailableSpaces(
                request.AuthData,
                query => query.Select(s => s.Id).ToArrayAsyncEF(cancellationToken),
                includeDeleted: false,
                cancellationToken: cancellationToken);
        }

        return await accessService.GetVisibleUsers(
            spaceIds,
            query => query
                .Select(x => new VisibleUser
                {
                    UserId = x.UserId,
                    Initials = x.Initials,
                    DisplayName = x.DisplayName,
                    Color = x.Color,
                    IsCurrentUser = x.UserId == request.AuthData.UserId,
                })
                .ToArrayAsyncEF(cancellationToken));
    }

    public async Task<AttributeDto[]> GetAttributes(GetAttributesRequest request, CancellationToken cancellationToken)
    {
        var result = await context.Attributes
            .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .Select(x => new AttributeDto
            {
                Type = x.AttributeType,
                Color = x.Color,
                Name = x.Name,
                Id = x.Id,
                IsEnabled = x.IsEnabled,
                ShowOnCard = x.ShowOnCard,
                ListValues = x.AttributeListValues!
                    .Select(v => new AttributeListValueDto
                    {
                        Name = v.Value,
                        Id = v.Id,
                    })
                    .ToArray(),
            })
            .ToArrayAsync(cancellationToken);

        return result;
    }

    public async Task CompleteSetup(
        CompleteOrganizationSetupRequest request,
        CancellationToken cancellationToken)
    {
        var isMember = await accessService.GetOrganizations(
            request.AuthData.UserId,
            organizations => organizations
                .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
                .AnyAsyncEF(cancellationToken));

        if (!isMember)
            throw new NotFoundException(ErrorMessages.UserNotFoundInOrganization);

        // The window is the creator's onboarding: an admin who joined before it was finished doesn't get it.
        if (!await accessService.IsOrganizationOwner(request.AuthData, cancellationToken))
            throw new ForbiddenException(ErrorMessages.OnlyOrganizationOwnerCanSetUp);

        var isCompleted = await coreOrganizationsService.CompleteSetup(
            request.AuthData.OrganizationId,
            request.DemoDataAdded,
            cancellationToken);

        if (!isCompleted)
            throw new BadRequestException(nameof(request.DemoDataAdded), ErrorMessages.OrganizationAlreadySetUp);
    }

    private async Task<OrganizationSetupDto?> GetSetup(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        var isSetUp = await context.ActiveOrganizations()
            .Where(x => x.Id == authData.OrganizationId)
            .Select(x => x.SetupCompletedAt != null)
            .FirstAsyncEF(cancellationToken);

        if (isSetUp || !await accessService.IsOrganizationOwner(authData, cancellationToken))
            return null;

        var space = await context.ActiveSpaces()
            .Where(x => x.OrganizationId == authData.OrganizationId)
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Select(x => new OrganizationSetupSpaceDto
            {
                Key = x.Key,
                Name = x.Name,
                IssueCount = context.ActiveIssues().Count(i => i.Status!.Epic!.SpaceId == x.Id),
            })
            .FirstOrDefaultAsyncEF(cancellationToken);

        return new OrganizationSetupDto { Space = space };
    }

    public async Task UpdateMemberProfile(UpdateMemberProfileRequest request, CancellationToken cancellationToken)
    {
        var isMember = await accessService.GetOrganizations(
            request.AuthData.UserId,
            organizations => organizations
                .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
                .AnyAsyncEF(cancellationToken));

        if (!isMember)
            throw new NotFoundException(ErrorMessages.UserNotFoundInOrganization);

        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? null
            : request.DisplayName.Trim();

        await coreOrganizationsService.UpdateMemberProfile(
            request.AuthData.OrganizationId,
            request.AuthData.UserId,
            displayName,
            request.Color,
            cancellationToken);
    }
}

public record CreateOrganizationRequest
{
    public Guid UserId { get; set; }

    [MaxLength(128)]
    [MinLength(3)]
    public required string Name { get; set; }

    /// <summary>
    /// Checked against <see cref="OrganizationSlug"/> by the service, which also refuses a too short one.
    /// </summary>
    [MaxLength(OrganizationSlug.MaxLength)]
    public required string Slug { get; set; }

    [MaxLength(7)]
    [MinLength(7)]
    public required string Color { get; set; }
}

public record GetOrganizationsRequest
{
    public Guid UserId { get; set; }
}

public record GetOrganizationRequest
{
    public required OrganizationAuthData AuthData { get; set; }
}

public record OrganizationListDto
{
    public required long Id { get; set; }
    public required string Name { get; set; }
    public required string? Color { get; set; }
    public required bool CanUpdate { get; set; }
    public required bool CanDelete { get; set; }
    public required bool CanLeave { get; set; }
    public required bool IsPersonal { get; set; }
    public required bool CanCreateSpaces { get; set; }
    public required string Slug { get; set; }
    public required string SlugPostfix { get; set; }
}

public record OrganizationDto
{
    public required long Id { get; set; }
    public required string Name { get; set; }
    public required string? Color { get; set; }
    public required bool CanCreateSpaces { get; set; }
    public required bool CanMassMove { get; set; }
    public required bool CanManage { get; set; }
    public required bool CanManageAttributes { get; set; }
    public required bool CanViewBilling { get; set; }
    public required string Slug { get; set; }
    public required string SlugPostfix { get; set; }
    public UserOrganizationPreferencesResponse Preferences { get; set; } = new();

    /// <summary>
    /// How the current user is shown in this organization.
    /// </summary>
    public required MemberProfileDto MemberProfile { get; set; }

    /// <summary>
    /// The organization setup window to show (BRD-293); null when the organization is set up or the user isn't
    /// its owner.
    /// </summary>
    public required OrganizationSetupDto? Setup { get; set; }

    /// <summary>
    /// The user's "Getting started" board (BRD-398), to open on entering the organization; null once they created an
    /// issue of their own here, or deleted the board or all its cards.
    /// </summary>
    public required long? OnboardingBoardId { get; set; }
}

/// <summary>
/// How a member is shown in an organization - taken from their profile when they joined, changeable by
/// them.
/// </summary>
public record MemberProfileDto
{
    public required string DisplayName { get; set; }
    public required string Initials { get; set; }
    public required string Color { get; set; }
}

public record UpdateMemberProfileRequest
{
    public OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// The name to show in this organization; null or blank takes it from the user's profile again.
    /// </summary>
    [MaxLength(129)]
    public string? DisplayName { get; set; }

    /// <summary>
    /// A <c>#rrggbb</c> color, validated like the other colors in the app (organization, space, ...).
    /// </summary>
    [Required]
    [MinLength(7)]
    [MaxLength(7)]
    public required string Color { get; set; }
}

public record JoinOrganizationRequest
{
    public Guid UserId { get; set; }
    public required string JoinCode { get; set; }
}

public record LeaveOrganizationRequest
{
    public Guid UserId { get; set; }
    public long OrganizationId { get; set; }
}

public record LoginRequest
{
    public Guid UserId { get; set; }
    public long OrganizationId { get; set; }
}

public record GetMembersRequest
{
    public required OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// Narrows candidates to members of this one space. When omitted, every space the
    /// requesting user can read is in scope.
    /// </summary>
    public string? SpaceKey { get; set; }
}

public record VisibleUser
{
    public required Guid UserId { get; set; }
    public required string DisplayName { get; set; }
    public required string Initials { get; set; }
    public required string Color { get; set; }
    public required bool IsCurrentUser { get; set; }
}

public record GetAttributesRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
}

public record AttributeDto
{
    public required long Id { get; set; }
    public required string Name { get; set; }
    public required string Color { get; set; }
    public required AttributeType Type { get; set; }

    /// <summary>
    /// Whether the attribute is used (BRD-179): in the organization's list, its default for spaces and epics following
    /// the organization's settings; in a space's or an epic's list, as in effect there.
    /// </summary>
    public required bool IsEnabled { get; set; }

    /// <summary>
    /// Whether the attribute's value is shown on cards - the organization's default or as in effect in a space or epic,
    /// like <see cref="IsEnabled"/>.
    /// </summary>
    public required bool ShowOnCard { get; set; }

    public required AttributeListValueDto[] ListValues { get; set; }
}

public record AttributeListValueDto
{
    public required long Id { get; set; }
    public required string Name { get; set; }
}

public record CompleteOrganizationSetupRequest
{
    public OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// Whether the user added demo data in the window - only for the metric.
    /// </summary>
    public bool DemoDataAdded { get; set; }
}

/// <summary>
/// What the setup window starts from - present on <see cref="OrganizationDto.Setup"/> only while the organization
/// isn't set up, for its owner.
/// </summary>
public record OrganizationSetupDto
{
    /// <summary>
    /// The space to name: the organization's oldest active one, normally the one sign-up created. Null when the
    /// organization has no active space.
    /// </summary>
    public required OrganizationSetupSpaceDto? Space { get; set; }
}

public record OrganizationSetupSpaceDto
{
    public required string Key { get; set; }
    public required string Name { get; set; }

    /// <summary>
    /// The space's active issues (e.g. saved from Telegram before the setup): changing the key changes their keys
    /// and links, so the window warns when there are any.
    /// </summary>
    public required int IssueCount { get; set; }
}
