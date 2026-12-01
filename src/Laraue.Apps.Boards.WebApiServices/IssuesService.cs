using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Extensions;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Boards.Services.Attributes;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Boards.Services.History;
using Laraue.Apps.Boards.Services.Links;
using Laraue.Apps.Boards.Services.Sources;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.AttributeRequests;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.Sorting;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DataAccess.Extensions;
using Laraue.Core.DataAccess.Linq2DB.Extensions;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Attribute = Laraue.Apps.Boards.DataAccess.Models.Attribute;

namespace Laraue.Apps.Boards.WebApiServices;

public interface IIssuesService
{
    Task<BatchResult<IssueListDto>> GetIssues(
        GetIssuesRequest request,
        CancellationToken cancellationToken);
    
    Task<ColumnIssues[]> GetBoard(
        GetBoardRequest request,
        CancellationToken cancellationToken);
    
    Task<EpicSummary[]> GetBoardSummary(
        GetBoardSummaryRequest request,
        CancellationToken cancellationToken);
    
    Task Delete(
        DeleteIssueRequest request,
        CancellationToken ct);
    
    Task<string> Create(
        CreateIssueRequest request,
        CancellationToken ct);

    /// <summary>
    /// Creates an issue in the backlog of the request's space, in its single status (BRD-395).
    /// </summary>
    Task<string> CreateInBacklog(
        CreateBacklogIssueRequest request,
        CancellationToken ct);
    
    Task Update(
        UpdateIssueRequest request,
        CancellationToken ct);
    
    Task<ShortPaginatedResult<SearchIssueDto>> Search(
        SearchRequest request,
        CancellationToken ct);
    
    Task<IssueDetailDto> GetIssue(
        GetIssueRequest request,
        CancellationToken cancellationToken);
    
    Task<long> AddIssueComment(
        AddCommentRequest request,
        CancellationToken cancellationToken);
    
    Task UpdateIssueComment(
        UpdateCommentRequest request,
        CancellationToken cancellationToken);
    
    Task DeleteIssueComment(
        DeleteCommentRequest request,
        CancellationToken cancellationToken);
    
    Task ChangesIssuesOrder(
        ChangesIssuesOrderRequest request,
        CancellationToken ct);

    Task<Dictionary<string, string>> UpdateIssuesStatus(
        UpdateIssuesStatusRequest request,
        CancellationToken ct);

    /// <summary>
    /// Moves issues to the backlog of the request's space, in its single status (BRD-395).
    /// </summary>
    Task<Dictionary<string, string>> MoveToBacklog(
        MoveIssuesToBacklogRequest request,
        CancellationToken ct);

    Task<ShortPaginatedResult<CommentDto>> GetIssueComments(
        GetIssueCommentsRequest request,
        CancellationToken ct);

    Task<SummarizedContentDto> SummarizeContent(
        SummarizeIssueContentRequest request,
        CancellationToken cancellationToken);
}

