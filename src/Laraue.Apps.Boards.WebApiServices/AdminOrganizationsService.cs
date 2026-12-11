using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DataAccess.Extensions;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// Every method here requires organization-level admin access (<c>EnsureAdminAccess</c>), as
/// opposed to plain organization membership handled by <see cref="IOrganizationsService"/> —
/// kept as a separate service/interface so the admin-gated surface can't accidentally be called
/// without going through an admin-authorized route (see <c>AdminOrganizationsController</c>).
/// </summary>
public interface IAdminOrganizationsService
{
    Task Update(
        EditOrganizationRequest request,
        CancellationToken cancellationToken);

    Task Delete(
        DeleteOrganizationRequest request,
        CancellationToken cancellationToken);

    Task RevokeAccess(
        RevokeAccessRequest request,
        CancellationToken cancellationToken);

    Task<string> RegenerateJoinCode(
        RegenerateJoinCodeRequest request,
        CancellationToken cancellationToken);

    Task SetUserPermissions(
        SetPermissionsRequest request,
        CancellationToken cancellationToken);

    Task<UserPermissions> GetUserPermissions(
        GetUserPermissionsRequest request,
        CancellationToken cancellationToken);

    Task<OrganizationMember[]> GetOrganizationMembers(
        GetOrganizationMembersRequest request,
        CancellationToken cancellationToken);

    Task<string?> GetOrganizationJoinCode(
        GetOrganizationJoinCodeRequest request,
        CancellationToken cancellationToken);

    Task<PermittableSpace[]> GetPermittableEntities(
        GetPermittableEntitiesRequest request,
        CancellationToken cancellationToken);

    Task<long> CreateAttribute(
        CreateAttributeRequest request,
        CancellationToken cancellationToken);

    Task UpdateAttribute(
        UpdateAttributeRequest request,
        CancellationToken cancellationToken);

    Task DeleteAttribute(
        DeleteAttributeRequest request,
        CancellationToken cancellationToken);

    Task ReorderAttributes(
        ReorderAttributesRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// The organization's full token spend ledger, optionally narrowed to one member -
    /// distinct from <c>BillingController.GetTransactions</c>, which only ever shows the
    /// caller's own spend. Requires <see cref="AdminAccessLevel.ViewBilling"/>. Not supported for
    /// a personal organization (see <see cref="PersonalOrganizationTransactionsNotSupportedException"/>).
    /// </summary>
    Task<ShortPaginatedResult<AdminBillingTransaction>> GetTransactions(
        GetAdminBillingTransactionsRequest request,
        CancellationToken cancellationToken);
}

public class AdminOrganizationsService(
    ICoreOrganizationsService coreOrganizationsService,
    DatabaseContext context,
    IAccessService accessService,
    IBillingTokenClient billingTokenClient,
    IMemberProfileReader memberProfileReader,
    ITokenVersionCache tokenVersionCache)
    : IAdminOrganizationsService
{
    public async Task Update(EditOrganizationRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            new OrganizationAuthData
            {
                OrganizationId = request.Id,
                UserId = request.UserId,
            },
            AdminAccessLevel.UpdateOrganization,
            "Updating organization",
            cancellationToken);

        if (!OrganizationSlug.IsValid(request.Slug))
        {
            var currentSlug = await context.Organizations
                .Where(x => x.Id == request.Id)
                .Select(x => x.Slug)
                .FirstAsync(cancellationToken);

            if (request.Slug != currentSlug)
                throw new BadRequestException(nameof(EditOrganizationRequest.Slug), ErrorMessages.InvalidOrganizationSlug);
        }

        await coreOrganizationsService.Update(
            request.Id,
            setters => setters
                .SetProperty(x => x.Color, request.Color)
                .SetProperty(x => x.Name, request.Name)
                .SetProperty(x => x.Slug, request.Slug),
            cancellationToken);
    }

    public async Task Delete(DeleteOrganizationRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            new OrganizationAuthData
            {
                OrganizationId = request.Id,
                UserId = request.UserId,
            },
            AdminAccessLevel.DeleteOrganization,
            "Deleting organization",
            cancellationToken);

