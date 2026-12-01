using Laraue.Apps.Boards.DataAccess;
using LinqToDB.EntityFrameworkCore;

namespace Laraue.Apps.Boards.Services.Backlog;

/// <summary>
/// The status of a space's backlog (BRD-395). The backlog is the space's default epic with a single technical status
/// that is never picked by name: putting an issue into the backlog means putting it into that status. Shared by the
/// hosts that create or move issues into the backlog (WebApiHost, McpHost, TelegramHost). A plain read with <b>no
/// permission checks</b>: the caller checks access to the status's epic afterwards.
/// </summary>
public interface IBacklogStatusReader
{
    /// <summary>
    /// The backlog status of the space with <paramref name="spaceKey"/> in the organization, null when there's no such
    /// active space.
    /// </summary>
    Task<long?> GetStatusIdBySpaceKey(long organizationId, string spaceKey, CancellationToken cancellationToken);

    /// <summary>
    /// The status of the backlog epic <paramref name="epicId"/>, null when the epic isn't an active backlog.
    /// </summary>
    Task<long?> GetStatusIdByEpicId(long epicId, CancellationToken cancellationToken);
}

/// <remarks>Deleting a space or an epic soft-deletes its statuses too, so an active status is enough.</remarks>
public class BacklogStatusReader(DatabaseContext context) : IBacklogStatusReader
{
    public Task<long?> GetStatusIdBySpaceKey(long organizationId, string spaceKey, CancellationToken cancellationToken)
    {
        return context.ActiveStatuses()
            .Where(x => x.Epic!.IsDefault)
            .Where(x => x.Epic!.Space!.OrganizationId == organizationId)
            .Where(x => x.Epic!.Space!.Key == spaceKey)
            .OrderBy(x => x.Id)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);
    }

    public Task<long?> GetStatusIdByEpicId(long epicId, CancellationToken cancellationToken)
    {
        return context.ActiveStatuses()
            .Where(x => x.EpicId == epicId)
            .Where(x => x.Epic!.IsDefault)
            .OrderBy(x => x.Id)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);
    }
}