public class IssuesService(
    DatabaseContext context,
    ICoreIssuesService issuesService,
    ICoreIssueAttributesService coreIssueAttributesService,
    IAccessService accessService,
    IDateTimeProvider dateTimeProvider,
    IStorageFilesService storageFilesService,
    IStorageReferenceOutbox storageReferenceOutbox,
    ICoreSpacesService coreSpacesService,
    IAiContentSummarizer aiContentSummarizer,
    IBillingTokenClient billingTokenClient,
    ITokenEstimate tokenEstimate,
    IUsageLimitService usageLimitService,
    IMemberProfileReader memberProfileReader,
    IIssueLinksReader issueLinksReader,
    IIssueSourceReader issueSourceReader,
    IOrganizationHistoryReader organizationHistoryReader,
    IAgentRunsService agentRunsService,
    IAttributeSettingsReader attributeSettingsReader,
    IBacklogStatusReader backlogStatusReader,
    ILogger<IssuesService> logger)
    : IIssuesService
{
    public async Task<BatchResult<IssueListDto>> GetIssues(
        GetIssuesRequest request,
        CancellationToken cancellationToken)
    {
        var statusData = await context.ActiveStatuses()
            .Where(x => x.Id == request.StatusId)
            .Select(x => new { x.EpicId })
            .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Status", request.StatusId), cancellationToken);
        
        await accessService.GetAvailableEpics(
            request.AuthData,
            q => q
                .Where(x => x.Id == statusData.EpicId)
                .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Status", request.StatusId), cancellationToken),
            cancellationToken);

        var query = context.ActiveIssues()
            .Where(i => i.StatusId == request.StatusId);

        if (request.AssigneeIds.Length > 0)
            query = query.Where(x => request.AssigneeIds.Contains(x.AssigneeId));

        query = await ApplyFilters(query, request, cancellationToken);
        query = await ApplySorting(query, request, cancellationToken);
            
        if (!string.IsNullOrEmpty(request.SearchString))
        {
            query = ApplySearch(query, request.SearchString);
        }

        var temporaryResult = ProjectToTemporaryDto(query);
        var result = await ToBatchResult(temporaryResult, request, cancellationToken);
        await memberProfileReader.EnrichUsers(
            request.AuthData.OrganizationId,
            result.Data
                .Select(x => x.Assignee),
            cancellationToken);

        var projected = result.Data
            .Select(Map)
            .ToArray();
        
        await EnrichAttributes(projected, cancellationToken);
        await EnrichAgentRuns(projected, cancellationToken);
        await EnrichBlocked(request.AuthData, projected, cancellationToken);

        return new BatchResult<IssueListDto>
        {
            HasNext = result.HasNext,
            Data = projected,
            Offset = result.Offset,
        };
    }

    private static async Task<BatchResult<T>> ToBatchResult<T>(
        IQueryable<T> queryable,
        BatchRequest request,
        CancellationToken cancellationToken)
    {
        var requested = await queryable
            .Skip(request.Skip)
            .Take(request.Take + 1)
            .ToListAsyncLinqToDB(cancellationToken);
        
        var hasNext = request.Take < requested.Count;
        var result = requested.Take(request.Take).ToArray();
        
        return new BatchResult<T>
        {
            HasNext = hasNext,
            Data = result,
            Offset = request.Skip + result.Length
        };
    }

    public async Task<ColumnIssues[]> GetBoard(
        GetBoardRequest request,
        CancellationToken cancellationToken)
    {
        await accessService.GetAvailableEpics(
            request.AuthData,
            q => q
                .Where(x => x.Id == request.EpicId)
                .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Epic", request.EpicId), cancellationToken),
            cancellationToken);
        
        var statusIds = await context.ActiveStatuses()
            .Where(x => x.EpicId == request.EpicId)
            .Select(x => x.Id)
            .ToListAsyncEF(cancellationToken);

        var statusResults = new List<(long StatusId, FullPaginatedResult<IssueListDtoData> Result)>();
        
        var commonQuery = context.ActiveIssues();
        if (request.AssigneeIds.Length > 0)
            commonQuery = commonQuery.Where(x => request.AssigneeIds.Contains(x.AssigneeId));

        commonQuery = await ApplyFilters(commonQuery, request, cancellationToken);
        commonQuery = await ApplySorting(commonQuery, request, cancellationToken);
        
        foreach (var statusId in statusIds)
        {
            var query = commonQuery
                .Where(x => x.StatusId == statusId);
            
            if (!string.IsNullOrEmpty(request.SearchString))
                query = ApplySearch(query, request.SearchString);
            
            var statusResult = await ProjectToTemporaryDto(query)
                .FullPaginateLinq2DbAsync(
                    new PaginationData
                    {
                        Page = 0,
                        PerPage = request.Take,
                    },
                    cancellationToken);

            statusResults.Add((statusId, statusResult));
        }

        await memberProfileReader.EnrichUsers(
            request.AuthData.OrganizationId,
            statusResults
                .SelectMany(x => x.Result.Data)
                .Select(x => x.Assignee),
            cancellationToken);

        var result = statusResults
            .Select(x => new ColumnIssues
            {
                StatusId = x.StatusId,
                Items = new InitialBatchResult<IssueListDto>
                {
                    Data = x.Result.Data.Select(Map).ToArray(),
                    HasNext = x.Result.HasNextPage,
                    Offset = x.Result.Data.Count,
                    TotalCount = x.Result.Total,
                },
            })
            .ToList();

        var allData = result
            .SelectMany(x => x.Items.Data)
            .ToList();
        
        await EnrichAttributes(allData, cancellationToken);
        await EnrichAgentRuns(allData, cancellationToken);
        await EnrichBlocked(request.AuthData, allData, cancellationToken);

        return result.ToArray();
    }

    public async Task<EpicSummary[]> GetBoardSummary(
        GetBoardSummaryRequest request,
        CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(
            request.AuthData.OrganizationId,
            request.SpaceKey,
            cancellationToken);

        var epics = await accessService.GetAvailableEpics(
            request.AuthData,
            epics => epics
                .Where(x => x.SpaceId == spaceId)
                .Select(x => new
                {
                    x.Id,
                    x.Color,
                    x.Name,
                    x.IsDefault,
                    x.TouchedAt,
                    x.CreatedAt,
                })
                .ToArrayAsyncEF(cancellationToken),
            cancellationToken);

        var epicById = epics.ToDictionary(x => x.Id);
        
        var statusByCategoryId = (await context.ActiveStatuses()
            .Where(x => epicById.Keys.Contains(x.EpicId))
            .Select(x => new
            {
                x.Id,
                x.Color,
                x.Name,
                x.SortOrder,
                x.Category,
                MessageCategoryId = x.EpicId,
            })
            .ToArrayAsyncEF(cancellationToken))
         .ToLookup(x => x.MessageCategoryId);
        
        var counts = (await context.ActiveIssues()
            .Where(x =>  epics.Select(e => e.Id).Contains(x.Status!.EpicId))
            .Select(x => x)
            .GroupBy(x => x.StatusId)
            .Select(x => new
            {
                Id = x.Key,
                Count = x.Count(),
            })
            .ToArrayAsyncEF(cancellationToken))
            .ToDictionary(x => x.Id, x => x.Count);

        var result = epicById
            .Select(category => new EpicSummary
            {
                Id = category.Key,
                Color = category.Value.Color,
                Name = category.Value.Name,
                TouchedAt = category.Value.TouchedAt,
                CreatedAt = category.Value.CreatedAt,
                IsDefault = category.Value.IsDefault,
                Columns = statusByCategoryId[category.Key]
                    .OrderBy(s => s.SortOrder)
                    .Select(s => new ColumnSummary
                    {
                        Id = s.Id,
                        Color = s.Color,
                        Name = s.Name,
                        Category = s.Category,
                        Count = counts.GetValueOrDefault(s.Id, 0),
                    })
                    .ToArray()
            })
            .ToArray();

        return result;
    }

    public async Task Delete(DeleteIssueRequest request, CancellationToken ct)
    {
        var issueId = await GetIssueIdByIssueKey(request.AuthData.OrganizationId, request.IssueKey, ct);
        
        await accessService.GetAccessLevelsByIssueId(request.AuthData, issueId, includeDeleted: false, cancellationToken: ct)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Issue", request.IssueKey))
            .EnsureOrThrowForbidden(a => a.CanDeleteIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", request.IssueKey, "delete"));

        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        await issuesService.Delete(issueId, request.AuthData.UserId, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<string> Create(CreateIssueRequest request, CancellationToken ct)
    {
        var validationData = await context.ActiveStatuses()
            .Where(s => s.Id == request.StatusId)
            .Select(x => new { x.EpicId })
            .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Status", request.StatusId), ct);
        
        await accessService.GetAccessLevelsByEpicId(request.AuthData, validationData.EpicId, includeDeleted: false, cancellationToken: ct)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Status", request.StatusId))
            .EnsureOrThrowNotFound(a => a.CanCreateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Status", request.StatusId, "issue creation"));

        return await CreateInStatus(request.StatusId, request, ct);
    }

    public async Task<string> CreateInBacklog(CreateBacklogIssueRequest request, CancellationToken ct)
    {
        var statusId = await GetBacklogStatusId(request.AuthData, request.SpaceKey, ct);

        return await CreateInStatus(statusId, request, ct);
    }

    /// <summary>
    /// The backlog status of the space, when the user can create issues there - creating and moving issues into a
    /// status take the same permission (<see cref="IAccessService.CanMoveToStatus"/>).
    /// </summary>
    private async Task<long> GetBacklogStatusId(OrganizationAuthData authData, string spaceKey, CancellationToken ct)
    {
        var statusId = await backlogStatusReader.GetStatusIdBySpaceKey(authData.OrganizationId, spaceKey, ct);
        if (statusId is null || !await accessService.CanMoveToStatus(authData, statusId.Value, ct))
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Space", spaceKey));

        return statusId.Value;
    }

    /// <summary>
    /// Creates the issue in a status the caller has already checked access to.
    /// </summary>
    private async Task<string> CreateInStatus(long statusId, IssueCreateFields request, CancellationToken ct)
    {
        try
        {
            await usageLimitService.EnsureCanCreateIssueAsync(request.AuthData.OrganizationId, request.AuthData.UserId, ct);
        }
        catch (IssueLimitExceededException)
        {
            throw new PaymentRequiredException(ErrorMessages.IssueLimitExceeded);
        }

        var hasTitle = !string.IsNullOrWhiteSpace(request.Title);
        var title = hasTitle
            ? request.Title!
            : await GenerateTitle(request.AuthData, request.Content, ct);

        var files = await ReadFiles(request.Files, nameof(request.Files), ct);

        await EnsureUserBelongsToOrganization(request.AuthData, request.AssigneeId, ct);

        var attributeUpdateRequests = await coreIssueAttributesService.BuildSetRequests(
            request.AuthData.OrganizationId,
            request.AttributeValues,
            ct);

        var uploadedFiles = await UploadFiles(request.AuthData.OrganizationId, files, ct);
        
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        
        var issueCreate = new IssueCreateRequest(statusId, dateTimeProvider.UtcNow, title, isTitleSetExplicitly: hasTitle)
            .SetContent(request.Content)
            .SetAssignee(request.AssigneeId)
            .SetAttributes(attributeUpdateRequests)
            .LinkNewAttachments(uploadedFiles);

        var id = await issuesService.Create(request.AuthData.UserId, issueCreate, ct);

        await storageReferenceOutbox.QueueConfirm(uploadedFiles, ct);
        await transaction.CommitAsync(ct);

        var issueKey = await context.ActiveIssues()
            .Where(x => x.Id == id)
            .Select(x => new IssueKey(x.IssueNumber!.Space!.Key, x.IssueNumber.Number))
            .FirstAsyncEF(ct);
        
        return issueKey.ToString();
    }

    public async Task Update(UpdateIssueRequest request, CancellationToken ct)
    {
        var issueId = await GetIssueIdByIssueKey(
            request.AuthData.OrganizationId,
            request.IssueKey.GetValueOrDefault(),
            ct);
        
        await accessService.GetAccessLevelsByIssueId(request.AuthData, issueId, includeDeleted: false, cancellationToken: ct)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Issue", request.IssueKey))
            .EnsureOrThrowForbidden(a => a.CanUpdateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", request.IssueKey, "update"));

        var files = await ReadFiles(request.AddFiles, nameof(request.AddFiles), ct);

        // A missing title is generated from the content, like on create - an edit that cleared the title too.
        // Done before anything is uploaded or saved, so a failed generation leaves nothing behind.
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? await GenerateTitle(request.AuthData, request.Content, ct)
            : request.Title;
        
        await EnsureUserBelongsToOrganization(request.AuthData, request.AssigneeId, ct);
        
        var attributeUpdateRequests = await coreIssueAttributesService.BuildSetRequests(
            request.AuthData.OrganizationId,
            request.AttributeValues,
            ct);
        
        var uploadedFiles = await UploadFiles(request.AuthData.OrganizationId, files, ct);
        
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        
        var issueUpdate = new IssueUpdateRequest()
            .SetContent(request.Content)
            .SetTitle(title)
            .SetAssignee(request.AssigneeId)
            .SetAttributes(attributeUpdateRequests)
            .LinkNewAttachments(uploadedFiles)
            .UnlinkAttachments(request.RemoveAttachmentIds);

        await issuesService.Update(
            issueId,
            request.AuthData.UserId,
            issueUpdate,
            ct);

        await storageReferenceOutbox.QueueConfirm(uploadedFiles, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<SummarizedContentDto> SummarizeContent(SummarizeIssueContentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await SummarizeAndBill(
                request.AuthData, request.Content, request.GenerateTitle, cancellationToken);

            return new SummarizedContentDto { Title = result.Title, Content = result.Content };
        }
        catch (InsufficientTokenBalanceException)
        {
            throw new PaymentRequiredException(ErrorMessages.InsufficientTokenBalance);
        }
        catch (AiContentSummarizationException ex)
        {
            logger.LogWarning(ex, "AI summarization failed for organization {OrganizationId}", request.AuthData.OrganizationId);
            throw new AiSummarizationUnavailableException(ErrorMessages.AiSummarizationUnavailable);
        }
    }

    /// <summary>
    /// Generates the title of an issue whose client didn't give one, asking the AI for the title only (the
    /// content is not rewritten, so it is short and cheap). Fails with the reason the caller can act on:
    /// no AI credits (402), or the title couldn't be generated (400, a problem of the title field).
    /// </summary>
    private async Task<string> GenerateTitle(
        OrganizationAuthData authData,
        string? content,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new BadRequestException(nameof(CreateIssueRequest.Title), ErrorMessages.TitleRequired);

        try
        {
            var estimatedInputTokens = aiContentSummarizer.EstimateTitleInputTokenCount(content);

            var tokenTransactionId = await billingTokenClient.ReserveTokensAsync(
                authData.OrganizationId,
                authData.UserId,
                estimatedInputTokens,
                aiContentSummarizer.MaxTitleOutputTokensCount,
                cancellationToken);

            try
            {
                var result = await aiContentSummarizer.GenerateTitleAsync(content, cancellationToken);
                tokenEstimate.LogIfEstimateDiverges(estimatedInputTokens, result.InputTokensCount);
                await billingTokenClient.CommitTokensSpentAsync(tokenTransactionId, result.OutputTokensCount, cancellationToken);

                if (!string.IsNullOrWhiteSpace(result.Title))
                    return result.Title;
            }
            catch (AiContentSummarizationException ex)
            {
                await billingTokenClient.CancelTokensReservationAsync(tokenTransactionId, ex.Message, cancellationToken);
                throw;
            }
        }
        catch (InsufficientTokenBalanceException)
        {
            throw new PaymentRequiredException(ErrorMessages.TitleGenerationNoCredits);
        }
        catch (AiContentSummarizationException ex)
        {
            logger.LogWarning(ex, "AI title generation failed for organization {OrganizationId}", authData.OrganizationId);
        }

        throw new BadRequestException(nameof(CreateIssueRequest.Title), ErrorMessages.TitleCannotBeGenerated);
    }

    /// <summary>
    /// One AI summarization with the token bookkeeping around it: reserves the worst case first (throws
    /// <see cref="InsufficientTokenBalanceException"/> when the balance can't cover it), commits what the
    /// provider actually billed, and gives the reservation back when the provider fails.
    /// </summary>
    private async Task<AiSummarizationResult> SummarizeAndBill(
        OrganizationAuthData authData,
        string content,
        bool generateTitle,
        CancellationToken cancellationToken)
    {
        var estimatedInputTokens = aiContentSummarizer.EstimateInputTokenCount(content, generateTitle);

        var tokenTransactionId = await billingTokenClient.ReserveTokensAsync(
            authData.OrganizationId,
            authData.UserId,
            estimatedInputTokens,
            aiContentSummarizer.MaxOutputTokensCount,
            cancellationToken);

        try
        {
            var result = await aiContentSummarizer.SummarizeAsync(content, generateTitle, cancellationToken);
            tokenEstimate.LogIfEstimateDiverges(estimatedInputTokens, result.InputTokensCount);
            await billingTokenClient.CommitTokensSpentAsync(tokenTransactionId, result.OutputTokensCount, cancellationToken);
            return result;
        }
        catch (AiContentSummarizationException ex)
        {
            await billingTokenClient.CancelTokensReservationAsync(tokenTransactionId, ex.Message, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Reads the uploaded files and recognizes their types from the content (the browser's content
    /// type isn't trusted). Every problem across all files goes into one <see cref="BadRequestException"/>
    /// on <paramref name="fieldName"/>, before anything is uploaded.
    /// </summary>
    private static async Task<UploadedFormFile[]> ReadFiles(
        IFormFile[] formFiles,
        string fieldName,
        CancellationToken cancellationToken)
    {
        var errors = new List<string?>();
        var files = new List<UploadedFormFile>();

        foreach (var formFile in formFiles)
        {
            if (formFile.Length > AttachmentFileTypes.MaxFileSizeBytes)
            {
                errors.Add(FileTooLargeError(formFile.FileName));
                continue;
            }

            using var memoryStream = new MemoryStream();
            await formFile.CopyToAsync(memoryStream, cancellationToken);
            var content = memoryStream.ToArray();

            var fileType = AttachmentFileTypes.Detect(formFile.FileName, content);
            if (fileType is null)
            {
                errors.Add(string.Format(
                    ErrorMessages.UnsupportedFileType,
                    formFile.FileName,
                    AttachmentFileTypes.ImageNames,
                    AttachmentFileTypes.DocumentNames));
                continue;
            }

            if (content.Length > fileType.MaxSizeBytes)
            {
                errors.Add(FileTooLargeError(formFile.FileName));
                continue;
            }

            files.Add(new UploadedFormFile(formFile.FileName, fileType, content));
        }

        if (errors.Count > 0)
            throw new BadRequestException(new Dictionary<string, string?[]>
            {
                [fieldName] = errors.ToArray(),
            });

        return files.ToArray();
    }

    private static string FileTooLargeError(string fileName)
    {
        return string.Format(
            ErrorMessages.FileTooLarge,
            fileName,
            AttachmentFileTypes.MaxImageSizeMegabytes,
            AttachmentFileTypes.MaxDocumentSizeMegabytes);
    }

    private async Task EnsureUserBelongsToOrganization(
        OrganizationAuthData authData,
        Guid userId,
        CancellationToken ct)
    {
        var userExists = await accessService.GetOrganizationMembers(
            authData.OrganizationId,
            members =>
            {
                return members
                    .Where(x => x.UserId == userId)
                    .AnyAsyncEF(ct);
            });
        
        if (!userExists)
            throw new NotFoundException(string.Format(ErrorMessages.UserNotBelongsToOrganization, userId));
    }
    
    public async Task<ShortPaginatedResult<SearchIssueDto>> Search(
        SearchRequest request,
        CancellationToken ct)
    {
        var temporaryResult = await accessService.GetAvailableIssues(
            request.AuthData,
            async issues =>
            {
                if (request.EpicIds.Length > 0)
                    issues = issues.Where(x => ((IEnumerable<long>)request.EpicIds).Contains(x.Status!.EpicId));

                if (request.EpicStatuses.Length > 0)
                    issues = issues.Where(x => ((IEnumerable<EpicStatus>)request.EpicStatuses).Contains(x.Status!.Epic!.Status));

                if (request.StatusCategories.Length > 0)
                    issues = issues.Where(x => ((IEnumerable<StatusCategory>)request.StatusCategories).Contains(x.Status!.Category));

                if (request.SpaceKeys.Length > 0)
                {
                    var spaceIds = await context.ActiveSpaces()
                        .Where(x => x.OrganizationId == request.AuthData.OrganizationId)
                        .Where(x => ((IEnumerable<string>)request.SpaceKeys).Contains(x.Key))
                        .Select(x => x.Id)
                        .ToArrayAsyncEF(ct);
                    
                    if (spaceIds.Length > 0)
                        issues = issues.Where(x => ((IEnumerable<long>)spaceIds).Contains(x.Status!.Epic!.SpaceId));
                }
                
                if (request.AssigneeIds.Length > 0)
                    issues = issues.Where(x => request.AssigneeIds.Contains(x.AssigneeId));

                issues = await ApplyFilters(issues, request, ct);
                issues = await ApplySorting(issues, request, ct);
        
                if (!string.IsNullOrEmpty(request.SearchString))
                    issues = ApplySearch(issues, request.SearchString, exactMatchesFirst: true);

                return await ProjectToTemporaryDto(issues)
                    .ShortPaginateLinq2DbAsync(request, ct);
            }, ct);
        
        await memberProfileReader.EnrichUsers(
            request.AuthData.OrganizationId,
            temporaryResult.Data
                .Select(x => x.Assignee),
            ct);

        var mapped = temporaryResult.MapTo(Map);
        await EnrichAttributes(mapped.Data, ct);
        await EnrichAgentRuns(mapped.Data, ct);
        await EnrichBlocked(request.AuthData, mapped.Data, ct);
        
        var result = await MapToSearchDtos(request.AuthData, mapped.Data, ct);
        return new ShortPaginatedResult<SearchIssueDto>(
            mapped.Page,
            mapped.PerPage,
            mapped.HasNextPage,
            result);
    }

    public async Task<IssueDetailDto> GetIssue(
        GetIssueRequest request,
        CancellationToken cancellationToken)
    {
        var issueId = await GetIssueIdByIssueKey(request.AuthData.OrganizationId, request.IssueKey, cancellationToken);
        
        var issueAccessLevels = await accessService.GetAccessLevelsByIssueId(request.AuthData, issueId, includeDeleted: false, cancellationToken: cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", request.IssueKey));

        var result = await context.ActiveIssues()
            .Where(x => x.Id == issueId)
            .Select(x => new IssueDetailDtoData
            {
                Id = x.Id,
                AssigneeId = x.AssigneeId,
                OwnerId = x.OwnerId,
                Title = x.Title,
                IsTitleSetExplicitly = x.IsTitleSetExplicitly,
                Content = x.Content,
                Time = x.CreatedAt,
                UpdatedAt = x.UpdatedAt,
                CategoryId = x.Status!.EpicId,
                CategoryName = x.Status!.Epic!.Name,
                StatusId = x.StatusId,
                StatusName = x.Status!.Epic!.IsDefault ? null : x.Status!.Name,
                TelegramId = x.Owner!.TelegramId,
                CategoryColor = x.Status.Epic.Color,
                CategoryIsDefault = x.Status.Epic.IsDefault,
                StatusColor = x.Status!.Epic!.IsDefault ? null : x.Status.Color,
                StatusCategory = x.Status!.Category,
                OrganizationId = x.Status.Epic.Space!.OrganizationId,
                Number = x.IssueNumber!.Number,
                SpaceId = x.Status.Epic.Space.Id,
                SpaceKey = x.Status.Epic.Space.Key,
                SpaceName = x.Status.Epic.Space.Name,
                SpaceColor = x.Status.Epic.Space.Color,
                CreatedVia = x.CreatedVia,
                CreatedByApiKeyName = x.CreatedByApiKey != null ? x.CreatedByApiKey.Name : null,
            })
            .FirstAsyncEF(cancellationToken);


        var attributeValues = await GetDetailAttributes(issueId, result.CategoryId, cancellationToken);

        var media = await GetAttachments(result.Id, cancellationToken);

        var latestAgentRun = await context.IssueAgentRuns
            .Where(r => r.IssueId == issueId)
            .OrderByDescending(r => r.Id)
            .SelectAgentRunDto()
            .FirstOrDefaultAsyncEF(cancellationToken);

        var agentHandOff = await agentRunsService.GetHandOff(request.AuthData, issueId, issueAccessLevels, cancellationToken);

        var issue = new IssueDetailDto
        {
            Id = result.Id,
            AssigneeId = result.AssigneeId,
            Assignee = new IssueAssigneeDetails
            {
                UserId = result.AssigneeId,
                IsCurrentUser = result.AssigneeId == request.AuthData.UserId,
            },
            Title = result.Title,
            IsTitleSetExplicitly = result.IsTitleSetExplicitly,
            Content = result.Content,
            Owner = new UserDetails { UserId = result.OwnerId },
            Time = result.Time,
            UpdatedAt = result.UpdatedAt,
            EpicId = result.CategoryId,
            EpicName = result.CategoryName,
            StatusId = result.StatusId,
            StatusName = result.StatusName,
            EpicColor = result.CategoryColor,
            EpicIsDefault = result.CategoryIsDefault,
            StatusColor = result.StatusColor,
            StatusCategory = result.StatusCategory,
            CanEdit = issueAccessLevels.CanUpdateIssue,
            AttributeValues = attributeValues,
            Key = new IssueKey(result.SpaceKey, result.Number).ToString(),
            SpaceKey = result.SpaceKey,
            SpaceName = result.SpaceName,
            SpaceColor = result.SpaceColor,
            Attachments = media,
            LatestAgentRun = latestAgentRun,
            AgentHandOff = agentHandOff,
            Links = await issueLinksReader.GetLinks(
                issueId,
                await GetReadableSpaceIds(request.AuthData, cancellationToken),
                cancellationToken),
            Source = await issueSourceReader.GetSource(issueId, result.OrganizationId, cancellationToken),
            CreatedVia = result.CreatedVia,
            CreatedByApiKeyName = result.CreatedByApiKeyName,
        };

        await memberProfileReader.EnrichUsers(
            result.OrganizationId,
            [issue.Assignee, issue.Owner],
            cancellationToken);

        return issue;
    }

    private Task<List<AttachmentData>> GetAttachments(long issueId, CancellationToken ct)
    {
        return context
            .IssueAttachments
            .Where(x => issueId == x.IssueId)
            .Select(x => new AttachmentData
            {
                Id = x.AttachmentId,
                Type = x.Attachment!.Type,
                OriginalFileId = x.Attachment.FileId,
                PreviewFileId = x.Attachment.PreviewFileId,
                FileName = x.Attachment.File!.Name,
                MimeType = x.Attachment.File.MimeType,
                FileSize = x.Attachment.File.Size,
            })
            .ToListAsyncEF(ct);
    }

    private Task<long> GetIssueIdByIssueKey(
        long organizationId,
        IssueKey issueKey,
        CancellationToken cancellationToken)
    {
        return context.IssueNumbers
            .Where(x => x.Number == issueKey.Number)
            .Where(x => x.Space!.Key == issueKey.SpaceKey)
            .Where(x => x.Space!.OrganizationId == organizationId)
            .Where(x => x.Issue!.DeletedAt == null)
            .Select(x => x.IssueId)
            .FirstOrThrowNotFoundEFAsync($"Issue: {issueKey} is not found in organization", cancellationToken);
    }

    public async Task<long> AddIssueComment(AddCommentRequest request, CancellationToken cancellationToken)
    {
        var issueKey = new IssueKey(request.IssueKey);
        var issueId = await GetIssueIdIfAccessible(
            request.AuthData,
            issueKey,
            x => x.CanUpdateIssue,
            cancellationToken);
        
        var files = await ReadFiles(request.Files, nameof(request.Files), cancellationToken);
        var uploadedFiles = await UploadFiles(request.AuthData.OrganizationId, files, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        
        var commentId = await issuesService.AddComment(
            issueId,
            request.AuthData.UserId,
            request.Text,
            uploadedFiles,
            cancellationToken);
        
        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        
        return commentId;
    }

    public async Task UpdateIssueComment(
        UpdateCommentRequest request,
        CancellationToken cancellationToken)
    {
        // The comment's issue must be readable in the caller's organization first (BRD-350): owning the comment isn't
        // enough - a former member, or a token of another organization, mustn't reach it.
        await accessService.GetAccessLevelsByCommentId(request.AuthData, request.CommentId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Comment", request.CommentId))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Comment", request.CommentId, "read"));

        var comment = await context.ActiveIssueComments()
            .Where(x => x.Id == request.CommentId)
            .Select(x => new
            {
                x.Id,
                x.OwnerId,
                x.IssueId,
            })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (comment?.OwnerId != request.AuthData.UserId)
            throw new ForbiddenException(string.Format(ErrorMessages.CommentNotAvailableToEdit, request.CommentId));
        
        var files = await ReadFiles(request.AddFiles, nameof(request.AddFiles), cancellationToken);
        var uploadedFiles = await UploadFiles(request.AuthData.OrganizationId, files, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await issuesService.UpdateComment(
            comment.Id,
            comment.OwnerId,
            request.Text,
            uploadedFiles,
            request.RemoveAttachmentIds,
            cancellationToken);

        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteIssueComment(DeleteCommentRequest request, CancellationToken cancellationToken)
    {
        // The comment's issue must be readable in the caller's organization first (BRD-350): owning the comment isn't
        // enough - a former member, or a token of another organization, mustn't reach it.
        await accessService.GetAccessLevelsByCommentId(request.AuthData, request.CommentId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Comment", request.CommentId))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Comment", request.CommentId, "read"));

        var entity = await context.ActiveIssueComments()
            .Where(x => x.Id == request.CommentId)
            .Select(x => new
            {
                x.Id,
                x.OwnerId,
            })
            .FirstOrDefaultAsyncEF(cancellationToken);
        
        if (entity?.OwnerId != request.AuthData.UserId)
            throw new ForbiddenException(string.Format(ErrorMessages.CommentNotAvailableToDelete, request.CommentId));

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await issuesService.DeleteComment(request.CommentId, request.AuthData.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ChangesIssuesOrder(ChangesIssuesOrderRequest request, CancellationToken ct)
    {
        var targetIssueId = await GetIssueIdIfAccessible(
            request.AuthData,
            new IssueKey(request.TargetKey),
            x => x.CanRead,
            ct);

        var issueIds = new List<long>();
        foreach (var issueKey in request.IssueKeys) // TODO - BRD-146 get rid of O(n)
        {
            var issueToMoveId = await GetIssueIdIfAccessible(
                request.AuthData,
                new IssueKey(issueKey),
                x => x.CanUpdateIssue,
                ct);
            
            issueIds.Add(issueToMoveId);
        }
        
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        await issuesService.UpdateIssuesOrder(
            issueIds.ToArray(),
            targetIssueId,
            request.TargetType,
            ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Dictionary<string, string>> UpdateIssuesStatus(UpdateIssuesStatusRequest request, CancellationToken ct)
    {
        var issueIds = await GetIssueIdsToMove(request.AuthData, request.IssueKeys, ct);

        var canMove = await accessService.CanMoveToStatus(
            request.AuthData,
            request.StatusId,
            ct);

        if (!canMove)
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Status", request.StatusId));

        return await MoveToStatus(issueIds, request.StatusId, request.AuthData, request.Comment, ct);
    }

    public async Task<Dictionary<string, string>> MoveToBacklog(MoveIssuesToBacklogRequest request, CancellationToken ct)
    {
        var issueIds = await GetIssueIdsToMove(request.AuthData, request.IssueKeys, ct);
        var statusId = await GetBacklogStatusId(request.AuthData, request.SpaceKey, ct);

        return await MoveToStatus(issueIds, statusId, request.AuthData, request.Comment, ct);
    }

    /// <summary>
    /// The ids of the issues, each of which the user can update.
    /// </summary>
    private async Task<long[]> GetIssueIdsToMove(OrganizationAuthData authData, string[] issueKeys, CancellationToken ct)
    {
        var issueIds = new List<long>();
        foreach (var issueKey in issueKeys) // TODO - BRD-146 get rid of O(n)
        {
            var issueToMoveId = await GetIssueIdIfAccessible(
                authData,
                new IssueKey(issueKey),
                x => x.CanUpdateIssue,
                ct);

            issueIds.Add(issueToMoveId);
        }

        return issueIds.ToArray();
    }

    /// <summary>
    /// Moves the issues to a status the caller has already checked access to.
    /// </summary>
    private async Task<Dictionary<string, string>> MoveToStatus(
        long[] issueIds,
        long statusId,
        OrganizationAuthData authData,
        string? comment,
        CancellationToken ct)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        var result = await issuesService.UpdateIssuesStatus(
            issueIds,
            statusId,
            authData.UserId,
            comment,
            ct);
        await transaction.CommitAsync(ct);

        return result;
    }

    public async Task<ShortPaginatedResult<CommentDto>> GetIssueComments(
        GetIssueCommentsRequest request,
        CancellationToken ct)
    {
        var issueId = await GetIssueIdByIssueKey(
            request.AuthData.OrganizationId,
            new IssueKey(request.IssueKey),
            ct);
        
        await accessService.GetAccessLevelsByIssueId(request.AuthData, issueId, includeDeleted: false, cancellationToken: ct)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", request.IssueKey))
            .EnsureOrThrowNotFound(a => a.CanRead, string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", request.IssueKey));

        var commentsData = await context
            .ActiveIssueComments()
            .Where(x => x.IssueId == issueId)
            .OrderBy(x => x.Id)
            .Select(x => new
            {
                x.Text,
                x.Id,
                x.CreatedAt,
                x.UpdatedAt,
                x.OwnerId,
                CanModify = x.OwnerId == request.AuthData.UserId,
            })
            .ShortPaginateEFAsync(request.Pagination, ct);

        var commentIds = commentsData.Data
            .Select(x => x.Id)
            .ToArray();

        var attachments = (await context.IssueCommentsAttachments
            .Where(a => commentIds.Contains(a.CommentId))
            .OrderBy(a => a.AttachmentId)
            .Select(a => new
            {
                a.CommentId,
                Attachment = new AttachmentData
                {
                    Id = a.AttachmentId,
                    OriginalFileId = a.Attachment!.FileId,
                    PreviewFileId = a.Attachment.PreviewFileId,
                    Type = a.Attachment.Type,
                    FileName = a.Attachment.File!.Name,
                    MimeType = a.Attachment.File.MimeType,
                    FileSize = a.Attachment.File.Size,
                },
            })
            .ToArrayAsyncEF(ct))
            .ToLookup(x => x.CommentId, x => x.Attachment);

        // Written through an API key (e.g. by an agent): one query for the page.
        var apiKeys = await organizationHistoryReader.GetCommentApiKeys(
            commentIds,
            ct);

        var result = commentsData.MapTo(item => new CommentDto
        {
            Id = item.Id,
            Text = item.Text,
            CreatedAt = item.CreatedAt,
            UpdatedAt = item.UpdatedAt,
            CanModify = item.CanModify,
            Owner = new UserDetails { UserId = item.OwnerId },
            ApiKeyName = apiKeys.GetValueOrDefault(item.Id)?.Name,
            AuthorKind = apiKeys.GetValueOrDefault(item.Id)?.Agent is null ? AuthorKind.User : AuthorKind.Agent,
            Agent = apiKeys.GetValueOrDefault(item.Id)?.Agent,
            Attachments = attachments[item.Id].ToList(),
        });

        await memberProfileReader.EnrichUsers(
            request.AuthData.OrganizationId,
            result.Data
                .Select(x => x.Owner),
            ct);

        return result;
    }

    private async Task<long> GetIssueIdIfAccessible(
        OrganizationAuthData authData,
        IssueKey issueKey,
        Func<AccessLevels, bool> isAccessible,
        CancellationToken cancellationToken)
    {
        var issueId = await GetIssueIdByIssueKey(
            authData.OrganizationId,
            issueKey,
            cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken: cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", issueKey))
            .EnsureOrThrowForbidden(isAccessible, $"Issue: {issueKey} is not available for this action");

        return issueId;
    }

    /// <summary>
    /// Uploads to Laraue.Apps.Storage for the organization. The references stay pending until the caller queues their
    /// confirm with the saved attachments (<see cref="IStorageReferenceOutbox.QueueConfirm"/>).
    /// </summary>
    private async Task<MediaInfo[]> UploadFiles(
        long organizationId,
        UploadedFormFile[] uploadedFiles,
        CancellationToken cancellationToken)
    {
        var files = new List<MediaInfo>();
        foreach (var uploadedFile in uploadedFiles)
        {
            files.Add(await storageFilesService.Upload(
                organizationId,
                uploadedFile.FileName,
                uploadedFile.FileType,
                uploadedFile.Content,
                cancellationToken));
        }

        return files.ToArray();
    }

    private sealed record UploadedFormFile(string FileName, AttachmentFileType FileType, byte[] Content);

    private async Task<List<SearchIssueDto>> MapToSearchDtos(
        OrganizationAuthData authData,
        IList<IssueListDto> elements,
        CancellationToken ct)
    {
        var spaceKeys = elements.Select(y => y.SpaceKey).Distinct().ToArray();
        var spaces = await context.ActiveSpaces()
            .Where(x => x.OrganizationId == authData.OrganizationId)
            .Where(x => spaceKeys.Contains(x.Key))
            .ToDictionaryAsyncEF(
                x => x.Key,
                x => new NameAndColor
                {
                    Name = x.Name,
                    Color = x.Color,
                }, ct);
        
        var epics = await context.Epics
            .Where(x => elements.Select(y => y.EpicId).Distinct().Contains(x.Id))
            .ToDictionaryAsyncEF(
                x => x.Id,
                x => new NameAndColor
                {
                    Name = x.Name,
                    Color = x.Color,
                }, ct);
        
        var statuses = await context.Statuses
            .Where(x => elements.Select(y => y.StatusId).Distinct().Contains(x.Id))
            .Where(x => !x.Epic!.IsDefault)
            .ToDictionaryAsyncEF(
                x => x.Id,
                x => new SearchIssueStatusDto
                {
                    Name = x.Name,
                    Color = x.Color,
                    Category = x.Category,
                }, ct);

        var spacesWithAllowedUpdate = (await accessService.GetSpacesWithAllowedIssuesUpdate(
            authData,
            query => query
                .Where(x => spaces.Keys.Contains(x.Key))
                .Select(x => x.Key)
                .ToArrayAsyncEF(ct),
            ct))
            .ToHashSet();
        
        var result = new List<SearchIssueDto>();

        foreach (var element in elements)
        {
            result.Add(new SearchIssueDto
            {
                EpicId = element.EpicId,
                Epic = epics[element.EpicId],
                StatusId = element.StatusId,
                Status = statuses.GetValueOrDefault(element.StatusId),
                SpaceKey = element.SpaceKey,
                Space = spaces[element.SpaceKey],
                Id = element.Id,
                Title = element.Title,
                Content = element.Content,
                Key = element.Key,
                Assignee = element.Assignee,
                AssigneeId = element.AssigneeId,
                AssigneeColor = element.AssigneeColor,
                Time = element.Time,
                AssigneeInitial = element.AssigneeInitial,
                Attributes = element.Attributes,
                LatestAgentRun = element.LatestAgentRun,
                CreatedVia = element.CreatedVia,
                CreatedByApiKeyName = element.CreatedByApiKeyName,
                CanEdit = spacesWithAllowedUpdate.Contains(element.SpaceKey),
                IsBlocked = element.IsBlocked,
            });
        }
        
        return result;
    }

    private async Task<Dictionary<long, Dictionary<long, string>>> GetIssuesAttributeValues(
        IEnumerable<long> issueIds,
        CancellationToken cancellationToken)
    {
        var ids = issueIds as long[] ?? issueIds.ToArray();

        var dbResult = await GetAttributeValueRows(ids, cancellationToken);

        return dbResult
            .GroupBy(x => x.IssueId)
            .ToDictionary(
                x => x.Key,
                x => x.ToDictionary(
                    y => y.AttributeId,
                    y => y.Value));
    }

    /// <summary>
    /// Loads every attribute value (of any <see cref="AttributeType"/>) for the given issues, per (issue, attribute)
    /// pair: <see cref="AttributeValueRow.Value"/> as forms take it (a list value's id), and
    /// <see cref="AttributeValueRow.DisplayValue"/> as cards show it (a list value's text). Each type is queried
    /// against its own table (see <see cref="Laraue.Apps.Boards.DataAccess.Models.IIssueAttributeScalarValue{TValue}"/>)
    /// and formatted client-side rather than via a single SQL UNION, since not every provider reliably translates e.g.
    /// <c>decimal</c>/<c>DateTime</c> ToString() to SQL.
    /// </summary>
    private async Task<AttributeValueRow[]> GetAttributeValueRows(
        long[] issueIds,
        CancellationToken cancellationToken)
    {
        var textValues = await context.IssueAttributeTextValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.Value })
            .ToArrayAsyncEF(cancellationToken);

        var listValues = await context.IssueAttributeListValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.AttributeListValueId, Name = x.AttributeListValue!.Value })
            .ToArrayAsyncEF(cancellationToken);

        var integerValues = await context.IssueAttributeIntegerValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.Value })
            .ToArrayAsyncEF(cancellationToken);

        var decimalValues = await context.IssueAttributeDecimalValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.Value })
            .ToArrayAsyncEF(cancellationToken);

        var dateValues = await context.IssueAttributeDateValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.Value })
            .ToArrayAsyncEF(cancellationToken);

        var dateTimeValues = await context.IssueAttributeDateTimeValues
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => new { x.IssueId, x.AttributeId, x.Value })
            .ToArrayAsyncEF(cancellationToken);

        return textValues
            .Select(x => AttributeValueRow.Of(x.IssueId, x.AttributeId, x.Value))
            .Concat(listValues.Select(x => new AttributeValueRow(
                x.IssueId,
                x.AttributeId,
                x.AttributeListValueId.ToString(),
                x.Name)))
            .Concat(integerValues.Select(x => AttributeValueRow.Of(x.IssueId, x.AttributeId, x.Value.ToString(CultureInfo.InvariantCulture))))
            .Concat(decimalValues.Select(x => AttributeValueRow.Of(x.IssueId, x.AttributeId, x.Value.ToString("0.####", CultureInfo.InvariantCulture))))
            .Concat(dateValues.Select(x => AttributeValueRow.Of(x.IssueId, x.AttributeId, x.Value.ToString("O"))))
            .Concat(dateTimeValues.Select(x => AttributeValueRow.Of(x.IssueId, x.AttributeId, x.Value.ToString("O"))))
            .ToArray();
    }

    private sealed record AttributeValueRow(long IssueId, long AttributeId, string Value, string DisplayValue)
    {
        public static AttributeValueRow Of(long issueId, long attributeId, string value) =>
            new(issueId, attributeId, value, value);
    }

    /// <summary>
    /// The attributes the issue page shows (BRD-179): those enabled in the issue's epic, in the organization's order,
    /// plus those switched off there that the issue still has a value for - marked inactive, to change or clear.
    /// </summary>
    private async Task<DetailIssueAttributeDto[]> GetDetailAttributes(
        long issueId,
        long epicId,
        CancellationToken cancellationToken)
    {
        var settings = await attributeSettingsReader.GetForEpic(epicId, cancellationToken);
        var values = await GetIssueAttributeValues(issueId, cancellationToken);

        var shown = settings.Attributes
            .Where(x => x.IsEnabled || values.ContainsKey(x.AttributeId))
            .ToArray();
        var listAttributeIds = shown
            .Where(x => x.Type == AttributeType.List)
            .Select(x => x.AttributeId)
            .ToArray();
        var listValuesByAttributeId = (await context.AttributeListValues
                .Where(x => ((IEnumerable<long>)listAttributeIds).Contains(x.AttributeId))
                .OrderBy(x => x.Id)
                .Select(x => new { x.AttributeId, x.Id, x.Value })
                .ToArrayAsyncEF(cancellationToken))
            .GroupBy(x => x.AttributeId)
            .ToDictionary(
                x => x.Key,
                x => x
                    .Select(v => new IssueAttributeListValueDto { Id = v.Id, Name = v.Value })
                    .ToArray());

        return shown
            .Select(x => new DetailIssueAttributeDto
            {
                Id = x.AttributeId,
                Type = x.Type,
                Name = x.Name,
                Color = x.Color,
                Value = values.GetValueOrDefault(x.AttributeId, string.Empty),
                ListValues = listValuesByAttributeId.GetValueOrDefault(x.AttributeId, []),
                IsInactive = !x.IsEnabled,
            })
            .ToArray();
    }

    private async Task<Dictionary<long, string>> GetIssueAttributeValues(
        long issueId,
        CancellationToken cancellationToken)
    {
        var result = await GetIssuesAttributeValues([issueId], cancellationToken);

        return result.GetValueOrDefault(issueId, new Dictionary<long, string>());
    }

    /// <summary>
    /// Sets each issue's latest agent run (BRD-305) - what the card's agent badge shows.
    /// </summary>
    private async Task EnrichAgentRuns(IList<IssueListDto> elements, CancellationToken ct)
    {
        var ids = elements.Select(x => x.Id).ToArray();
        if (ids.Length == 0)
            return;

        var latestRuns = await context.IssueAgentRuns
            .Where(r => ids.Contains(r.IssueId))
            .Where(r => !context.IssueAgentRuns.Any(o => o.IssueId == r.IssueId && o.Id > r.Id))
            .Select(r => new { r.IssueId, Run = new IssueAgentRunShortDto { Id = r.Id, State = r.State } })
            .ToDictionaryAsyncEF(x => x.IssueId, x => x.Run, ct);

        foreach (var element in elements)
            element.LatestAgentRun = latestRuns.GetValueOrDefault(element.Id);
    }

    private async Task EnrichBlocked(
        OrganizationAuthData authData,
        IList<IssueListDto> elements,
        CancellationToken ct)
    {
        if (elements.Count == 0)
            return;

        var blockedIssueIds = await issueLinksReader.GetBlockedIssueIds(
            elements
                .Select(x => x.Id)
                .ToArray(),
            await GetReadableSpaceIds(authData, ct),
            ct);

        foreach (var element in elements)
            element.IsBlocked = blockedIssueIds.Contains(element.Id);
    }

    private Task<long[]> GetReadableSpaceIds(OrganizationAuthData authData, CancellationToken ct)
    {
        return accessService.GetAvailableSpaces(
            authData,
            query => query
                .Select(x => x.Id)
                .ToArrayAsyncEF(ct),
            includeDeleted: false,
            ct);
    }

    /// <summary>
    /// The values shown on the issues' cards: of the attributes enabled and shown on cards in each issue's epic
    /// (BRD-179), in the organization's order.
    /// </summary>
    private async Task EnrichAttributes(IList<IssueListDto> elements, CancellationToken ct)
    {
        var ids = elements.Select(x => x.Id).ToArray();

        var valuesByIssue = (await GetAttributeValueRows(ids, ct))
            .GroupBy(x => x.IssueId)
            .ToDictionary(x => x.Key, x => x.ToDictionary(y => y.AttributeId, y => y.DisplayValue));

        if (valuesByIssue.Count == 0)
        {
            return;
        }

        var issueIdsWithValues = valuesByIssue.Keys.ToArray();
        var epicIdByIssueId = (await context.Issues
                .Where(x => ((IEnumerable<long>)issueIdsWithValues).Contains(x.Id))
                .Select(x => new { x.Id, x.Status!.EpicId })
                .ToArrayAsyncEF(ct))
            .ToDictionary(x => x.Id, x => x.EpicId);

        var settingsByEpicId = await attributeSettingsReader.GetForEpics(
            epicIdByIssueId.Values
                .Distinct()
                .ToArray(),
            ct);

        foreach (var element in elements)
        {
            if (!valuesByIssue.TryGetValue(element.Id, out var values)
                || !epicIdByIssueId.TryGetValue(element.Id, out var epicId)
                || !settingsByEpicId.TryGetValue(epicId, out var settings))
            {
                continue;
            }

            foreach (var setting in settings.Attributes)
            {
                if (setting is { IsEnabled: true, ShowOnCard: true }
                    && values.TryGetValue(setting.AttributeId, out var value))
                {
                    element.Attributes.Add(new IssueListAttributeDto
                    {
                        AttributeId = setting.AttributeId,
                        Name = setting.Name,
                        Type = setting.Type,
                        Value = value,
                        Color = setting.Color,
                    });
                }
            }
        }
    }

    /// <param name="exactMatchesFirst">
    /// Puts the issues found by their key or number before those that only mention it. The query must be sorted
    /// already: linq2db keeps an earlier OrderBy as the next sort key after a later one, so the caller's sort
    /// still orders each group.
    /// </param>
    private static IQueryable<Issue> ApplySearch(
        IQueryable<Issue> query,
        string searchString,
        bool exactMatchesFirst = false)
    {
        var term = searchString.AsSearchable();

        // A search for a key ("BRD-12", any case) also finds that issue, e.g. to pick one to link.
        if (IssueKey.TryParse(searchString, out var issueKey))
        {
            var spaceKey = issueKey.SpaceKey.ToUpperInvariant();
            var number = issueKey.Number;

            query = query.Where(x =>
                (x.IssueNumber!.Number == number && x.IssueNumber.Space!.Key == spaceKey)
                || x.Title.ILike(term)
                || x.Content!.ILike(term));

            return exactMatchesFirst
                ? query.OrderBy(x => x.IssueNumber!.Number == number && x.IssueNumber.Space!.Key == spaceKey ? 0 : 1)
                : query;
        }

        // A bare number ("250") is a key without its space: it finds that number in every space the query covers.
        if (IssueKey.TryParseNumber(searchString, out var issueNumber))
        {
            query = query.Where(x =>
                x.IssueNumber!.Number == issueNumber
                || x.Title.ILike(term)
                || x.Content!.ILike(term));

            return exactMatchesFirst
                ? query.OrderBy(x => x.IssueNumber!.Number == issueNumber ? 0 : 1)
                : query;
        }

        return query.Where(x => x.Title.ILike(term) || x.Content!.ILike(term));
    }

    private static IQueryable<IssueListDtoData> ProjectToTemporaryDto(
        IQueryable<Issue> queryable)
    {
        return queryable.Select(x => new IssueListDtoData
        {
            Id = x.Id,
            Title = x.Title,
            Content = x.Content,
            Time = x.CreatedAt,
            EpicId = x.Status!.EpicId,
            StatusId = x.StatusId,
            Assignee = new UserDetails { UserId = x.AssigneeId },
            AssigneeTelegramId = x.Assignee!.TelegramId,
            Number = x.IssueNumber!.Number,
            SpaceKey = x.Status.Epic!.Space!.Key,
            SpaceId = x.Status.Epic.SpaceId,
            CreatedVia = x.CreatedVia,
            CreatedByApiKeyName = x.CreatedByApiKey != null ? x.CreatedByApiKey.Name : null,
        });
    }

    
    private static IssueListDto Map(IssueListDtoData source)
    {
        return new IssueListDto
        {
            Id = source.Id,
            StatusId = source.StatusId,
            Title = source.Title,
            Content = source.Content,
            EpicId = source.EpicId,
            Assignee = source.Assignee.DisplayName,
            AssigneeId = source.Assignee.UserId,
            AssigneeInitial = source.Assignee.Initials,
            Time = source.Time,
            AssigneeColor = source.Assignee.Color,
            Key = new IssueKey(source.SpaceKey, source.Number).ToString(),
            SpaceKey = source.SpaceKey,
            CreatedVia = source.CreatedVia,
            CreatedByApiKeyName = source.CreatedByApiKeyName,
            // Filled in afterwards, for the whole page at once.
            Attributes = [],
            IsBlocked = false,
            LatestAgentRun = null,
        };
    }
    
    private async Task<IQueryable<Issue>> ApplyFilters(
        IQueryable<Issue> query,
        IHasAttributeFilters request,
        CancellationToken cancellationToken = default)
    {
        if (request.Filters.Count == 0)
            return query;

        var filterTypes = await GetAllowedOrganizationAttributesQuery(request.AuthData)
            .Where(x => request.Filters.Keys.Any(y => y == x.Id))
            .ToDictionaryAsyncEF(x => x.Id, x => x.AttributeType, cancellationToken);

        var errors = new Dictionary<long, string>();
        
        foreach (var filter in request.Filters)
        {
            if (!filterTypes.TryGetValue(filter.Key, out var filterType))
            {
                errors.Add(filter.Key, string.Format(ErrorMessages.FilterNotFound, filter.Key));
                continue;
            }

            query = filterType switch
            {
                AttributeType.Text => ApplyTextFilter(query, filter, errors),
                AttributeType.List => ApplyEnumFilter(query, filter, errors),
                AttributeType.Integer => ApplyIntegerFilter(query, filter, errors),
                AttributeType.Decimal => ApplyDecimalFilter(query, filter, errors),
                AttributeType.Date => ApplyDateFilter(query, filter, errors),
                AttributeType.DateTime => ApplyDateTimeFilter(query, filter, errors),
                _ => throw new InvalidOperationException($"Unsupported filter type '{filterType}'")
            };
        }

        if (errors.Count != 0)
            throw new BadRequestException(new Dictionary<string, string?[]>
            {
                [nameof(request.Filters)] = errors.Select(x => $"{x.Key}: {x.Value}").ToArray()
            });

        return query;
    }

    private IQueryable<Attribute> GetAllowedOrganizationAttributesQuery(OrganizationAuthData authData)
    {
        return context.Attributes
            .Where(x => x.OrganizationId == authData.OrganizationId);
    }

    private IQueryable<Issue> ApplyTextFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not StringAttributeFilterValue stringValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.StringFilterExpected, filter.Key));
            return query;
        }

        if (string.IsNullOrEmpty(stringValue.SearchString))
            return query;
                
        return query.InnerJoin(
            context.IssueAttributeTextValues,
            (i, a) => i.Id == a.IssueId
                      && a.AttributeId == filter.Key
                      && a.Value.ILike(stringValue.SearchString.AsSearchable()),
            (i, a) => i);
    }
    
    private IQueryable<Issue> ApplyEnumFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not EnumAttributeFilterValue enumValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.EnumFilterExpected, filter.Key));
            return query;
        }

        if (enumValue.Ids.Length == 0)
            return query;
                
        return query.InnerJoin(
            context.IssueAttributeListValues,
            (i, a) => i.Id == a.IssueId && a.AttributeId == filter.Key && ((IEnumerable<long>)enumValue.Ids).Contains(a.AttributeListValueId),
            (i, a) => i);
    }

    private IQueryable<Issue> ApplyIntegerFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not IntegerAttributeFilterValue integerValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.IntegerFilterExpected, filter.Key));
            return query;
        }

        if (integerValue.Min is null && integerValue.Max is null)
            return query;

        return query.InnerJoin(
            context.IssueAttributeIntegerValues,
            (i, a) => i.Id == a.IssueId
                      && a.AttributeId == filter.Key
                      && (integerValue.Min == null || a.Value >= integerValue.Min)
                      && (integerValue.Max == null || a.Value <= integerValue.Max),
            (i, a) => i);
    }

    private IQueryable<Issue> ApplyDecimalFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not DecimalAttributeFilterValue decimalValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.DecimalFilterExpected, filter.Key));
            return query;
        }

        if (decimalValue.Min is null && decimalValue.Max is null)
            return query;

        return query.InnerJoin(
            context.IssueAttributeDecimalValues,
            (i, a) => i.Id == a.IssueId
                      && a.AttributeId == filter.Key
                      && (decimalValue.Min == null || a.Value >= decimalValue.Min)
                      && (decimalValue.Max == null || a.Value <= decimalValue.Max),
            (i, a) => i);
    }

    private IQueryable<Issue> ApplyDateFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not DateAttributeFilterValue dateValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.DateFilterExpected, filter.Key));
            return query;
        }

        if (dateValue.From is null && dateValue.To is null)
            return query;

        return query.InnerJoin(
            context.IssueAttributeDateValues,
            (i, a) => i.Id == a.IssueId
                      && a.AttributeId == filter.Key
                      && (dateValue.From == null || a.Value >= dateValue.From)
                      && (dateValue.To == null || a.Value <= dateValue.To),
            (i, a) => i);
    }

    private IQueryable<Issue> ApplyDateTimeFilter(
        IQueryable<Issue> query,
        KeyValuePair<long, AttributeFilterValue> filter,
        Dictionary<long, string> errors)
    {
        if (filter.Value is not DateTimeAttributeFilterValue dateTimeValue)
        {
            errors.Add(filter.Key, string.Format(ErrorMessages.DateTimeFilterExpected, filter.Key));
            return query;
        }

        if (dateTimeValue.From is null && dateTimeValue.To is null)
            return query;

        return query.InnerJoin(
            context.IssueAttributeDateTimeValues,
            (i, a) => i.Id == a.IssueId
                      && a.AttributeId == filter.Key
                      && (dateTimeValue.From == null || a.Value >= dateTimeValue.From)
                      && (dateTimeValue.To == null || a.Value <= dateTimeValue.To),
            (i, a) => i);
    }

    private Task<IQueryable<Issue>> ApplySorting(
        IQueryable<Issue> query,
        IHasSorting request,
        CancellationToken cancellationToken = default)
    {
        return request.Sorting switch
        {
            null =>
                Task.FromResult<IQueryable<Issue>>(query.OrderBy(x => x.LexoRank)),
            ByAttributeIssueSorting byAttributeIssueSorting =>
                ApplyByAttributeSorting(query, byAttributeIssueSorting, request.AuthData, cancellationToken),
            ByPropertyIssueSorting byPropertyIssueSorting =>
                Task.FromResult(ApplyByPropertySorting(query, byPropertyIssueSorting)),
            _ =>
                throw new InvalidOperationException($"Unsupported sorting type '{request.Sorting}'")
        };
    }

    private async Task<IQueryable<Issue>> ApplyByAttributeSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting,
        OrganizationAuthData authData,
        CancellationToken cancellationToken = default)
    {
        var attribute = await GetAllowedOrganizationAttributesQuery(authData)
            .Where(x => x.Id == sorting.AttributeId)
            .Select(x => new { x.AttributeType })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (attribute is null)
            throw new BadRequestException(
                nameof(IHasSorting.Sorting),
                string.Format(ErrorMessages.EntityNotFound, "Attribute", sorting.AttributeId));

        return attribute.AttributeType switch
        {
            AttributeType.Text => ApplyTextSorting(query, sorting),
            AttributeType.List => ApplyEnumSorting(query, sorting),
            AttributeType.Integer => ApplyIntegerSorting(query, sorting),
            AttributeType.Decimal => ApplyDecimalSorting(query, sorting),
            AttributeType.Date => ApplyDateSorting(query, sorting),
            AttributeType.DateTime => ApplyDateTimeSorting(query, sorting),
            _ => throw new InvalidOperationException($"Sorting by '{attribute.AttributeType}' is not supported")
        };
    }
    
    private IQueryable<Issue> ApplyTextSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeTextValues,
                (issue, textValue) => issue.Id == textValue.IssueId && textValue.AttributeId == sorting.AttributeId,
                (issue, textValue) => new { Issue = issue, TextValue = textValue })
            .ApplySorting(a => a.TextValue.Value, sorting.Direction)
            .Select(a => a.Issue);
    }
    
    private IQueryable<Issue> ApplyEnumSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeListValues,
                (issue, listValue) => issue.Id == listValue.IssueId && listValue.AttributeId == sorting.AttributeId,
                (issue, listValue) => new { Issue = issue, ListValue = listValue })
            .ApplySorting(a => a.ListValue.AttributeListValueId, sorting.Direction)
            .Select(a => a.Issue);
    }

    private IQueryable<Issue> ApplyIntegerSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeIntegerValues,
                (issue, integerValue) => issue.Id == integerValue.IssueId && integerValue.AttributeId == sorting.AttributeId,
                (issue, integerValue) => new { Issue = issue, IntegerValue = integerValue })
            .ApplySorting(a => a.IntegerValue.Value, sorting.Direction)
            .Select(a => a.Issue);
    }

    private IQueryable<Issue> ApplyDecimalSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeDecimalValues,
                (issue, decimalValue) => issue.Id == decimalValue.IssueId && decimalValue.AttributeId == sorting.AttributeId,
                (issue, decimalValue) => new { Issue = issue, DecimalValue = decimalValue })
            .ApplySorting(a => a.DecimalValue.Value, sorting.Direction)
            .Select(a => a.Issue);
    }

    private IQueryable<Issue> ApplyDateSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeDateValues,
                (issue, dateValue) => issue.Id == dateValue.IssueId && dateValue.AttributeId == sorting.AttributeId,
                (issue, dateValue) => new { Issue = issue, DateValue = dateValue })
            .ApplySorting(a => a.DateValue.Value, sorting.Direction)
            .Select(a => a.Issue);
    }

    private IQueryable<Issue> ApplyDateTimeSorting(
        IQueryable<Issue> query,
        ByAttributeIssueSorting sorting)
    {
        return query
            .InnerJoin(
                context.IssueAttributeDateTimeValues,
                (issue, dateTimeValue) => issue.Id == dateTimeValue.IssueId && dateTimeValue.AttributeId == sorting.AttributeId,
                (issue, dateTimeValue) => new { Issue = issue, DateTimeValue = dateTimeValue })
            .ApplySorting(a => a.DateTimeValue.Value, sorting.Direction)
            .Select(a => a.Issue);
    }

    private IQueryable<Issue> ApplyByPropertySorting(
        IQueryable<Issue> query,
        ByPropertyIssueSorting sorting)
    {
        return sorting.Property switch
        {
            IssueProperty.CreatedAt => query.ApplySorting(x => x.CreatedAt, sorting.Direction),
            IssueProperty.UpdatedAt => query.ApplySorting(x => x.UpdatedAt, sorting.Direction),
            IssueProperty.Content => query.ApplySorting(x => x.Content, sorting.Direction),
            IssueProperty.Title => query.ApplySorting(x => x.Title, sorting.Direction),
            _ => throw new InvalidOperationException($"Sorting by '{sorting.Property}' is not supported")
        };
    }
}

