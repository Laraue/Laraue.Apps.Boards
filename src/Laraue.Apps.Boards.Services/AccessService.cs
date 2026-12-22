using System.Linq.Expressions;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using LinqToDB.EntityFrameworkCore;

namespace Laraue.Apps.Boards.Services;

public interface IAccessService
{
    /// <summary>
    /// Returns organizations the user is a member of.
    /// </summary>
    Task<T> GetOrganizations<T>(
        Guid userId,
        Func<IQueryable<OrganizationUser>, Task<T>> map);

    /// <summary>
    /// Returns members of the requested organization.
    /// </summary>
    Task<T> GetOrganizationMembers<T>(
        long organizationId,
        Func<IQueryable<OrganizationUser>, Task<T>> map);

    /// <summary>
    /// Returns whether the user has the requested organization-level admin access.
    /// </summary>
    Task<bool> HasAccess(
        OrganizationAuthData authData,
        AdminAccessLevel accessLevel,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns whether the user is the owner of the organization. Ownership is not an entity
    /// permission - it is a single user per organization, transferable - so it is checked on its own.
    /// </summary>
    Task<bool> IsOrganizationOwner(
        OrganizationAuthData authData,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns whether the user can create spaces in the requested organization.
    /// </summary>
    Task<bool> CanCreateSpaces(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns spaces available to read for the user. Pass <paramref name="includeDeleted"/> as
    /// <c>true</c> only for audit/history features that must keep resolving a space's readability
    /// after it was soft-deleted - every other caller should pass <c>false</c> to exclude
    /// soft-deleted spaces.
    /// </summary>
    Task<T> GetAvailableSpaces<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        bool includeDeleted,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Returns organization users that can read any of the requested spaces — via either
    /// org-wide <c>CanRead</c> or a direct per-space grant. Organization scope is derived from
    /// the spaces themselves rather than taking an <see cref="OrganizationAuthData"/>, so this
    /// also works for callers (e.g. the Telegram inline search) whose space set spans more than
    /// one organization.
    /// </summary>
    Task<T> GetVisibleUsers<T>(
        long[] spaceIds,
        Func<IQueryable<OrganizationUser>, Task<T>> map);

    /// <summary>
    /// Get all spaces where user can create epics.
    /// </summary>
    Task<T> GetSpacesWithAllowedEpicCreation<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Get all spaces where user can edit issues.
    /// </summary>
    Task<T> GetSpacesWithAllowedIssuesUpdate<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken);

    /// <summary>
    /// Get all spaces where user can delete issues.
    /// </summary>
    Task<T> GetSpacesWithAllowedIssuesDelete<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken);

    /// <summary>
    /// Get all spaces where user can create issues.
    /// </summary>
    Task<T> GetSpacesWithAllowedIssueCreation<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken);

