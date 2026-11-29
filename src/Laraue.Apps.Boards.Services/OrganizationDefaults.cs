using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Identity;
using Laraue.Apps.Boards.Services.Members;

namespace Laraue.Apps.Boards.Services;

public class OrganizationDefaults
{
    public static Organization GetNewOrganizationEntity(
        Guid userId,
        string slug,
        string organizationName,
        string organizationColor,
        DateTime timestamp,
        bool isPersonal,
        MemberProfile ownerProfile)
    {
        var organizationUser = new OrganizationUser
        {
            CanRead = true,
            CanManageRetros = !isPersonal,
            CanCreateSpaces = true,
            CanUpdateSpaces = true,
            CanDeleteSpaces = true,
            CanCreateEpics = true,
            CanDeleteEpics = true,
            CanUpdateEpics = true,
            CanCreateIssues = true,
            CanUpdateIssues = true,
            CanDeleteIssues = true,
            AdminAccessLevel = isPersonal
                ? AdminAccessLevel.UpdateOrganization
                  | AdminAccessLevel.MassMove
                  | AdminAccessLevel.ManageAttributes
                  | AdminAccessLevel.LinkChats
                : AdminAccessLevel.All,
            UserId = userId,
            DisplayName = ownerProfile.DisplayName,
            Initials = ownerProfile.Initials,
            Color = ownerProfile.Color,
        };
        
        return new Organization
        {
            OwnerId = userId,
            BillingId = isPersonal ? null : Guid.NewGuid(),
            Name = organizationName,
            Color = organizationColor,
            CreatedAt = timestamp,
            UpdatedAt = timestamp,
            Type = isPersonal ? OrganizationType.Personal : OrganizationType.Organization,
            JoinCode = isPersonal ? null : StringGenerator.GenerateJoinCode(),
            SlugPostfix = StringGenerator.GenerateOrganizationPostfix(),
            Slug = slug,
            Users = new List<OrganizationUser> { organizationUser },
            Spaces = new List<Space>
            {
                new()
                {
                    Name = "Default Space",
                    Color = Palette.RandomColor(),
                    CreatedAt = timestamp,
                    UpdatedAt = timestamp,
                    Key = "DEF",
                    CreatorId = userId,
                    Epics = new List<Epic> { GetNewBacklogEpicEntity(userId, timestamp) },
                }
            }
        };
    }

    public static Epic GetNewBacklogEpicEntity(
        Guid userId,
        DateTime timestamp)
    {
        return new()
        {
            Name = "Backlog",
            Color = Palette.DefaultBacklogColor,
            CreatedAt = timestamp,
            TouchedAt = timestamp,
            UpdatedAt = timestamp,
            UserId = userId,
            IsDefault = true,
            Statuses = new List<Laraue.Apps.Boards.DataAccess.Models.Status>()
            {
                GetNewStatusEntity(),
            }
        };
    }

    public static Laraue.Apps.Boards.DataAccess.Models.Status GetNewStatusEntity()
    {
        return new()
        {
            Name = "New",
            Color = Palette.RandomColor(),
            SortOrder = 0,
            Category = StatusCategory.Created,
        };
    }

    /// <summary>
    /// A personal organization's slug from the Telegram username or the email's local part, made to follow
    /// <see cref="OrganizationSlug"/> (BRD-391).
    /// </summary>
    public static string GetPersonalOrganizationSlug(string? name)
    {
        return OrganizationSlug.FromName(name);
    }
    
    public static string GetPersonalOrganizationName(string? languageCode)
    {
        return languageCode == "ru" ? "Личное" : "Personal"; // TODO - move to lang files
    }
}