public record GetIssuesRequest : BatchRequest, IHasAttributeFilters, IHasSorting
{
    public Guid[] AssigneeIds { get; set; } = [];
    public OrganizationAuthData AuthData { get; set; }
    public long StatusId { get; set; }
    public string? SearchString { get; set; }
    public Dictionary<long, AttributeFilterValue> Filters { get; set; } = new();
    public IssueSorting? Sorting { get; set; }
}

public record GetIssueRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public required IssueKey IssueKey { get; set; }
}

public record GetBoardRequest : IHasAttributeFilters, IHasSorting
{
    public Guid[] AssigneeIds { get; set; } = [];
    public OrganizationAuthData AuthData { get; set; }
    public required long EpicId { get; set; }
    
    [Range(1, 100)]
    public required int Take { get; init; }
    public string? SearchString { get; init; }
    public Dictionary<long, AttributeFilterValue> Filters { get; set; } = new();
    public IssueSorting? Sorting { get; set; }
}

public record GetBoardSummaryRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public required string SpaceKey { get; set; }
}

public record SummarizeIssueContentRequest
{
    public OrganizationAuthData AuthData { get; set; }

    [MaxLength(Constraints.MaxContentLength)]
    public required string Content { get; set; }

    /// <summary>
    /// Ask the AI for a title as well. Issue editors set it, a comment has no title.
    /// </summary>
    public bool GenerateTitle { get; set; }
}