    /// <summary>
    /// Return access level of the requested space. Pass <paramref name="includeDeleted"/> as
    /// <c>true</c> only for audit/history features that must keep resolving access after the
    /// space was soft-deleted - every other caller should pass <c>false</c>.
    /// </summary>
    Task<AccessLevels?> GetAccessLevelsBySpaceId(
        OrganizationAuthData authData,
        long spaceId,
        bool includeDeleted,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Returns true when user can create epics in space.
    /// </summary>
    Task<bool> CanCreateEpics(
        OrganizationAuthData authData,
        long spaceId,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Returns epics available to read for the user.
    /// </summary>
    Task<T> GetAvailableEpics<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Epic>, Task<T>> map,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Returns issues access level in the specified epic. Pass <paramref name="includeDeleted"/>
    /// as <c>true</c> only for audit/history features that must keep resolving access after the
    /// epic - or its space - was soft-deleted; every other caller should pass <c>false</c>.
    /// </summary>
    Task<AccessLevels?> GetAccessLevelsByEpicId(
        OrganizationAuthData authData,
        long epicId,
        bool includeDeleted,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// Returns issues available to read for the user.
    /// </summary>
    Task<T> GetAvailableIssues<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Issue>, Task<T>> map,
        CancellationToken cancellationToken);
    
    /// <summary>
    /// The issue behind <paramref name="issueKey"/> (e.g. BRD-42) in the caller's organization, with the caller's
    /// access to it - for callers that get an issue by its key. Null only when the organization has no such
    /// issue; an issue the caller can't read still comes back, with <c>CanRead</c> false, so the caller can
    /// answer 404 for both (see "Choosing 404 vs 403" in AGENTS.md). <paramref name="includeDeleted"/> as in
    /// <see cref="GetAccessLevelsByIssueId"/>.
    /// </summary>
    Task<IssueAccess?> GetIssueAccessByKey(
        OrganizationAuthData authData,
        IssueKey issueKey,
        bool includeDeleted,
        CancellationToken cancellationToken);

    /// <summary>
    /// Return access level for the requested issue. Pass <paramref name="includeDeleted"/> as
    /// <c>true</c> only for audit/history features that must keep resolving access after the
    /// issue - or its space - was soft-deleted; every other caller should pass <c>false</c>.
    /// </summary>
    Task<AccessLevels?> GetAccessLevelsByIssueId(
        OrganizationAuthData authData,
        long issueId,
        bool includeDeleted,
        CancellationToken cancellationToken);

    /// <summary>
    /// Return access level for the issue behind a comment. Pass <paramref name="includeDeleted"/>
    /// as <c>true</c> only for audit/history features that must keep resolving access after the
    /// comment - or its issue/space - was soft-deleted; every other caller should pass
    /// <c>false</c>. Returns null if the comment (or its issue) doesn't exist.
    /// </summary>
    Task<AccessLevels?> GetAccessLevelsByCommentId(
        OrganizationAuthData authData,
        long commentId,
        bool includeDeleted,
        CancellationToken cancellationToken);

    Task<bool> CanMoveToStatus(
        OrganizationAuthData authData,
        long statusId,
        CancellationToken cancellationToken);
    
    Task<bool> CanModifyStatus(
        OrganizationAuthData authData,
        long statusId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns whether the user can manage retros in the requested organization — either via an
    /// org-wide grant, or a direct grant on at least one space (retros aren't owned by a single
    /// space, so a space-level grant on any space is enough).
    /// </summary>
    Task<bool> CanManageRetros(
        OrganizationAuthData authData,
        CancellationToken cancellationToken);
}

public class AccessService(DatabaseContext context) : IAccessService
{
    public Task<T> GetOrganizations<T>(Guid userId, Func<IQueryable<OrganizationUser>, Task<T>> map)
    {
        var query = context.ActiveOrganizationUsers()
            .Where(x => x.UserId == userId)
            .Where(x => x.Organization!.DeletedAt == null);

        return map(query);
    }

    public Task<T> GetOrganizationMembers<T>(long organizationId, Func<IQueryable<OrganizationUser>, Task<T>> map)
    {
        var query = context.ActiveOrganizationUsers()
            .Where(x => x.OrganizationId == organizationId);

        return map(query);
    }

    public Task<bool> HasAccess(OrganizationAuthData authData, AdminAccessLevel accessLevel, CancellationToken cancellationToken)
    {
        return GetOrganizations(authData.UserId, organizationUsers =>
        {
            return organizationUsers
                .Where(ou => ou.OrganizationId == authData.OrganizationId)
                .AnyAsyncEF(ou => ou.AdminAccessLevel.HasFlag(accessLevel), cancellationToken);
        });
    }

    public Task<bool> IsOrganizationOwner(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        return context.ActiveOrganizations()
            .AnyAsyncEF(
                o => o.Id == authData.OrganizationId && o.OwnerId == authData.UserId,
                cancellationToken);
    }

    public Task<bool> CanCreateSpaces(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        return GetOrganizations(userId, organizationUsers =>
        {
            return organizationUsers
                .Where(ou => ou.OrganizationId == organizationId)
                .AnyAsyncEF(ou => ou.CanCreateSpaces, cancellationToken);
        });
    }

    public async Task<T> GetAvailableSpaces<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var canGloballyRead = await GetUserData(authData, x => x.CanRead, cancellationToken);
        if (canGloballyRead)
            return await map(GetAllSpacesQuery(authData, includeDeleted));

        var query = GetDirectSpacePermissions(authData)
            .Where(sos => sos.CanRead)
            .Select(sos => sos.Space!);

        if (!includeDeleted)
            query = query.Where(s => s.DeletedAt == null);

        return await map(query);
    }

    public async Task<T> GetVisibleUsers<T>(
        long[] spaceIds,
        Func<IQueryable<OrganizationUser>, Task<T>> map)
    {
        var orgIds = context.Spaces
            .Where(s => spaceIds.Contains(s.Id))
            .Select(s => s.OrganizationId)
            .Distinct();

        var organizationUsersWithOrganizationLevelRead = context.ActiveOrganizationUsers()
            .Where(ou => orgIds.Contains(ou.OrganizationId))
            .Where(ou => ou.CanRead)
            .Select(ou => ou.Id);

        var organizationUsersWithDirectSpaceRead = context.DirectSpacePermissions
            .Where(sos => spaceIds.Contains(sos.SpaceId))
            .Where(sos => sos.CanRead)
            .Select(sos => sos.OrganizationUserId);

        var visibleUserIds = organizationUsersWithOrganizationLevelRead
            .Union(organizationUsersWithDirectSpaceRead);

        var query = context.ActiveOrganizationUsers()
            .Where(ou => visibleUserIds.Contains(ou.Id));

        return await map(query);
    }

    public Task<T> GetSpacesWithAllowedEpicCreation<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetSpacesWithPermissionCondition(
            authData,
            x => x.CanCreateEpics,
            x => x.CanCreateEpics,
            map,
            cancellationToken);
    }

    public Task<T> GetSpacesWithAllowedIssuesUpdate<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetSpacesWithPermissionCondition(
            authData,
            x => x.CanUpdateIssues,
            x => x.CanUpdateIssues,
            map,
            cancellationToken);
    }

