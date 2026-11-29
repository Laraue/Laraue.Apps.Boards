using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.Exceptions.Web;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// Rejects (400) a page that is too large or out of range before the action runs (BRD-350), so one request can't
/// read a whole table: <see cref="IPaginatedRequest"/>/<see cref="IPaginationData"/> pages and
/// <see cref="BatchRequest"/> batches. <see cref="PaginationData"/> comes from Laraue.Core, so it can't carry
/// <c>[Range]</c> attributes itself. The MCP tools clamp their own page sizes.
/// </summary>
public class PaginationLimitsFilter : IActionFilter
{
    /// <summary>
    /// The largest page of <see cref="IPaginationData.PerPage"/> - the frontend asks for at most 100.
    /// </summary>
    public const int MaxPerPage = 100;

    /// <summary>
    /// The largest <see cref="BatchRequest.Take"/>. Higher than <see cref="MaxPerPage"/>: a board column is refreshed
    /// with as many issues as it has loaded so far.
    /// </summary>
    public const int MaxTake = 1000;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        foreach (var argument in context.ActionArguments.Values)
        {
            switch (argument)
            {
                case IPaginatedRequest request:
                    Validate(request.Pagination, "pagination.");
                    break;
                case IPaginationData pagination:
                    Validate(pagination, string.Empty);
                    break;
                case BatchRequest batch:
                    Validate(batch);
                    break;
            }
        }
    }

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    private static void Validate(IPaginationData? pagination, string prefix)
    {
        if (pagination is null)
            return;

        if (pagination.PerPage is < 1 or > MaxPerPage)
            throw new BadRequestException(
                $"{prefix}perPage",
                string.Format(ErrorMessages.ValueOutOfRange, 1, MaxPerPage));

        // Skip is Page * PerPage - it must not overflow.
        if (pagination.Page < 0 || (long)pagination.Page * pagination.PerPage > int.MaxValue)
            throw new BadRequestException(
                $"{prefix}page",
                string.Format(ErrorMessages.ValueOutOfRange, 0, int.MaxValue / pagination.PerPage));
    }

    private static void Validate(BatchRequest batch)
    {
        if (batch.Take is < 1 or > MaxTake)
            throw new BadRequestException("take", string.Format(ErrorMessages.ValueOutOfRange, 1, MaxTake));

        if (batch.Skip < 0)
            throw new BadRequestException("skip", string.Format(ErrorMessages.ValueOutOfRange, 0, int.MaxValue));
    }
}