public record SummarizedContentDto
{
    /// <summary>
    /// A short title generated together with the content, or null when the AI gave none.
    /// </summary>
    public required string? Title { get; set; }
    public required string Content { get; set; }
}

public record ColumnIssues
{
    public required long StatusId { get; set; }
    public required InitialBatchResult<IssueListDto> Items { get; set; }
}

public class IssueListDtoData
{
    public required long Id { get; set; }
    public required DateTime Time { get; set; }
    public required UserDetails Assignee { get; init; }
    public required long? AssigneeTelegramId { get; set; }
    public required string Title { get; set; }
    public required string? Content { get; set; }
    public required long EpicId { get; set; }
    public required long StatusId { get; set; }
    public required int Number { get; set; }
    public required string SpaceKey { get; set; }
    public required long SpaceId { get; set; }
    public required IssueCreatedVia CreatedVia { get; set; }
    public required string? CreatedByApiKeyName { get; set; }
}

public record IssueListDto
{
    public required long Id { get; set; }
    public required DateTime Time { get; set; }
    public required string Assignee { get; set; }
    public required Guid AssigneeId { get; set; }
    public required string Key { get; set; }
    public required string? AssigneeInitial { get; set; }
    public required string AssigneeColor { get; set; }
    public required string Title { get; set; }
    public required string? Content { get; set; }
    public required long EpicId { get; set; }
    public required long StatusId { get; set; }
    public required string SpaceKey { get; set; }
    public required List<IssueListAttributeDto> Attributes { get; set; }

