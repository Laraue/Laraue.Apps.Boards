namespace Laraue.Apps.Boards.Services;

/// <summary>
/// Paths of the Boards web app pages, relative to where it is served. <see cref="IssueUrlBuilder"/> prefixes them
/// with the app's URL for links that leave the app; content shown inside it can use them as they are.
/// </summary>
public static class WebAppPaths
{
    /// <summary>
    /// The organization's key in web app routes, e.g. "acme-a1b2".
    /// </summary>
    public static string OrganizationKey(string organizationSlug, string organizationSlugPostfix)
    {
        return $"{organizationSlug}-{organizationSlugPostfix}";
    }

    /// <summary>
    /// The issue's own page, e.g. "/organizations/acme-a1b2/issues/SPA-42".
    /// </summary>
    public static string Issue(string organizationSlug, string organizationSlugPostfix, IssueKey key)
    {
        return $"/organizations/{OrganizationKey(organizationSlug, organizationSlugPostfix)}/issues/{key}";
    }

    /// <summary>
    /// The space's backlog, e.g. "/organizations/acme-a1b2/spaces/SPA/backlog".
    /// </summary>
    public static string SpaceBacklog(string organizationSlug, string organizationSlugPostfix, string spaceKey)
    {
        return $"/organizations/{OrganizationKey(organizationSlug, organizationSlugPostfix)}/spaces/{spaceKey}/backlog";
    }
}