        await coreOrganizationsService.Delete(request.Id, request.UserId, cancellationToken);
    }

    public async Task RevokeAccess(RevokeAccessRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Revoking organization access",
            cancellationToken);

        var userData = await context.ActiveOrganizationUsers()
            .Where(x => x.Id == request.OrganizationUserId)
            .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
            .Select(x => new
            {
                x.UserId,
                IsOwner = x.Organization!.OwnerId == x.UserId,
            })
            .FirstOrThrowNotFoundEFAsync(ErrorMessages.UserNotFoundInOrganization, cancellationToken);

        if (userData.IsOwner)
            throw new ForbiddenException(ErrorMessages.OwnerAccessCannotBeRevoked);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreOrganizationsService.RemoveMember(request.OrganizationUserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // The removed member's organization token stops working (TokenVersionService) - at once on this host.
        await tokenVersionCache.RemoveMember(userData.UserId, request.AuthData.OrganizationId, cancellationToken);
    }

    public async Task<string> RegenerateJoinCode(RegenerateJoinCodeRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Regenerating organization join code",
            cancellationToken);

        var newCode = StringGenerator.GenerateJoinCode();
        await context.ActiveOrganizations()
            .Where(x => x.Id == request.AuthData.OrganizationId)
            .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.JoinCode, newCode),
                cancellationToken);

        return newCode;
    }

    public async Task SetUserPermissions(SetPermissionsRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Setting user permissions",
            cancellationToken);

        var target = await context.ActiveOrganizationUsers()
            .Where(x => x.Id == request.OrganizationUserId)
            .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
            .Select(x => new
            {
                x.UserId,
                x.AdminAccessLevel,
                IsOwner = x.Organization!.OwnerId == x.UserId,
            })
            .FirstOrThrowNotFoundEFAsync(
                string.Format(ErrorMessages.EntityNotFound, "OrganizationUser", request.OrganizationUserId),
                cancellationToken);

        await EnsureCanGrant(
            request,
            target.UserId,
            target.AdminAccessLevel,
            target.IsOwner,
            cancellationToken);

        // Check that passed spaces belongs to organization
        if (request.UserPermissions.Direct.Count > 0)
        {
            var permittableSpaceKeys = (await coreOrganizationsService.GetPermittableEntities(
                request.AuthData.OrganizationId,
                cancellationToken))
                .Select(x => x.Key)
                .ToHashSet();

            var errors = request.UserPermissions.Direct.Keys
                .Where(key => !permittableSpaceKeys.Contains(key))
                .Select(key => string.Format(ErrorMessages.SpaceDirectPermissionEntityNotFound, key))
                .ToList();

            if (errors.Count != 0)
            {
                throw new BadRequestException(
                    new Dictionary<string, string?[]>
                    {
                        [nameof(UserPermissions.Direct)] = errors.ToArray(),
                    });
            }
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        await coreOrganizationsService.SetUserPermissions(
            request.OrganizationUserId,
            request.UserPermissions,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<UserPermissions> GetUserPermissions(GetUserPermissionsRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Reading user permissions",
            cancellationToken);

        await context.ActiveOrganizationUsers()
            .Where(x => x.Id == request.OrganizationUserId)
            .AnyOrThrowNotFoundEFAsync(
                x => x.OrganizationId == request.AuthData.OrganizationId,
                string.Format(ErrorMessages.EntityNotFound, "OrganizationUser", request.OrganizationUserId), cancellationToken);

        return await coreOrganizationsService.GetUserPermissions(
            request.OrganizationUserId,
            cancellationToken);
    }

    public async Task<OrganizationMember[]> GetOrganizationMembers(
        GetOrganizationMembersRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Listing organization members",
            cancellationToken);

        var data = await accessService.GetOrganizationMembers(
            request.AuthData.OrganizationId,
            query =>
            {
                return query
                    .Select(x => new OrganizationMember
                    {
                        Color = x.Color,
                        DisplayName = x.DisplayName,
                        Initials = x.Initials,
                        OrganizationUserId = x.Id,
                        UserId = x.UserId,
                        IsOwner = x.Organization!.OwnerId == x.UserId,
                        AdminAccessLevel = x.AdminAccessLevel,
                    })
                    .ToArrayAsyncEF(cancellationToken);
            });

        return data;
    }

    public async Task<string?> GetOrganizationJoinCode(GetOrganizationJoinCodeRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Reading organization join code",
            cancellationToken);

        return await context.ActiveOrganizations()
            .Where(o => o.Id == request.AuthData.OrganizationId)
            .Select(x => x.JoinCode)
            .FirstOrDefaultAsyncEF(cancellationToken);
    }

    public async Task<PermittableSpace[]> GetPermittableEntities(
        GetPermittableEntitiesRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.Manage,
            "Listing permittable entities",
            cancellationToken);

        return await coreOrganizationsService.GetPermittableEntities(
            request.AuthData.OrganizationId,
            cancellationToken);
    }

    public async Task<long> CreateAttribute(CreateAttributeRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.ManageAttributes,
            "Creating organization attribute",
            cancellationToken);

        if (request is { Type: AttributeType.List, ListValues.Length: < 1 })
            throw new BadRequestException(
                nameof(request.ListValues),
                ErrorMessages.ListAttributeRequiresOptions);

        if (request is { Type: not AttributeType.List, ListValues.Length: > 0 })
            throw new BadRequestException(
                nameof(request.ListValues),
                ErrorMessages.OnlyListAttributeHasOptions);

        return await coreOrganizationsService.CreateAttribute(
            request.AuthData.OrganizationId,
            request.Name,
            request.Color,
            request.Icon,
            request.Type,
            request.ListValues?.Select(x => x.Name).ToArray(),
            request.IsEnabled,
            request.ShowOnCard,
            cancellationToken);
    }

    public async Task UpdateAttribute(UpdateAttributeRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.ManageAttributes,
            "Updating organization attribute",
            cancellationToken);

        await EnsureAttributeExists(request.AuthData.OrganizationId, request.Id, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreOrganizationsService.UpdateAttribute(
            request.Id,
            request.Name,
            request.Color,
            request.Icon,
            request.ListValues?
                .Select(x => new UpdateAttributeListValueRequest
                {
                    Name = x.Name,
                    Id = x.Id,
                }).ToArray(),
            request.IsEnabled,
            request.ShowOnCard,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ReorderAttributes(ReorderAttributesRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.ManageAttributes,
            "Reordering organization attributes",
            cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreOrganizationsService.ReorderAttributes(
            request.AuthData.OrganizationId,
            request.AttributeIds,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteAttribute(DeleteAttributeRequest request, CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.ManageAttributes,
            "Deleting organization attribute",
            cancellationToken);

        await EnsureAttributeExists(request.AuthData.OrganizationId, request.Id, cancellationToken);

        await coreOrganizationsService.DeleteAttribute(request.Id, cancellationToken);
    }

    public async Task<ShortPaginatedResult<AdminBillingTransaction>> GetTransactions(
        GetAdminBillingTransactionsRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureAdminAccess(
            request.AuthData,
            AdminAccessLevel.ViewBilling,
            "Viewing organization billing transactions",
            cancellationToken);

        ShortPaginatedResult<TokenTransactionItem> page;
        try
        {
            page = await billingTokenClient.GetOrganizationTransactionsAsync(
                request.AuthData.OrganizationId,
                request.UserId,
                request.Pagination,
                cancellationToken);
        }
        catch (PersonalOrganizationTransactionsNotSupportedException)
        {
            throw new NotFoundException(
                string.Format(ErrorMessages.EntityNotFound, "Organization", request.AuthData.OrganizationId));
        }

        var transactions = page.MapTo(item => new AdminBillingTransaction
        {
            Id = item.Id,
            OwnerUserId = item.OwnerId,
            Status = item.Status,
            Reason = item.Reason,
            CreatedAt = item.CreatedAt,
            FinishedAt = item.FinishedAt,
            Delta = item.Delta,
            Error = item.Error,
            // Enriched with the owner's name afterwards.
            OwnerDisplayName = null,
        });

        await memberProfileReader.EnrichUsers(
            request.AuthData.OrganizationId,
            transactions.Data,
            cancellationToken);

        return transactions;
    }

    private async Task EnsureAttributeExists(long organizationId, long attributeId, CancellationToken cancellationToken)
    {
        var attributeExists = await context.Attributes
            .Where(x => x.Id == attributeId)
            .AnyAsyncEF(x => x.OrganizationId == organizationId, cancellationToken);

        if (!attributeExists)
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Attribute", attributeId));
    }

    /// <summary>
    /// The owner may set anyone's permissions. Any other admin (BRD-350) may not change their own row or the owner's,
    /// and may grant only admin flags they have themselves - otherwise a <see cref="AdminAccessLevel.Manage"/> admin
    /// could give themselves <see cref="AdminAccessLevel.All"/>. Nor may they edit an admin who has a flag they don't,
    /// which would let them strip a higher admin's access.
    /// </summary>
    private async Task EnsureCanGrant(
        SetPermissionsRequest request,
        Guid targetUserId,
        AdminAccessLevel targetAccessLevel,
        bool targetIsOwner,
        CancellationToken cancellationToken)
    {
        var caller = await context.ActiveOrganizationUsers()
            .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
            .Where(x => x.UserId == request.AuthData.UserId)
            .Select(x => new
            {
                x.AdminAccessLevel,
                IsOwner = x.Organization!.OwnerId == x.UserId,
            })
            .FirstAsyncEF(cancellationToken);

        if (caller.IsOwner)
            return;

        if (targetUserId == request.AuthData.UserId)
            throw new ForbiddenException(ErrorMessages.OwnPermissionsCannotBeChanged);

        if (targetIsOwner)
            throw new ForbiddenException(ErrorMessages.OwnerPermissionsCannotBeChanged);

        var targetNotOwned = targetAccessLevel & ~caller.AdminAccessLevel;
        if (targetNotOwned != AdminAccessLevel.None)
            throw new ForbiddenException(string.Format(ErrorMessages.AdminAccessLevelOfTargetExceedsOwn, targetNotOwned));

        var notOwned = request.UserPermissions.Admin & ~caller.AdminAccessLevel;
        if (notOwned != AdminAccessLevel.None)
            throw new ForbiddenException(string.Format(ErrorMessages.AdminAccessLevelExceedsOwn, notOwned));
    }

    private async Task EnsureAdminAccess(
        OrganizationAuthData authData,
        AdminAccessLevel accessLevel,
        string action,
        CancellationToken cancellationToken)
    {
        var hasAccess = await accessService.HasAccess(authData, accessLevel, cancellationToken);

        if (!hasAccess)
            throw new NotFoundException(
                string.Format(ErrorMessages.AdminAccessRequired, authData.OrganizationId, action, accessLevel));
    }
}

public record EditOrganizationRequest
{
    public long Id { get; set; }
    public Guid UserId { get; set; }

    [MaxLength(128)]
    [MinLength(3)]
    public required string Name { get; set; }

    /// <summary>
    /// Checked against <see cref="OrganizationSlug"/> by the service, which also refuses a too short one. An unchanged slug
    /// is kept as is, so an organization whose slug predates the rule (BRD-391) can still save its other settings.
    /// </summary>
    [MaxLength(OrganizationSlug.MaxLength)]
    public required string Slug { get; set; }

    [MaxLength(7)]
    [MinLength(7)]
    public required string Color { get; set; }
}

public record DeleteOrganizationRequest
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
}

public record RevokeAccessRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    public long OrganizationUserId { get; set; }
}