    /// <summary>
    /// How the issue was created: Web, Telegram, Mcp or Agent.
    /// </summary>
    public required IssueCreatedVia CreatedVia { get; set; }

    /// <summary>
    /// The API key it was created with, for Mcp and Agent ("{client} ({machine})" for an agent's key); null otherwise.
    /// </summary>
    public required string? CreatedByApiKeyName { get; set; }

    /// <summary>
    /// Some issue the caller can read blocks this one and isn't in a Completed status yet.
    /// </summary>
    public required bool IsBlocked { get; set; }

    /// <summary>
    /// The issue's most recent agent run, null when it was never handed to the agent.
    /// </summary>
    public required IssueAgentRunShortDto? LatestAgentRun { get; set; }
}

public record IssueAgentRunShortDto
{
    public required long Id { get; set; }
    public required AgentRunState State { get; set; }
}

public record IssueListAttributeDto
{
    public required long AttributeId { get; set; }
    public required string Name { get; set; }

    /// <summary>
    /// How to read <see cref="Value"/>: dates and date-times come in ISO 8601.
    /// </summary>
    public required AttributeType Type { get; set; }
    public required string Value { get; set; }
    public required string Color { get; set; }
}

public record SearchIssueDto : IssueListDto
{
    public required NameAndColor Epic { get; set; }
    public required SearchIssueStatusDto? Status { get; set; }
    public required NameAndColor Space { get; set; }
    public required bool CanEdit { get; set; }
}