    public Task<T> GetSpacesWithAllowedIssuesDelete<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetSpacesWithPermissionCondition(
            authData,
            x => x.CanDeleteIssues,
            x => x.CanDeleteIssues,
            map,
            cancellationToken);
    }

    public Task<T> GetSpacesWithAllowedIssueCreation<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetSpacesWithPermissionCondition(
            authData,
            x => x.CanCreateIssues,
            x => x.CanCreateIssues,
            map,
            cancellationToken);
    }

    private async Task<T> GetSpacesWithPermissionCondition<T>(
        OrganizationAuthData authData,
        Expression<Func<OrganizationUser, bool>> whenAllowedOnOrganizationLevel,
        Expression<Func<DirectSpacePermission, bool>> whenAllowedOnSpaceLevel,
        Func<IQueryable<Space>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        var canGloballyCreateEpics = await GetUserData(authData, whenAllowedOnOrganizationLevel, cancellationToken);
        if (canGloballyCreateEpics)
            return await map(GetAllSpacesQuery(authData, includeDeleted: false));

        var query = GetDirectSpacePermissions(authData)
            .Where(whenAllowedOnSpaceLevel)
            .Select(sos => sos.Space!)
            .Where(s => s.DeletedAt == null);

        return await map(query);
    }

    public async Task<AccessLevels?> GetAccessLevelsBySpaceId(
        OrganizationAuthData authData,
        long spaceId,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var spaceExists = await GetAvailableSpaces(
            authData,
            q => q
                .Where(s => s.Id == spaceId)
                .AnyAsyncEF(cancellationToken),
            includeDeleted,
            cancellationToken);
        
        if (!spaceExists)
            return null;
        
        var globalAccessLevels = await GetUserGlobalAccessLevels(authData, cancellationToken);
        var spaceAccessLevels = await GetUserSpaceAccessLevels(authData, spaceId, cancellationToken);

        return globalAccessLevels.Merge(spaceAccessLevels);
    }

    public Task<bool> CanCreateEpics(
        OrganizationAuthData authData,
        long spaceId,
        CancellationToken cancellationToken)
    {
        return GetSpacesWithAllowedEpicCreation(
            authData,
            x => x
                .Where(s => s.Id == spaceId)
                .AnyAsyncEF(cancellationToken),
            cancellationToken);
    }

    public Task<T> GetAvailableEpics<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Epic>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetAvailableSpaces(
            authData,
            query =>
            {
                var epicsQuery = query
                    .SelectMany(x => x.Epics!)
                    .Where(e => e.DeletedAt == null);
                return map(epicsQuery);
            },
            includeDeleted: false,
            cancellationToken: cancellationToken);
    }

    public async Task<AccessLevels?> GetAccessLevelsByEpicId(
        OrganizationAuthData authData,
        long epicId,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var epicData = await GetEpicData(epicId, includeDeleted, cancellationToken);

        if (epicData is null)
            return null;

        var accessLevels = await GetAccessLevelsBySpaceId(authData, epicData.SpaceId, includeDeleted, cancellationToken);

        if (accessLevels is not null && epicData.IsDefault)
            accessLevels.CanDeleteEpic = false;

        return accessLevels;
    }

    private Task<EpicData?> GetEpicData(long epicId, bool includeDeleted, CancellationToken cancellationToken)
    {
        var epicsQuery = includeDeleted ? context.Epics : context.ActiveEpics();

        return epicsQuery
            .Where(e => e.Id == epicId)
            .Select(x => new EpicData(x.SpaceId, x.IsDefault))
            .FirstOrDefaultAsyncEF(cancellationToken);
    }

    private record EpicData(long SpaceId, bool IsDefault);

    public Task<T> GetAvailableIssues<T>(
        OrganizationAuthData authData,
        Func<IQueryable<Issue>, Task<T>> map,
        CancellationToken cancellationToken)
    {
        return GetAvailableEpics(
            authData,
            epics => map(epics
                .SelectMany(e => e.Statuses!
                    .Where(s => s.DeletedAt == null)
                    .SelectMany(i => i.Issues!))
                .Where(i => i.DeletedAt == null)),
            cancellationToken);
    }

    public async Task<IssueAccess?> GetIssueAccessByKey(
        OrganizationAuthData authData,
        IssueKey issueKey,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var issueId = await context.IssueNumbers
            .Where(x => x.Number == issueKey.Number)
            .Where(x => x.Space!.Key == issueKey.SpaceKey)
            .Where(x => x.Space!.OrganizationId == authData.OrganizationId)
            .Where(x => includeDeleted || x.Issue!.DeletedAt == null)
            .Select(x => (long?)x.IssueId)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (issueId is null)
            return null;

        var accessLevels = await GetAccessLevelsByIssueId(authData, issueId.Value, includeDeleted, cancellationToken);

        return accessLevels is null ? null : new IssueAccess(issueId.Value, accessLevels);
    }

    public async Task<AccessLevels?> GetAccessLevelsByIssueId(
        OrganizationAuthData authData,
        long issueId,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var issuesQuery = includeDeleted ? context.Issues : context.ActiveIssues();

        var epicData = await issuesQuery
            .Where(i => i.Id == issueId)
            .Select(x => new { x.Status!.Epic!.SpaceId })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (epicData == null)
            return null;

        return await GetAccessLevelsBySpaceId(
            authData,
            epicData.SpaceId,
            includeDeleted,
            cancellationToken);
    }

    public async Task<AccessLevels?> GetAccessLevelsByCommentId(
        OrganizationAuthData authData,
        long commentId,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var commentsQuery = includeDeleted ? context.IssueComments : context.ActiveIssueComments();

        var commentData = await commentsQuery
            .Where(c => c.Id == commentId)
            .Select(x => new { x.IssueId })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (commentData == null)
            return null;

        return await GetAccessLevelsByIssueId(
            authData,
            commentData.IssueId,
            includeDeleted,
            cancellationToken);
    }

    public async Task<bool> CanMoveToStatus(OrganizationAuthData authData, long statusId, CancellationToken cancellationToken)
    {
        var epicId = await GetEpicId(statusId, cancellationToken);
        if (epicId is null)
            return false;

        var accessLevels = await GetAccessLevelsByEpicId(authData, epicId.Value, includeDeleted: false, cancellationToken: cancellationToken);
        return accessLevels?.CanCreateIssue ?? false;
    }

    public async Task<bool> CanModifyStatus(OrganizationAuthData authData, long statusId, CancellationToken cancellationToken)
    {
        var epicId = await GetEpicId(statusId, cancellationToken);
        if (epicId is null)
            return false;

        var accessLevels = await GetAccessLevelsByEpicId(authData, epicId.Value, includeDeleted: false, cancellationToken: cancellationToken);
        return accessLevels?.CanUpdateEpic ?? false;
    }
    
    public async Task<bool> CanManageRetros(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        var canGlobally = await GetUserData(authData, x => x.CanManageRetros, cancellationToken);
        if (canGlobally)
            return true;

        return await GetDirectSpacePermissions(authData)
            .AnyAsyncEF(sos => sos.CanManageRetros, cancellationToken);
    }

    private async Task<long?> GetEpicId(long statusId, CancellationToken cancellationToken)
    {
        var result = await context.ActiveStatuses()
            .Where(s => s.Id == statusId)
            .Select(s => new { s.EpicId })
            .FirstOrDefaultAsyncEF(cancellationToken);

        return result?.EpicId;
    }

    /// <summary>
    /// Reads the user's organization-level membership data. Returns default when the user isn't an active member of the
    /// organization (never joined, or left) - e.g. a Telegram user writing in a chat linked to someone else's
    /// organization - which callers treat as no organization-level access.
    /// </summary>
    private Task<T?> GetUserData<T>(
        OrganizationAuthData authData,
        Expression<Func<OrganizationUser, T>> map,
        CancellationToken cancellationToken)
    {
        return context.ActiveOrganizationUsers()
            .Where(o => o.OrganizationId == authData.OrganizationId)
            .Where(o => o.UserId == authData.UserId)
            .Select(map)
            .FirstOrDefaultAsyncEF(cancellationToken);
    }
    
    private async Task<AccessLevels> GetUserGlobalAccessLevels(
        OrganizationAuthData authData,
        CancellationToken cancellationToken)
    {
        var accessLevels = await GetUserData(
            authData,
            user => new AccessLevels
            {
                CanRead = user.CanRead,
                CanCreateSpace = user.CanCreateSpaces,
                CanUpdateSpace = user.CanUpdateSpaces,
                CanDeleteSpace = user.CanDeleteSpaces,
                CanCreateEpic = user.CanCreateEpics,
                CanUpdateEpic = user.CanUpdateEpics,
                CanDeleteEpic = user.CanDeleteEpics,
                CanCreateIssue = user.CanCreateIssues,
                CanUpdateIssue = user.CanUpdateIssues,
                CanDeleteIssue =  user.CanDeleteIssues,
            },
            cancellationToken);

        // A non-member has no organization-level access; zero access is an all-false AccessLevels, never null.
        return accessLevels ?? new AccessLevels();
    }
    
    private Task<AccessLevels?> GetUserSpaceAccessLevels(
        OrganizationAuthData authData,
        long spaceId,
        CancellationToken cancellationToken)
    {
        return GetDirectSpacePermissions(authData)
            .Where(sos => sos.SpaceId == spaceId)
            .Select(sos => new AccessLevels
            {
                CanRead = sos.CanRead,
                CanCreateSpace = false,
                CanUpdateSpace = sos.CanUpdate,
                CanDeleteSpace = sos.CanDelete,
                CanCreateEpic = sos.CanCreateEpics,
                CanUpdateEpic = sos.CanUpdateEpics,
                CanDeleteEpic = sos.CanDeleteEpics,
                CanCreateIssue = sos.CanCreateIssues,
                CanUpdateIssue = sos.CanUpdateIssues,
                CanDeleteIssue =  sos.CanDeleteIssues,
            })
            .FirstOrDefaultAsyncEF(cancellationToken);
    }
    
    private IQueryable<Space> GetAllSpacesQuery(OrganizationAuthData authData, bool includeDeleted)
    {
        var query = context.Spaces
            .Where(s => s.OrganizationId == authData.OrganizationId);

        return includeDeleted ? query : query.Where(s => s.DeletedAt == null);
    }

    private IQueryable<DirectSpacePermission> GetDirectSpacePermissions(OrganizationAuthData authData)
    {
        return context.DirectSpacePermissions
            .Where(sos => sos.OrganizationUser!.OrganizationId == authData.OrganizationId)
            .Where(sos => sos.OrganizationUser!.UserId == authData.UserId);
    }
}