public record RegenerateJoinCodeRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
}

public record SetPermissionsRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    public long OrganizationUserId { get; set; }
    public required UserPermissions UserPermissions { get; set; }
}

public record GetUserPermissionsRequest
{
    public OrganizationAuthData AuthData { get; set; } = new ();
    public long OrganizationUserId { get; set; }
}

public record GetOrganizationMembersRequest
{
    public required OrganizationAuthData AuthData { get; set; }
}

public record GetOrganizationJoinCodeRequest
{
    public required OrganizationAuthData AuthData { get; set; }
}

public record OrganizationMember
{
    public required long OrganizationUserId { get; set; }
    public required Guid UserId { get; set; }
    public required string DisplayName { get; set; }
    public required string Initials { get; set; }
    public required string Color { get; set; }
    public required bool IsOwner { get; set; }
    public required AdminAccessLevel AdminAccessLevel { get; set; }
}

public record GetPermittableEntitiesRequest
{
    public required OrganizationAuthData AuthData { get; set; }
}

public record CreateAttributeRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();

    [MaxLength(64)]
    public required string Name { get; set; }

    [MinLength(7)]
    [MaxLength(7)]
    public required string Color { get; set; }

    /// <summary>
    /// The attribute's icon (BRD-423); <see cref="AttributeIcon.Tag"/> when not sent.
    /// </summary>
    [EnumDataType(typeof(AttributeIcon))]
    public AttributeIcon Icon { get; set; } = AttributeIcon.Tag;

    public required AttributeType Type { get; set; }

    public NewAttributeListValueDto[]? ListValues { get; set; }

    /// <summary>
    /// Whether spaces and epics that follow the organization's attribute settings use the attribute (BRD-179).
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Whether spaces and epics that follow the organization's attribute settings show its value on cards.
    /// </summary>
    public bool ShowOnCard { get; set; } = true;
}