public record SearchIssueStatusDto : NameAndColor
{
    public required StatusCategory Category { get; set; }
}

public record NameAndColor
{
    public required string Name { get; set; }
    public required string Color { get; set; }
}

public record DeleteIssueRequest
{
    public required OrganizationAuthData AuthData { get; set; } = new();
    public required IssueKey IssueKey { get; set; }
}

/// <summary>
/// The fields of a new issue, wherever it's created: in a picked status or in a space's backlog.
/// </summary>
public abstract record IssueCreateFields
{
    public OrganizationAuthData AuthData { get; set; } = new();
    public required Guid AssigneeId { get; set; }

    /// <summary>
    /// Issue content. Optional when the title is filled; an empty string means no content.
    /// </summary>
    [MaxLength(Constraints.MaxContentLength)]
    public string? Content { get; set; }

    /// <summary>
    /// Issue title. Without it the title is generated from the content by AI - or the request fails
    /// when that isn't possible.
    /// </summary>
    [MaxLength(Constraints.MaxTitleLength)]
    public string? Title { get; set; }
    [JsonModelBinder]
    public AttributeValue[] AttributeValues { get; set; } = [];
    public IFormFile[] Files { get; set; } = [];
}

public record CreateIssueRequest : IssueCreateFields
{
    public required long StatusId { get; set; }
}

