using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.DataAccess.Enums;

namespace Laraue.Apps.Boards.DataAccess.Models;

/// <summary>
/// Space is the direct alternative of Jira Space (ex Project).
/// </summary>
public class Space
{
    public long Id { get; set; }
    
    [MaxLength(128)]
    public required string Name { get; set; }
    
    [MaxLength(7)]
    public required string Color { get; set; }
    
    [MaxLength(3)]
    public required string Key { get; set; }

    /// <summary>
    /// The icon the interface shows for the space (BRD-425), from the set shared with attributes. Spaces created
    /// before the icon could be chosen have <see cref="AppIcon.Stack"/>.
    /// </summary>
    public AppIcon Icon { get; set; } = AppIcon.Stack;

    /// <summary>
    /// Markdown overview of the space - what it is, how its work is organized - for people on the space page and for the
    /// agent as context (BRD-312). Its parts (repositories, docs, ...) are <see cref="Links"/>.
    /// </summary>
    [MaxLength(Constraints.MaxSpaceDescriptionLength)]
    public string? Description { get; set; }
    
    public Guid CreatorId { get; set; }
    public User? Creator { get; set; }
    
    public long OrganizationId { get; set; }
    public Organization? Organization { get; set; }
    
    /// <summary>
    /// Epic creation date.
    /// </summary>
    public DateTime CreatedAt { get; set; }
    
    /// <summary>
    /// Epic attribute update date.
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// UTC timestamp the space was soft-deleted at, or null if it is active.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// The user who soft-deleted the space, if any.
    /// </summary>
    public Guid? DeletedByUserId { get; set; }
    public User? DeletedByUser { get; set; }

    /// <summary>
    /// Epics linked to the space.
    /// </summary>
    public IList<Epic>? Epics { get; set; }
    public IList<DirectSpacePermission>? Users { get; set; }

    public IList<SpaceLink>? Links { get; set; }
}