public record UpdateAttributeRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();

    public long Id { get; set; }

    [MaxLength(64)]
    public required string Name { get; set; }

    [MinLength(7)]
    [MaxLength(7)]
    public required string Color { get; set; }

    /// <inheritdoc cref="CreateAttributeRequest.Icon"/>
    /// <remarks>Left as it is when not sent.</remarks>
    [EnumDataType(typeof(AttributeIcon))]
    public AttributeIcon? Icon { get; set; }

    public required UpdateAttributeListValueDto[]? ListValues { get; set; }

    /// <inheritdoc cref="CreateAttributeRequest.IsEnabled"/>
    /// <remarks>Left as it is when not sent.</remarks>
    public bool? IsEnabled { get; set; }

    /// <inheritdoc cref="CreateAttributeRequest.ShowOnCard"/>
    /// <remarks>Left as it is when not sent.</remarks>
    public bool? ShowOnCard { get; set; }
}

public record ReorderAttributesRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();

    /// <summary>
    /// Every attribute of the organization, in the new order.
    /// </summary>
    public required long[] AttributeIds { get; set; }
}

public record DeleteAttributeRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();

    public long Id { get; set; }
}

public record NewAttributeListValueDto
{
    [MaxLength(64)]
    public required string Name { get; set; }
}

public record UpdateAttributeListValueDto : NewAttributeListValueDto
{
    public long? Id { get; set; }
}

public record GetAdminBillingTransactionsRequest : IPaginatedRequest
{
    public OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// Optionally narrows the ledger to one team member's own spend.
    /// </summary>
    public Guid? UserId { get; set; }

    public required PaginationData Pagination { get; set; }
}

public sealed record AdminBillingTransaction : IEnrichableUser
{
    public required Guid Id { get; init; }
    public required Guid OwnerUserId { get; init; }

    /// <summary>
    /// The owner's name in the organization, filled by <see cref="IMemberProfileReader"/>.
    /// </summary>
    public required string? OwnerDisplayName { get; set; }

    Guid IEnrichableUser.UserId => OwnerUserId;
    string IEnrichableUser.DisplayName { set => OwnerDisplayName = value; }
    string IEnrichableUser.Initials { set { } }
    string IEnrichableUser.Color { set { } }

    public required TokenTransactionStatus Status { get; init; }
    public required TokenTransactionReason Reason { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime? FinishedAt { get; init; }
    public required long Delta { get; init; }
    public required string? Error { get; init; }
}