/// <summary>An issue found by its key, and the caller's access to it (<see cref="IAccessService.GetIssueAccessByKey"/>).</summary>
public sealed record IssueAccess(long IssueId, AccessLevels AccessLevels);

public record AccessLevels
{
    public bool CanRead { get; set; }
    public bool CanCreateSpace { get; set; }
    public bool CanUpdateSpace { get; set; }
    public bool CanDeleteSpace { get; set; }
    public bool CanCreateEpic { get; set; }
    public bool CanUpdateEpic { get; set; }
    public bool CanDeleteEpic { get; set; }
    public bool CanCreateIssue { get; set; }
    public bool CanUpdateIssue { get; set; }
    public bool CanDeleteIssue { get; set; }

    public AccessLevels Merge(AccessLevels? other)
    {
        if (other is null)
            return this;
        
        return new AccessLevels
        {
            CanRead = CanRead | other.CanRead,
            CanCreateSpace = CanCreateSpace | other.CanCreateSpace,
            CanUpdateSpace = CanUpdateSpace | other.CanUpdateSpace,
            CanDeleteSpace = CanDeleteSpace | other.CanDeleteSpace,
            CanCreateEpic = CanCreateEpic | other.CanCreateEpic,
            CanUpdateEpic = CanUpdateEpic | other.CanUpdateEpic,
            CanDeleteEpic = CanDeleteEpic | other.CanDeleteEpic,
            CanCreateIssue = CanCreateIssue | other.CanCreateIssue,
            CanUpdateIssue = CanUpdateIssue | other.CanUpdateIssue,
            CanDeleteIssue = CanDeleteIssue | other.CanDeleteIssue,
        };
    }
}