/// <summary>
/// A new issue in a space's backlog (BRD-395): the backlog has a single status, so none is picked.
/// </summary>
public record CreateBacklogIssueRequest : IssueCreateFields
{
    /// <summary>
    /// The space whose backlog gets the issue - taken from the route.
    /// </summary>
    public string SpaceKey { get; set; } = string.Empty;
}


public record UpdateIssueRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    public IssueKey? IssueKey { get; set; }

    /// <summary>
    /// Issue content. Optional when the title is filled; an empty string clears it.
    /// </summary>
    [MaxLength(Constraints.MaxContentLength)]
    public string? Content { get; set; }

    /// <summary>
    /// Issue title. Without it the title is generated from the content by AI - or the request fails
    /// when that isn't possible.
    /// </summary>
    [MaxLength(Constraints.MaxTitleLength)]
    public string? Title { get; set; }
    public required Guid AssigneeId { get; set; }
    [JsonModelBinder]
    public AttributeValue[] AttributeValues { get; set; } = [];
    public Guid[] RemoveAttachmentIds { get; set; } = [];
    public IFormFile[] AddFiles { get; set; } = [];
}

public interface IHasAttributeFilters
{
    Dictionary<long, AttributeFilterValue> Filters { get; }
    public OrganizationAuthData AuthData { get; }
}

public interface IHasSorting
{
    IssueSorting? Sorting { get; }
    public OrganizationAuthData AuthData { get; }
}

[JsonDerivedType(typeof(StringAttributeFilterValue), "string")]
[JsonDerivedType(typeof(EnumAttributeFilterValue), "enum")]
[JsonDerivedType(typeof(IntegerAttributeFilterValue), "integer")]
[JsonDerivedType(typeof(DecimalAttributeFilterValue), "decimal")]
[JsonDerivedType(typeof(DateAttributeFilterValue), "date")]
[JsonDerivedType(typeof(DateTimeAttributeFilterValue), "datetime")]
public abstract record AttributeFilterValue
{
}

