using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Metrics;
using Laraue.Apps.Boards.Services.Identity;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Boards.Services.Resources;
using Laraue.Apps.Identity.Internal.Contracts;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Attribute = Laraue.Apps.Boards.DataAccess.Models.Attribute;

namespace Laraue.Apps.Boards.Services;

public interface ICoreOrganizationsService
{
    Task<CreateOrganizationResponse> Create(
        Guid ownerId,
        string slug,
        string name,
        string color,
        CancellationToken cancellationToken);
    
    Task Update(
        long id,
        Action<UpdateSettersBuilder<Organization>> setters,
        CancellationToken cancellationToken);
    
    Task Delete(
        long id,
        Guid deleterId,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Whether the user is a current member (see <see cref="OrganizationUser.LeftAt"/>).
    /// </summary>
    Task<bool> HasMember(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Adds the user as a member with no permissions. A former member gets their row back, with the
    /// name/color they had; a new one is shown by their Laraue.Apps.Identity profile. Calls Identity,
    /// so call it outside a transaction.
    /// </summary>
    Task<long> AddMember(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Makes the member a former member (<see cref="OrganizationUser.LeftAt"/>): clears their
    /// organization-wide and space permissions, keeping the row so their name is still shown. Must be
    /// called within a transaction.
    /// </summary>
    Task RemoveMember(
        long organizationUserId,
        CancellationToken cancellationToken);
    
    Task<long?> GetOrganizationIdByJoinCode(
        string code,
        CancellationToken cancellationToken);
    
    Task SetUserPermissions(
        long organizationUserId,
        UserPermissions userPermissions,
        CancellationToken cancellationToken);

    Task<UserPermissions> GetUserPermissions(
        long organizationUserId,
        CancellationToken cancellationToken);

    Task<PermittableSpace[]> GetPermittableEntities(
        long organizationId,
        CancellationToken cancellationToken);
    
    Task<UserOrganizationPreferencesResponse> GetPreferences(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets how the member is shown in the organization, with initials derived from
    /// <paramref name="displayName"/>. A null <paramref name="displayName"/> takes the name and initials
    /// from the user's Laraue.Apps.Identity profile again, so call it outside a transaction.
    /// </summary>
    Task UpdateMemberProfile(
        long organizationId,
        Guid userId,
        string? displayName,
        string color,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Creates an attribute, last in the organization's order.
    /// </summary>
    Task<long> CreateAttribute(
        long organizationId,
        string name,
        string color,
        AttributeType attributeType,
        string[]? listValues,
        bool isEnabled,
        bool showOnCard,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Updates an attribute; <paramref name="isEnabled"/> and <paramref name="showOnCard"/> stay as they are when null.
    /// </summary>
    Task UpdateAttribute(
        long attributeId,
        string name,
        string color,
        UpdateAttributeListValueRequest[]? listValues,
        bool? isEnabled,
        bool? showOnCard,
        CancellationToken cancellationToken);

    /// <summary>
    /// Puts the organization's attributes in the order of <paramref name="attributeIds"/>, which must list each of them
    /// once - <see cref="BadRequestException"/> otherwise. Needs a transaction opened by the caller.
    /// </summary>
    Task ReorderAttributes(
        long organizationId,
        IReadOnlyList<long> attributeIds,
        CancellationToken cancellationToken);
    
    Task DeleteAttribute(
        long attributeId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks the organization as set up (BRD-293). The setup window saves the space name and the demo data through
    /// the regular endpoints first; <paramref name="demoDataAdded"/> only labels the metric. False, with nothing
    /// changed, when it was already set up.
    /// </summary>
    Task<bool> CompleteSetup(
        long organizationId,
        bool demoDataAdded,
        CancellationToken cancellationToken);
}

public class CoreOrganizationsService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    UserIdentityService.UserIdentityServiceClient identityClient,
    BoardsMetrics metrics)
    : ICoreOrganizationsService
{
    public async Task<CreateOrganizationResponse> Create(
        Guid ownerId,
        string slug,
        string name,
        string color,
        CancellationToken cancellationToken)
    {
        var ownerProfile = await GetNewMemberProfileAsync(ownerId, cancellationToken);
        var timestamp = dateTimeProvider.UtcNow;

        var entity = OrganizationDefaults.GetNewOrganizationEntity(
            ownerId,
            slug,
            name,
            color,
            timestamp,
            isPersonal: false,
            ownerProfile);

        // No setup window and no hint cards (BRD-398): the team's first space is named after it, so its issues
        // read as the team's (ACM-1 for "Acme Studio") rather than DEF-1.
        var space = entity.Spaces!.Single();
        space.Name = name;
        space.Key = SpaceKey.FromName(name);
        entity.SetupCompletedAt = timestamp;

        context.Organizations.Add(entity);
        await context.SaveChangesAsync(cancellationToken);

        metrics.RecordOrganizationCreated(OrganizationType.Organization);

        return new CreateOrganizationResponse
        {
            Slug = entity.Slug,
            SlugPostfix = entity.SlugPostfix,
            Id = entity.Id,
        };
    }

    public Task Update(long id, Action<UpdateSettersBuilder<Organization>> setters, CancellationToken cancellationToken)
    {
        var date = dateTimeProvider.UtcNow;

        return context.ActiveOrganizations()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(
                update =>
                {
                    setters(update);
                    update
                        .SetProperty(p => p.UpdatedAt, date);
                },
                cancellationToken);
    }

    public async Task Delete(long id, Guid deleterId, CancellationToken cancellationToken)
    {
        var isPersonalOrganization = await context.Organizations
            .Where(o => o.Type == OrganizationType.Personal)
            .Where(o => o.Id == id)
            .AnyAsyncEF(cancellationToken);

        if (isPersonalOrganization)
            throw new ForbiddenException("Personal organization cannot be deleted.");

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var deletedAt = dateTimeProvider.UtcNow;

        var spaceIds = context.Spaces
            .Where(c => c.OrganizationId == id)
            .Select(x => (long?)x.Id);

        var epicIds = context.Epics
            .Where(x => spaceIds.Contains(x.SpaceId))
            .Select(x => (long?)x.Id);

        var statusIds = context.Statuses
            .Where(x => epicIds.Contains(x.EpicId))
            .Select(x => (long?)x.Id);

        await context.Issues
            .Where(x => statusIds.Contains(x.StatusId))
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, deleterId),
                cancellationToken);

        await context.Statuses
            .Where(x => epicIds.Contains(x.EpicId))
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, deleterId),
                cancellationToken);

        await context.Epics
            .Where(x => spaceIds.Contains(x.SpaceId))
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, deleterId),
                cancellationToken);

        await context.Spaces
            .Where(c => c.OrganizationId == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, deleterId),
                cancellationToken);

