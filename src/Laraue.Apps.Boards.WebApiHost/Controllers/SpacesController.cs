using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.Services.Attributes;
using Laraue.Apps.Boards.WebApiServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Laraue.Apps.Boards.WebApiHost.Controllers;

[Authorize(AuthenticationSchemes = AuthSchemas.Organization)]
[ApiController]
[Route("/api/spaces")]
public class SpacesController(
    ISpacesService spacesService,
    IEpicsService epicsService,
    IAttributeSettingsService attributeSettingsService,
    IIssuesService issuesService)
    : ControllerBase
{
    [HttpPost]
    public Task<string> Create(
        [FromBody] CreateSpaceRequest request,
        CancellationToken cancellationToken = default)
    {
        return spacesService.Create(
            request with
            {
                AuthData = HttpContext.User.GetOrganizationAuthData()
            },
            cancellationToken);
    }
    
    [HttpPut("{key}")]
    public Task Update(
        string key,
        [FromBody] UpdateSpaceRequest request,
        CancellationToken cancellationToken = default)
    {
        return spacesService.Update(
            request with
            {
                OldKey = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }
    
    [HttpDelete("{key}")]
    public Task Delete(
        string key,
        CancellationToken cancellationToken = default)
    {
        return spacesService.Delete(
            new DeleteSpaceRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }
    
    [HttpGet]
    public Task<SpaceListDto[]> GetAll(
        CancellationToken cancellationToken = default)
    {
        return spacesService.GetSpaces(
            new GetSpacesRequest
            {
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }
    
    [HttpGet("{key}")]
    public Task<SpaceDetailsDto> Get(
        string key,
        CancellationToken cancellationToken = default)
    {
        return spacesService.GetSpace(
            new GetSpaceRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }
    
    [HttpGet("{key}/epics")]
    public Task<EpicListDto[]> GetSpaceEpics(
        string key,
        [FromQuery] EpicStatus[]? statuses = null,
        CancellationToken cancellationToken = default) =>
        epicsService.GetSpaceEpics(
            new GetEpicsRequest
            {
                Key = key,
                Statuses = statuses,
                AuthData = HttpContext.User.GetOrganizationAuthData()
            },
            cancellationToken);
    
    [Authorize(AuthenticationSchemes = AuthSchemas.Organization)]
    /// <summary>
    /// Creates an issue in the space's backlog, which has a single status that isn't picked (BRD-395).
    /// </summary>
    [HttpPost("{key}/backlog/issues")]
    [Consumes("multipart/form-data")]
    public Task<string> CreateBacklogIssue(
        string key,
        [FromForm] CreateBacklogIssueRequest request,
        CancellationToken cancellationToken = default) =>
        issuesService.CreateInBacklog(
            request with
            {
                SpaceKey = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);

    /// <summary>
    /// Moves issues to the space's backlog, which has a single status that isn't picked (BRD-395).
    /// </summary>
    [HttpPost("{key}/backlog/move")]
    public Task<Dictionary<string, string>> MoveToBacklog(
        string key,
        [FromBody] MoveIssuesToBacklogRequest request,
        CancellationToken cancellationToken = default) =>
        issuesService.MoveToBacklog(
            request with
            {
                SpaceKey = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);

    [HttpGet("{key}/members")]
    public Task<SpaceMember[]> GetSpaceMembers(
        string key,
        CancellationToken cancellationToken = default)
    {
        return spacesService.GetMembers(
            new GetSpaceMembersRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData()
            },
            cancellationToken);
    }

    [HttpGet("{key}/about")]
    public Task<SpaceAboutDto> GetAbout(
        string key,
        CancellationToken cancellationToken = default)
    {
        return spacesService.GetAbout(
            new GetSpaceRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }

    [HttpGet("{key}/attributes")]
    public Task<AttributeDto[]> GetAttributes(
        string key,
        CancellationToken cancellationToken = default)
    {
        return attributeSettingsService.GetUsedInSpace(
            new SpaceAttributeSettingsRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }

    [HttpGet("{key}/attribute-settings")]
    public Task<AttributeSettingsViewDto> GetAttributeSettings(
        string key,
        CancellationToken cancellationToken = default)
    {
        return attributeSettingsService.GetForSpace(
            new SpaceAttributeSettingsRequest
            {
                Key = key,
                AuthData = HttpContext.User.GetOrganizationAuthData(),
            },
            cancellationToken);
    }
}