public record StringAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// String value to filter by.
    /// </summary>
    public required string SearchString { get; set; }
}

public record EnumAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// Enum identifiers to filter by.
    /// </summary>
    public required long[] Ids { get; set; }
}

public record IntegerAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// Inclusive lower bound. Null means no lower bound.
    /// </summary>
    public long? Min { get; set; }

    /// <summary>
    /// Inclusive upper bound. Null means no upper bound.
    /// </summary>
    public long? Max { get; set; }
}

public record DecimalAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// Inclusive lower bound. Null means no lower bound.
    /// </summary>
    public decimal? Min { get; set; }

    /// <summary>
    /// Inclusive upper bound. Null means no upper bound.
    /// </summary>
    public decimal? Max { get; set; }
}

public record DateAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// Inclusive lower bound. Null means no lower bound.
    /// </summary>
    public DateOnly? From { get; set; }

    /// <summary>
    /// Inclusive upper bound. Null means no upper bound.
    /// </summary>
    public DateOnly? To { get; set; }
}

public record DateTimeAttributeFilterValue : AttributeFilterValue
{
    /// <summary>
    /// Inclusive lower bound. Null means no lower bound.
    /// </summary>
    public DateTime? From { get; set; }

    /// <summary>
    /// Inclusive upper bound. Null means no upper bound.
    /// </summary>
    public DateTime? To { get; set; }
}

public record SearchRequest : IPaginationData, IHasAttributeFilters, IHasSorting
{
    public Guid[] AssigneeIds { get; set; } = [];
    public OrganizationAuthData AuthData { get; set; } = new();
    public long[] EpicIds { get; set; } = [];
    public EpicStatus[] EpicStatuses { get; set; } = [];

    /// <summary>
    /// Only issues whose status has one of these categories. Empty means no filtering.
    /// </summary>
    public StatusCategory[] StatusCategories { get; set; } = [];
    public string[] SpaceKeys { get; set; } = [];
    public string? SearchString { get; set; }
    public required int Page { get; init; }
    public required int PerPage { get; init; }
    public Dictionary<long, AttributeFilterValue> Filters { get; set; } = new();
    public IssueSorting? Sorting { get; set; }
}

public class IssueDetailDto
{
    public required long Id { get; set; }
    public required Guid AssigneeId { get; set; }
    public required IssueAssigneeDetails Assignee { get; set; }
    public required DateTime Time { get; set; }
    public required DateTime UpdatedAt { get; set; }
    public required UserDetails Owner { get; set; }
    public required string Title { get; set; }

    /// <summary>
    /// True when the title was typed by hand, false when it follows the content.
    /// </summary>
    public required bool IsTitleSetExplicitly { get; set; }
    public required string? Content { get; set; }
    public required long EpicId { get; set; }
    public required string? EpicName { get; set; }
    public required string? EpicColor { get; set; }
    /// <summary>
    /// True when the issue sits in its space's backlog (the default epic).
    /// </summary>
    public required bool EpicIsDefault { get; set; }
    public required long StatusId { get; set; }
    public required string? StatusName { get; set; }
    public required string? StatusColor { get; set; }
    public required StatusCategory StatusCategory { get; set; }
    public required string SpaceKey { get; set; }
    public required string SpaceName { get; set; }
    public required string SpaceColor { get; set; }
    public required bool CanEdit { get; set; }
    public required string Key { get; set; }
    public required DetailIssueAttributeDto[] AttributeValues { get; set; }
    public required List<AttachmentData> Attachments { get; set; }

    /// <summary>
    /// Links to the issues the caller can read, each with its meaning from this issue's side.
    /// </summary>
    public required IssueLinkDto[] Links { get; set; }

    /// <summary>
    /// The Telegram message the issue was created from, null for an issue not created from Telegram.
    /// </summary>
    public required IssueSourceDto? Source { get; set; }

    /// <summary>
    /// How the issue was created: Web, Telegram, Mcp or Agent.
    /// </summary>
    public required IssueCreatedVia CreatedVia { get; set; }

    /// <summary>
    /// The API key it was created with, for Mcp and Agent ("{client} ({machine})" for an agent's key); null otherwise.
    /// </summary>
    public required string? CreatedByApiKeyName { get; set; }

    /// <summary>
    /// The issue's most recent agent run, null when it was never handed to the agent.
    /// </summary>
    public required AgentRunDto? LatestAgentRun { get; set; }

    /// <summary>
    /// Whether the caller can hand the issue to the agent now, and what stands in the way if not - decided by the
    /// backend, so the page only shows it.
    /// </summary>
    public required AgentHandOffDto AgentHandOff { get; set; }
}

public record CommentDto
{
    public required long Id { get; set; }
    public required string Text { get; set; }
    public required List<AttachmentData> Attachments { get; set; }
    public required DateTime CreatedAt { get; set; }
    public required DateTime UpdatedAt { get; set; }
    public required bool CanModify { get; set; }
    public required UserDetails Owner { get; set; }

    /// <summary>
    /// The API key the comment was written through (e.g. an agent's), null when it was written in the app.
    /// </summary>
    public required string? ApiKeyName { get; set; }

    /// <summary>
    /// Agent when the comment was written with a key issued by agent sign-in, so it reads as the agent's on behalf of
    /// <see cref="Owner"/>; User otherwise.
    /// </summary>
    public required AuthorKind AuthorKind { get; set; }

    /// <summary>
    /// The agent's client and machine, set when <see cref="AuthorKind"/> is Agent.
    /// </summary>
    public required AgentDetails? Agent { get; set; }
}

public record IssueAssigneeDetails : UserDetails
{
    public required bool IsCurrentUser { get; set; }
}

public record DetailIssueAttributeDto
{
    public required long Id { get; set; }
    public required AttributeType Type { get; set; }
    public required string Name { get; set; }
    public required string Value { get; set; }
    public required string Color { get; set; }
    public required IssueAttributeListValueDto[] ListValues { get; set; }

    /// <summary>
    /// The attribute is switched off in the issue's epic, but the issue still has a value for it (e.g. from before a
    /// move): it can be changed or cleared, not set anew.
    /// </summary>
    public required bool IsInactive { get; set; }
}

public record IssueAttributeListValueDto
{
    public required long Id { get; set; }
    public required string Name { get; set; }
}

public class IssueDetailDtoData
{
    public required long Id { get; set; }
    public required Guid AssigneeId { get; set; }
    public required Guid OwnerId { get; set; }
    public required DateTime Time { get; set; }
    public required DateTime UpdatedAt { get; set; }
    public required long? TelegramId { get; set; }
    public required string Title { get; set; }
    public required bool IsTitleSetExplicitly { get; set; }
    public required string? Content { get; set; }
    public required long CategoryId { get; set; }
    public required string? CategoryName { get; set; }
    public required string? CategoryColor { get; set; }
    public required bool CategoryIsDefault { get; set; }
    public required long StatusId { get; set; }
    public required string? StatusName { get; set; }
    public required string? StatusColor { get; set; }
    public required StatusCategory StatusCategory { get; set; }
    public required long OrganizationId { get; set; }
    public required int Number { get; set; }
    public required long SpaceId { get; set; }
    public required string SpaceKey { get; set; }
    public required string SpaceName { get; set; }
    public required string SpaceColor { get; set; }
    public required IssueCreatedVia CreatedVia { get; set; }
    public required string? CreatedByApiKeyName { get; set; }
}

public record BatchRequest
{
    public int Skip { get; set; }
    public required int Take { get; set; }
}

public class BatchResult<T>
{
    public required long Offset { get; set; }
    public required bool HasNext { get; set; }
    public required IReadOnlyCollection<T> Data { get; set; }
}

public class InitialBatchResult<T> : BatchResult<T>
{
    public required long TotalCount { get; set; }
}

public class ColumnSummary
{
    public required long Id { get; set; }
    public required string Name { get; set; }
    public required string? Color { get; set; }
    public required StatusCategory Category { get; set; }
    public required int Count { get; set; }
}

public record EpicSummary
{
    public required long Id { get; set; }
    public required string Name { get; set; }
    public required string? Color { get; set; }
    public required ColumnSummary[] Columns { get; set; }
    public required DateTime TouchedAt { get; set; }
    public required DateTime CreatedAt { get; set; }
    public required bool IsDefault { get; set; }
}

public record AttachmentData : MediaInfo
{
    public required Guid Id { get; init; }

    /// <summary>The original file's mime type, e.g. 'application/pdf' - for a document's icon.</summary>
    public required string? MimeType { get; init; }

    /// <summary>The original file's size in bytes, when Telegram reported it.</summary>
    public required long? FileSize { get; init; }
}

public record AddCommentRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    
    [MaxLength(Constraints.MaxCommentLength)]
    public required string Text { get; set; }
    public required string IssueKey { get; set; }
    public IFormFile[] Files { get; set; } = [];
}

public record UpdateCommentRequest
{
    public OrganizationAuthData AuthData { get; set; } = new();
    public long CommentId { get; set; }
    public required string Text { get; set; }
    public Guid[] RemoveAttachmentIds { get; set; } = [];
    public IFormFile[] AddFiles { get; set; } = [];
}

public record DeleteCommentRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public long CommentId { get; set; }
}

public record ChangesIssuesOrderRequest
{
    public OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// Issue to update order key.
    /// </summary>
    public required string[] IssueKeys { get; set; } = [];
    
    /// <summary>
    /// The boards card key before or after which the issue should appear.
    /// </summary>
    public required string TargetKey { get; set; }
    
    /// <summary>
    /// Target type.
    /// </summary>
    public required OrderTargetType TargetType { get; set; }
}

public record UpdateIssuesStatusRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public required string[] IssueKeys { get; set; } = [];
    public required long StatusId { get; set; }
    public string? Comment { get; set; }
}

/// <summary>
/// Moves issues to a space's backlog (BRD-395): the backlog has a single status, so none is picked.
/// </summary>
public record MoveIssuesToBacklogRequest
{
    public OrganizationAuthData AuthData { get; set; }

    /// <summary>
    /// The space whose backlog gets the issues - taken from the route.
    /// </summary>
    public string SpaceKey { get; set; } = string.Empty;
    public required string[] IssueKeys { get; set; } = [];
    public string? Comment { get; set; }
}

public record GetIssueCommentsRequest : IPaginatedRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public string IssueKey { get; set; } = string.Empty;
    public required PaginationData Pagination { get; set; }
}

