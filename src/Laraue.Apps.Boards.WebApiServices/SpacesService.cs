using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Attributes;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.WebApiServices;

public interface ISpacesService
{
    Task<SpaceListDto[]> GetSpaces(
        GetSpacesRequest request,
        CancellationToken cancellationToken);
    
    Task<SpaceDetailsDto> GetSpace(
        GetSpaceRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// What a space is about (BRD-312): its description and links, for the space page. Needs read access - a space the
    /// caller can't read is a 404, like a missing one. They're changed with the other settings in <see cref="Update"/>.
    /// </summary>
    Task<SpaceAboutDto> GetAbout(
        GetSpaceRequest request,
        CancellationToken cancellationToken);
    
    Task<string> Create(
        CreateSpaceRequest request,
        CancellationToken cancellationToken);
    
    Task Update(
        UpdateSpaceRequest request,
        CancellationToken cancellationToken);
    
    Task Delete(
        DeleteSpaceRequest request,
        CancellationToken cancellationToken);
    
    Task<SpaceMember[]> GetMembers(
        GetSpaceMembersRequest request,
        CancellationToken cancellationToken);
}

public class SpacesService(
    ICoreSpacesService coreSpacesService,
    ICoreSpaceLinksService coreSpaceLinksService,
    ICoreAttributeSettingsService coreAttributeSettingsService,
    IAccessService accessService,
    DatabaseContext context)
    : ISpacesService
{
    public async Task<SpaceListDto[]> GetSpaces(
        GetSpacesRequest request,
        CancellationToken cancellationToken)
    {
        var spaces = await accessService.GetAvailableSpaces(
            request.AuthData,
            items => items
                .Select(x => new SpaceListDto
                {
                    Name = x.Name,
                    Color = x.Color,
                    Icon = x.Icon,
                    Key = x.Key,
                })
                .ToArrayAsyncLinqToDB(cancellationToken),
            includeDeleted: false,
            cancellationToken: cancellationToken);

        return spaces;
    }

    public async Task<SpaceDetailsDto> GetSpace(GetSpaceRequest request, CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.Key,
            cancellationToken);
        
        var spaceAccessLevel = await accessService.GetAccessLevelsBySpaceId(request.AuthData, spaceId, includeDeleted: false, cancellationToken: cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Space", request.Key));

        return new SpaceDetailsDto
        {
            CanDelete = spaceAccessLevel.CanDeleteSpace,
            CanUpdate = spaceAccessLevel.CanUpdateSpace,
            CanCreateEpics = spaceAccessLevel.CanCreateEpic,
        };
    }

    public async Task<SpaceAboutDto> GetAbout(GetSpaceRequest request, CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.Key,
            cancellationToken);

        var accessLevels = await accessService
            .GetAccessLevelsBySpaceId(request.AuthData, spaceId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", request.Key))
            .EnsureOrThrowNotFound(
                a => a.CanRead,
                string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", request.Key));

        var description = await context.Spaces
            .Where(x => x.Id == spaceId)
            .Select(x => x.Description)
            .FirstAsync(cancellationToken);

        var links = await context.SpaceLinks
            .Where(x => x.SpaceId == spaceId)
            .OrderBy(x => x.Id)
            .Select(x => new SpaceLinkDto
            {
                Id = x.Id,
                Url = x.Url,
                Description = x.Description,
            })
            .ToArrayAsync(cancellationToken);

        return new SpaceAboutDto
        {
            Description = description,
            Links = links,
            CanEdit = accessLevels.CanUpdateSpace,
        };
    }

    public async Task<string> Create(CreateSpaceRequest request, CancellationToken cancellationToken)
    {
        var canCreateSpaces = await accessService.CanCreateSpaces(
            request.AuthData.OrganizationId,
            request.AuthData.UserId,
            cancellationToken);

        if (!canCreateSpaces)
            throw new NotFoundException(string.Format(ErrorMessages.EntityActionForbidden, "Organization", request.AuthData.OrganizationId, "space creation"));

        return await coreSpacesService.Create(
            request.AuthData.OrganizationId,
            request.AuthData.UserId,
            request.Key,
            request.Name,
            request.Color,
            request.Icon,
            cancellationToken);
    }

    public async Task Update(UpdateSpaceRequest request, CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.OldKey,
            cancellationToken);
        
        await accessService.GetAccessLevelsBySpaceId(request.AuthData, spaceId, includeDeleted: false, cancellationToken: cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Space", request.OldKey))
            .EnsureOrThrowForbidden(a => a.CanUpdateSpace, string.Format(ErrorMessages.EntityNotAccessible, "Space", request.OldKey));

        // The settings, description, links and attribute settings are saved together: a failure in any of them
        // changes nothing.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        await coreSpacesService.Update(
            spaceId,
            setters =>
            {
                setters
                    .SetProperty(x => x.Color, request.Color)
                    .SetProperty(x => x.Name, request.Name)
                    .SetProperty(x => x.Key, request.NewKey.ToUpper());
                if (request.Icon is { } icon)
                {
                    setters.SetProperty(x => x.Icon, icon);
                }
                if (request.Description is not null)
                {
                    setters.SetProperty(x => x.Description, description);
                }
            },
            cancellationToken);

        if (request.Links is not null)
        {
            await coreSpaceLinksService.Replace(
                spaceId,
                request.Links
                    .Select(x => new SpaceLinkChange(x.Url.Trim(), x.Description.Trim()))
                    .ToList(),
                request.AuthData.UserId,
                cancellationToken);
        }

        if (request.AttributeSettings is not null)
        {
            await coreAttributeSettingsService.SaveSpace(
                spaceId,
                request.AttributeSettings.ToChanges(),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task Delete(DeleteSpaceRequest request, CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.Key,
            cancellationToken);
        
        await accessService.GetAccessLevelsBySpaceId(request.AuthData, spaceId, includeDeleted: false, cancellationToken: cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Space", request.Key))
            .EnsureOrThrowForbidden(a => a.CanDeleteSpace, string.Format(ErrorMessages.EntityNotAccessible, "Space", request.Key));

        await coreSpacesService.Delete(spaceId, request.AuthData.ToActor(), cancellationToken);
    }

    public async Task<SpaceMember[]> GetMembers(GetSpaceMembersRequest request, CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.Key,
            cancellationToken);
        
        var members = await accessService.GetVisibleUsers(
            [spaceId],
            query => query
                .Select(x => new SpaceMember
                {
                    UserId = x.UserId,
                    Initials = x.Initials,
                    DisplayName = x.DisplayName,
                    Color = x.Color,
                    IsCurrentUser = x.UserId == request.AuthData.UserId,
                })
                .ToArrayAsyncEF(cancellationToken));

        return members;
    }
}

public record CreateSpaceRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    
    [MaxLength(128)]
    [MinLength(3)]
    public required string Name { get; set; }
    
    [MaxLength(7)]
    [MinLength(7)]
    public required string Color { get; set; }

    /// <summary>
    /// The space's icon (BRD-425); <see cref="AppIcon.Stack"/> when not sent.
    /// </summary>
    [EnumDataType(typeof(AppIcon))]
    public AppIcon Icon { get; set; } = AppIcon.Stack;
    
    [SpaceKey]
    public required string Key { get; set; }
}

public record UpdateSpaceRequest
{
    public OrganizationAuthData AuthData { get; set; }

    public string OldKey { get; set; } = string.Empty;
    
    [MaxLength(128)]
    [MinLength(3)]
    public required string Name { get; set; }
    
    [MaxLength(7)]
    [MinLength(7)]
    public required string Color { get; set; }

    /// <summary>
    /// The space's icon (BRD-425); null leaves it as it is.
    /// </summary>
    [EnumDataType(typeof(AppIcon))]
    public AppIcon? Icon { get; set; }
    
    [SpaceKey]
    public required string NewKey { get; set; }

    /// <summary>
    /// The space's description (markdown, BRD-312): null leaves it as it is, empty clears it.
    /// </summary>
    [MaxLength(Constraints.MaxSpaceDescriptionLength)]
    public string? Description { get; set; }

    /// <summary>
    /// The space's links, the whole list in order: it replaces the saved one. Null leaves the links as they are; an
    /// empty list removes them all.
    /// </summary>
    [MaxLength(Constraints.MaxSpaceLinksPerSpace)]
    public List<SpaceLinkRequest>? Links { get; set; }

    /// <summary>
    /// The space's attribute settings (BRD-179); null leaves them as they are.
    /// </summary>
    public AttributeSettingsUpdate? AttributeSettings { get; set; }
}

public record SpaceLinkRequest
{
    [Required]
    [HttpUrl]
    [MaxLength(Constraints.MaxSpaceLinkUrlLength)]
    public required string Url { get; init; }

    [Required]
    [MinLength(1)]
    [MaxLength(Constraints.MaxSpaceLinkDescriptionLength)]
    public required string Description { get; init; }
}

public record DeleteSpaceRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public required string Key { get; set; }
}

public record GetSpacesRequest
{
    public required OrganizationAuthData AuthData { get; set; }
}

public record SpaceListDto
{
    public required string Name { get; set; }
    public required string Color { get; set; }
    public required AppIcon Icon { get; set; }
    public required string Key { get; set; }
}

public record GetSpaceRequest
{
    public required OrganizationAuthData AuthData { get; set; }
    public required string Key { get; set; }
}

public record SpaceDetailsDto
{
    public required bool CanCreateEpics { get; set; }
    public required bool CanUpdate { get; set; }
    public required bool CanDelete { get; set; }
}

public record SpaceAboutDto
{
    /// <summary>Markdown, or null when the space has none.</summary>
    public required string? Description { get; init; }

    public required SpaceLinkDto[] Links { get; init; }

    /// <summary>Whether the caller may change the description and links.</summary>
    public required bool CanEdit { get; init; }
}

public record SpaceLinkDto
{
    public required long Id { get; init; }

    public required string Url { get; init; }

    /// <summary>Markdown: what the link is and when it matters.</summary>
    public required string Description { get; init; }
}

public record GetSpaceMembersRequest
{
    public required OrganizationAuthData AuthData { get; set; }
    public required string Key { get; set; }
}

public record SpaceMember
{
    public required Guid UserId { get; set; }
    public required string DisplayName { get; set; }
    public required string Initials { get; set; }
    public required string Color { get; set; }
    public required bool IsCurrentUser { get; set; }
}
