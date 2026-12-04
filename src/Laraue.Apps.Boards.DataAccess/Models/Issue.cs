using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.DataAccess.Enums;

namespace Laraue.Apps.Boards.DataAccess.Models;

public class Issue
{
    public long Id { get; set; }

    /// <summary>
    /// Short issue title. Derived from the content's first line unless <see cref="IsTitleSetExplicitly"/>.
    /// </summary>
    [MaxLength(Constraints.MaxTitleLength)]
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// True when the user set the title by hand, so content edits don't recompute it.
    /// </summary>
    public bool IsTitleSetExplicitly { get; set; }
    
    /// <summary>
    /// Message content.
    /// </summary>
    [MaxLength(Constraints.MaxContentLength)]
    public string? Content { get; set; }
    
    /// <summary>
    /// Issue creation date.
    /// </summary>
    public DateTime CreatedAt { get; set; }
    
    /// <summary>
    /// Issue update date.
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// UTC timestamp the issue was soft-deleted at, or null if it is active.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// The user who soft-deleted the issue, if any.
    /// </summary>
    public Guid? DeletedByUserId { get; set; }
    public User? DeletedByUser { get; set; }

    /// <summary>
    /// The user which created the issue.
    /// </summary>
    public Guid OwnerId { get; set; }
    public User? Owner { get; set; }
    
    /// <summary>
    /// The user issue was assigned to
    /// </summary>
    public Guid AssigneeId { get; set; }
    public User? Assignee { get; set; }

    /// <summary>
    /// Actual message status.
    /// </summary>
    public long StatusId { get; set; }
    public Status? Status { get; set; }
    
    public TelegramMessage? TelegramMessage { get; set; }
    public long? TelegramMessageId { get; set; }

    /// <summary>
    /// How the issue was created. Stored so lists and boards don't read history for it.
    /// </summary>
    public IssueCreatedVia CreatedVia { get; set; }

    /// <summary>
    /// The API key the issue was created with (<see cref="IssueCreatedVia.Mcp"/> or <see cref="IssueCreatedVia.Agent"/>),
    /// so lists can name it without reading history. Null for other issues, or when the key was deleted.
    /// </summary>
    public Guid? CreatedByApiKeyId { get; set; }
    public ApiKey? CreatedByApiKey { get; set; }

    /// <summary>
    /// Which hint card it is, for an issue created as <see cref="IssueCreatedVia.Onboarding"/> (BRD-398). Null for
    /// every other issue.
    /// </summary>
    public OnboardingHint? OnboardingHint { get; set; }

    /// <summary>
    /// The field used for sorting
    /// </summary>
    public required string LexoRank { get; set; }
    
    public IssueNumber? IssueNumber { get; set; }
    public List<IssueAttributeTextValue>? TextAttributes { get; set; }
    public List<IssueAttributeListValue>? ListAttributes { get; set; }
    public List<IssueAttributeIntegerValue>? IntegerAttributes { get; set; }
    public List<IssueAttributeDecimalValue>? DecimalAttributes { get; set; }
    public List<IssueAttributeDateValue>? DateAttributes { get; set; }
    public List<IssueAttributeDateTimeValue>? DateTimeAttributes { get; set; }
    public List<IssueAttachment>? IssueAttachments { get; set; }
    public List<IssueComment>? IssueComments { get; set; }
    public List<IssueAgentRun>? AgentRuns { get; set; }
}