        await context.Organizations
            .Where(c => c.Id == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, deleterId),
                cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public Task<bool> HasMember(long organizationId, Guid userId, CancellationToken cancellationToken)
    {
        return context.ActiveOrganizationUsers()
            .Where(x => x.OrganizationId == organizationId)
            .Where(x => x.UserId == userId)
            .AnyAsyncEF(cancellationToken);
    }

    public async Task<long> AddMember(long organizationId, Guid userId, CancellationToken cancellationToken)
    {
        var formerMemberId = await context.OrganizationUsers
            .Where(x => x.OrganizationId == organizationId && x.UserId == userId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (formerMemberId is not null)
        {
            await context.OrganizationUsers
                .Where(x => x.Id == formerMemberId)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.LeftAt, (DateTime?)null), cancellationToken);

            return formerMemberId.Value;
        }

        var profile = await GetNewMemberProfileAsync(userId, cancellationToken);
        var user = new OrganizationUser
        {
            OrganizationId = organizationId,
            UserId = userId,
            DisplayName = profile.DisplayName,
            Initials = profile.Initials,
            Color = profile.Color,
        };
        
        context.OrganizationUsers.Add(user);

        await context.SaveChangesAsync(cancellationToken);

        return user.Id;
    }

    public async Task RemoveMember(long organizationUserId, CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        await context.DirectSpacePermissions
            .Where(x => x.OrganizationUserId == organizationUserId)
            .ExecuteDeleteAsync(cancellationToken);

        var leftAt = dateTimeProvider.UtcNow;
        await context.OrganizationUsers
            .Where(x => x.Id == organizationUserId)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(x => x.LeftAt, leftAt)
                    .SetProperty(x => x.AdminAccessLevel, AdminAccessLevel.None)
                    .SetProperty(x => x.CanRead, false)
                    .SetProperty(x => x.CanManageRetros, false)
                    .SetProperty(x => x.CanCreateSpaces, false)
                    .SetProperty(x => x.CanUpdateSpaces, false)
                    .SetProperty(x => x.CanDeleteSpaces, false)
                    .SetProperty(x => x.CanCreateEpics, false)
                    .SetProperty(x => x.CanUpdateEpics, false)
                    .SetProperty(x => x.CanDeleteEpics, false)
                    .SetProperty(x => x.CanCreateIssues, false)
                    .SetProperty(x => x.CanUpdateIssues, false)
                    .SetProperty(x => x.CanDeleteIssues, false),
                cancellationToken);
    }

    private async Task<MemberProfile> GetNewMemberProfileAsync(Guid userId, CancellationToken cancellationToken)
    {
        var globalUserId = await context.Users
            .Where(x => x.Id == userId)
            .Select(x => x.GlobalUserId)
            .FirstAsyncEF(cancellationToken);

        return await identityClient.GetNewMemberProfileAsync(globalUserId, cancellationToken);
    }

    public async Task<long?> GetOrganizationIdByJoinCode(string code, CancellationToken cancellationToken)
    {
        return (await context.ActiveOrganizations()
            .Where(x => x.JoinCode == code)
            .Select(x => new { x.Id })
            .FirstOrDefaultAsyncEF(cancellationToken))?.Id;
    }
    
    public async Task SetUserPermissions(
        long organizationUserId,
        UserPermissions userPermissions,
        CancellationToken cancellationToken)
    {
        NormalizePermissions(userPermissions);
        
        // Remove old permissions
        await context.DirectSpacePermissions
            .Where(x => x.OrganizationUserId == organizationUserId)
            .ExecuteDeleteAsync(cancellationToken);
        
        // Set organization permissions
        await context.OrganizationUsers
            .Where(x => x.Id == organizationUserId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(p => p.AdminAccessLevel, userPermissions.Admin)
                
                .SetProperty(p => p.CanRead, userPermissions.Global.CanRead)
                .SetProperty(p => p.CanManageRetros, userPermissions.Global.CanManageRetros)

                .SetProperty(p => p.CanCreateSpaces, userPermissions.Global.CanCreateSpaces)
                .SetProperty(p => p.CanUpdateSpaces, userPermissions.Global.CanUpdateSpaces)
                .SetProperty(p => p.CanDeleteSpaces, userPermissions.Global.CanDeleteSpaces)
                
                .SetProperty(p => p.CanCreateEpics, userPermissions.Global.CanCreateEpics)
                .SetProperty(p => p.CanUpdateEpics, userPermissions.Global.CanUpdateEpics)
                .SetProperty(p => p.CanDeleteEpics, userPermissions.Global.CanDeleteEpics)
                
                .SetProperty(p => p.CanCreateIssues, userPermissions.Global.CanCreateIssues)
                .SetProperty(p => p.CanUpdateIssues, userPermissions.Global.CanUpdateIssues)
                .SetProperty(p => p.CanDeleteIssues, userPermissions.Global.CanDeleteIssues)
                , cancellationToken);

        var organizationData = await context.OrganizationUsers
            .Where(x => x.Id == organizationUserId)
            .Select(x => new { x.OrganizationId })
            .FirstAsyncEF(cancellationToken);

        var spaceIdsByKeys = await context.ActiveSpaces()
            .Where(x => x.OrganizationId == organizationData.OrganizationId)
            .Where(x => userPermissions.Direct.Select(p => p.Key).Contains(x.Key))
            .ToDictionaryAsyncEF(x => x.Key, x => x.Id, cancellationToken);
        
        // Set spaces direct permissions
        foreach (var spaceLevel in userPermissions.Direct)
        {
            var spacePermission = new DirectSpacePermission
            {
                OrganizationUserId = organizationUserId,
                SpaceId = spaceIdsByKeys[spaceLevel.Key],
                CanRead = spaceLevel.Value.CanRead,
                CanUpdate = spaceLevel.Value.CanUpdate,
                CanDelete = spaceLevel.Value.CanDelete,
                CanManageRetros = spaceLevel.Value.CanManageRetros,
                CanCreateEpics = spaceLevel.Value.CanCreateEpics,
                CanUpdateEpics = spaceLevel.Value.CanUpdateEpics,
                CanDeleteEpics = spaceLevel.Value.CanDeleteEpics,
                CanCreateIssues = spaceLevel.Value.CanCreateIssues,
                CanUpdateIssues = spaceLevel.Value.CanUpdateIssues,
                CanDeleteIssues = spaceLevel.Value.CanDeleteIssues,
            };

            context.DirectSpacePermissions.Add(spacePermission);
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<UserPermissions> GetUserPermissions(long organizationUserId, CancellationToken cancellationToken)
    {
        var organizationAccessLevel = await context.OrganizationUsers
            .Where(x => x.Id == organizationUserId)
            .Select(x => new 
            {
                x.AdminAccessLevel,
                x.CanManageRetros,
                x.CanCreateSpaces,
                x.CanUpdateSpaces,
                x.CanDeleteSpaces,
                x.CanCreateEpics,
                x.CanUpdateEpics,
                x.CanDeleteEpics,
                x.CanCreateIssues,
                x.CanUpdateIssues,
                x.CanDeleteIssues,
                x.CanRead,
            })
            .FirstOrThrowNotFoundEFAsync($"User: {organizationUserId} is not found in organization", cancellationToken);

        var spaceAccessLevels = await context.DirectSpacePermissions
            .Where(x => x.OrganizationUserId == organizationUserId)
            .Select(x => new
            {
                SpaceKey = x.Space!.Key,
                AccessLevel = new DirectSpaceAccessLevel
                {
                    CanCreateEpics = x.CanCreateEpics,
                    CanUpdateEpics = x.CanUpdateEpics,
                    CanDeleteEpics = x.CanDeleteEpics,
                    CanCreateIssues = x.CanCreateIssues,
                    CanUpdateIssues = x.CanUpdateIssues,
                    CanDeleteIssues = x.CanDeleteIssues,
                    CanRead = x.CanRead,
                    CanDelete = x.CanDelete,
                    CanUpdate = x.CanUpdate,
                    CanManageRetros = x.CanManageRetros,
                },
            })
            .ToDictionaryAsyncEF(x => x.SpaceKey, x => x.AccessLevel, cancellationToken);

        var permissions = new UserPermissions
        {
            Admin = organizationAccessLevel.AdminAccessLevel,
            Global = new GlobalAccessLevels
            {
                CanManageRetros = organizationAccessLevel.CanManageRetros,
                CanCreateEpics = organizationAccessLevel.CanCreateEpics,
                CanUpdateEpics = organizationAccessLevel.CanUpdateEpics,
                CanDeleteEpics = organizationAccessLevel.CanDeleteEpics,
                CanCreateIssues = organizationAccessLevel.CanCreateIssues,
                CanUpdateIssues = organizationAccessLevel.CanUpdateIssues,
                CanCreateSpaces =  organizationAccessLevel.CanCreateSpaces,
                CanUpdateSpaces = organizationAccessLevel.CanUpdateSpaces,
                CanDeleteSpaces = organizationAccessLevel.CanDeleteSpaces,
                CanDeleteIssues =  organizationAccessLevel.CanDeleteIssues,
                CanRead = organizationAccessLevel.CanRead,
            },
            Direct = spaceAccessLevels
        };
        
        NormalizePermissions(permissions);

        return permissions;
    }

    public async Task<PermittableSpace[]> GetPermittableEntities(
        long organizationId,
        CancellationToken cancellationToken)
    {
        return await context.ActiveSpaces()
            .Where(x => x.OrganizationId == organizationId)
            .Select(x => new PermittableSpace(x.Key, x.Name, x.Color))
            .ToArrayAsyncEF(cancellationToken);
    }
    
    public async Task<UserOrganizationPreferencesResponse> GetPreferences(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var preferences = await context.UserOrganizationPreferences
            .Where(x => x.UserId == userId)
            .Where(x => x.OrganizationId == organizationId)
            .FirstOrDefaultAsyncEF(cancellationToken)
                ?? GetDefaultPreferences(organizationId, userId);

        return new UserOrganizationPreferencesResponse
        {
            SelectedSpaceId = preferences.SelectedSpaceId,
        };
    }

    public async Task UpdateMemberProfile(
        long organizationId,
        Guid userId,
        string? displayName,
        string color,
        CancellationToken cancellationToken)
    {
        var profile = displayName is null
            ? await GetNewMemberProfileAsync(userId, cancellationToken) with { Color = color }
            : new MemberProfile(displayName, UserInitials.FromDisplayName(displayName), color);

        await context.OrganizationUsers
            .Where(x => x.OrganizationId == organizationId)
            .Where(x => x.UserId == userId)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(x => x.DisplayName, profile.DisplayName)
                    .SetProperty(x => x.Initials, profile.Initials)
                    .SetProperty(x => x.Color, profile.Color),
                cancellationToken);
    }

    public async Task<long> CreateAttribute(
        long organizationId,
        string name,
        string color,
        AttributeType attributeType,
        string[]? listValues,
        bool isEnabled,
        bool showOnCard,
        CancellationToken cancellationToken)
    {
        var lastSortOrder = await context.Attributes
            .Where(x => x.OrganizationId == organizationId)
            .MaxAsync(x => (int?)x.SortOrder, cancellationToken);

        var attribute = new Attribute
        {
            Name = name,
            AttributeType = attributeType,
            Color = color,
            OrganizationId = organizationId,
            IsEnabled = isEnabled,
            ShowOnCard = showOnCard,
            SortOrder = lastSortOrder + 1 ?? 0,
            AttributeListValues = listValues?
                .Select(x => new AttributeListValue
                {
                    Value = x
                })
                .ToList()
        };
        
        context.Add(attribute);
        await context.SaveChangesAsync(cancellationToken);
        
        return attribute.Id;
    }

    public async Task UpdateAttribute(
        long attributeId,
        string name,
        string color,
        UpdateAttributeListValueRequest[]? listValues,
        bool? isEnabled,
        bool? showOnCard,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();
        
        var updatedCount = await context.Attributes
            .Where(x => x.Id == attributeId)
            .ExecuteUpdateAsync(
                setters =>
                {
                    setters
                        .SetProperty(x => x.Name, name)
                        .SetProperty(x => x.Color, color);
                    if (isEnabled.HasValue)
                    {
                        setters.SetProperty(x => x.IsEnabled, isEnabled.Value);
                    }
                    if (showOnCard.HasValue)
                    {
                        setters.SetProperty(x => x.ShowOnCard, showOnCard.Value);
                    }
                },
                cancellationToken);

        if (updatedCount == 0)
            return;

        if (listValues == null || listValues.Length == 0)
        {
            await context.AttributeListValues
                .Where(x => x.AttributeId == attributeId)
                .ExecuteDeleteAsync(cancellationToken);
            
            return;
        }

        var oldListValues = await context.AttributeListValues
            .Where(x => x.AttributeId == attributeId)
            .ToArrayAsyncEF(cancellationToken);
        
        var oldListValuesDictionary = oldListValues.ToDictionary(x => x.Id, x => x);

        foreach (var listValue in listValues)
        {
            // Update old
            if (listValue.Id.HasValue && oldListValuesDictionary.TryGetValue(listValue.Id.Value, out var oldValue))
            {
                oldValue.Value = listValue.Name;
                context.Attach(oldValue).State = EntityState.Modified;
            }
            // Insert new
            else
                context.Add(new AttributeListValue
                {
                    Value = listValue.Name,
                    AttributeId = attributeId,
                });
        }
        
        // Delete old
        var allListValueIds = listValues
            .Where(x => x.Id.HasValue)
            .Select(x => x.Id!.Value);

        var toDelete = oldListValuesDictionary.Keys
            .Except(allListValueIds)
            .ToArray();
        
        if (toDelete.Length > 0)
            await context.AttributeListValues
                .Where(x => ((IEnumerable<long>)toDelete).Contains(x.Id))
                .ExecuteDeleteAsync(cancellationToken);
        
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task ReorderAttributes(
        long organizationId,
        IReadOnlyList<long> attributeIds,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var attributes = await context.Attributes
            .Where(x => x.OrganizationId == organizationId)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (attributeIds.Count != attributes.Count
            || !attributeIds.ToHashSet().SetEquals(attributes.Keys))
        {
            throw new BadRequestException(nameof(attributeIds), ErrorMessages.AttributeOrderIncomplete);
        }

        for (var i = 0; i < attributeIds.Count; i++)
        {
            attributes[attributeIds[i]].SortOrder = i;
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public Task DeleteAttribute(long attributeId, CancellationToken cancellationToken)
    {
        return context.Attributes
            .Where(x => x.Id == attributeId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<bool> CompleteSetup(
        long organizationId,
        bool demoDataAdded,
        CancellationToken cancellationToken)
    {
        // Conditional, so of two concurrent calls only one sees a row updated.
        var updatedCount = await context.ActiveOrganizations()
            .Where(x => x.Id == organizationId && x.SetupCompletedAt == null)
            .ExecuteUpdateAsync(
                u => u
                    .SetProperty(x => x.SetupCompletedAt, dateTimeProvider.UtcNow)
                    .SetProperty(x => x.SetupDemoDataAdded, demoDataAdded),
                cancellationToken);

        if (updatedCount == 0)
            return false;

        metrics.RecordOrganizationSetupCompleted(demoDataAdded);

        return true;
    }

    private static UserOrganizationPreferences GetDefaultPreferences(
        long organizationId,
        Guid userId)
    {
        return new UserOrganizationPreferences
        {
            UserId = userId,
            OrganizationId = organizationId,
        };
    }

    /// <summary>
    /// Add explicit implicitly added permissions, e.g. Read is always need when Write is active.
    /// </summary>
    private void NormalizePermissions(UserPermissions permissions)
    {
        // Global access setup
        var global = permissions.Global;

        // Add read when any other permission is granted
        if (global.CanCreateSpaces || global.CanUpdateSpaces || global.CanDeleteSpaces
            || global.CanCreateEpics || global.CanUpdateEpics || global.CanDeleteEpics
            || global.CanCreateIssues || global.CanUpdateIssues ||  global.CanDeleteIssues)
        {
            global.CanRead = true;
        }
        
        // Use inheritance from top to the bottom levels
        if (global.CanCreateSpaces)
            global.CanCreateEpics = true;
        
        if (global.CanCreateEpics)
            global.CanCreateIssues = true;
        
        if (global.CanUpdateSpaces)
            global.CanUpdateEpics = true;
        
        if (global.CanUpdateEpics)
            global.CanUpdateIssues = true;
        
        if (global.CanDeleteSpaces)
            global.CanDeleteEpics = true;
        
        if (global.CanDeleteEpics)
            global.CanDeleteIssues = true;
        
        // Direct access setup. Do the same, but see also to the global level to merge access level.
        foreach (var directSpaceAccess in permissions.Direct)
        {
            var direct = directSpaceAccess.Value;
            
            // inheritance from global
            if (global.CanRead)
                direct.CanRead = true;
            
            if (global.CanUpdateSpaces)
                direct.CanUpdate = true;
            
            if (global.CanDeleteSpaces)
                direct.CanDelete = true;

            if (global.CanManageRetros)
                direct.CanManageRetros = true;

            if (global.CanCreateEpics)
                direct.CanCreateEpics = true;
            
            if (global.CanUpdateEpics)
                direct.CanUpdateEpics = true;
            
            if (global.CanDeleteEpics)
                direct.CanDeleteEpics = true;
            
            if (global.CanCreateIssues)
                direct.CanCreateIssues = true;
            
            if (global.CanUpdateIssues)
                direct.CanUpdateIssues = true;
            
            if (global.CanDeleteIssues)
                direct.CanDeleteIssues = true;
            
            // inheritance from bottom to top levels
            if (direct.CanUpdate || direct.CanDelete
                || direct.CanCreateEpics || direct.CanUpdateEpics || direct.CanDeleteEpics
                || direct.CanCreateIssues || direct.CanUpdateIssues ||  direct.CanDeleteIssues)
                direct.CanRead = true;
            
            if (direct.CanCreateEpics)
                direct.CanCreateIssues = true;
            
            if (direct.CanUpdate)
                direct.CanUpdateEpics = true;
            
            if (direct.CanUpdateEpics)
                direct.CanUpdateIssues = true;
            
            if (direct.CanDelete)
                direct.CanDeleteEpics = true;
            
            if (direct.CanDeleteEpics)
                direct.CanDeleteIssues = true;
        }
    }
}

public record UserPermissions
{
    public GlobalAccessLevels Global { get; set; } = new();
    public Dictionary<string, DirectSpaceAccessLevel> Direct { get; set; } = new();
    public AdminAccessLevel Admin { get; set; }
}

public record GlobalAccessLevels
{
    public bool CanRead { get; set; }
    public bool CanManageRetros { get; set; }
    public bool CanCreateSpaces { get; set; }
    public bool CanUpdateSpaces { get; set; }
    public bool CanDeleteSpaces { get; set; }
    public bool CanCreateEpics { get; set; }
    public bool CanUpdateEpics { get; set; }
    public bool CanDeleteEpics { get; set; }
    public bool CanCreateIssues { get; set; }
    public bool CanUpdateIssues { get; set; }
    public bool CanDeleteIssues { get; set; }
}

public record DirectSpaceAccessLevel
{
    public bool CanRead { get; set; }
    public bool CanUpdate { get; set; }
    public bool CanDelete { get; set; }
    public bool CanManageRetros { get; set; }
    public bool CanCreateEpics { get; set; }
    public bool CanUpdateEpics { get; set; }
    public bool CanDeleteEpics { get; set; }
    public bool CanCreateIssues { get; set; }
    public bool CanUpdateIssues { get; set; }
    public bool CanDeleteIssues { get; set; }
}

public record PermittableSpace(string Key, string Name, string Color);

public record CreateOrganizationResponse
{
    public long Id { get; set; }
    public required string Slug { get; set; }
    public required string SlugPostfix { get; set; }
}

public record UserOrganizationPreferencesResponse
{
    public long? SelectedSpaceId { get; init; }
}

public record UpdateAttributeListValueRequest
{
    public long? Id { get; set; }
    public required string Name { get; set; }
}
