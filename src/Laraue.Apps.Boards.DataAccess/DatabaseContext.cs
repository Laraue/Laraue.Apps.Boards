using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Telegram.NET.Interceptors.EFCore;
using Laraue.Telegram.NET.UpdatesQueue.EFCore;
using Laraue.Telegram.NET.UpdatesQueue.EFCore.DataAccess;
using Microsoft.EntityFrameworkCore;
using Attribute = Laraue.Apps.Boards.DataAccess.Models.Attribute;
using File = Laraue.Apps.Boards.DataAccess.Models.File;

namespace Laraue.Apps.Boards.DataAccess;

public class DatabaseContext : DbContext, IUpdatesQueueDbContext, IInterceptorsDbContext<Guid>
{
    public DatabaseContext(DbContextOptions options) 
        : base(options)
    {
    }
    
    public DbSet<Attachment> Attachments { get; set; }
    public DbSet<User> Users { get; init; }
    public DbSet<UserOnboarding> UserOnboardings { get; init; }
    public DbSet<UserBotMessage> UserBotMessages { get; init; }
    public DbSet<UserOrganizationPreferences> UserOrganizationPreferences { get; init; }
    public DbSet<Issue> Issues { get; init; }
    public DbSet<IssueAttachment> IssueAttachments { get; init; }
    public DbSet<OrganizationLog> OrganizationLogs { get; init; }
    public DbSet<OrganizationLogItem> OrganizationLogItems { get; init; }
    public DbSet<IssueNumber> IssueNumbers { get; init; }
    public DbSet<IssueComment> IssueComments { get; init; }
    public DbSet<IssueCommentAttachment> IssueCommentsAttachments { get; init; }
    public DbSet<Epic> Epics { get; init; }
    public DbSet<Space> Spaces { get; init; }
    public DbSet<File> Files { get; init; }
    public DbSet<SpaceCounter> SpaceCounters { get; init; }
    public DbSet<IssuePeriodCount> IssuePeriodCounts { get; init; }
    public DbSet<DirectSpacePermission> DirectSpacePermissions { get; init; }
    public DbSet<Organization> Organizations { get; init; }
    public DbSet<OrganizationUser> OrganizationUsers { get; init; }
    public DbSet<Retro> Retros { get; init; }
    public DbSet<RetroSection> RetroSections { get; init; }
    public DbSet<RetroCard> RetroCards { get; init; }
    public DbSet<RetroCardGroup> RetroCardGroups { get; init; }
    public DbSet<RetroCardVote> RetroCardVotes { get; init; }
    public DbSet<RetroParticipant> RetroParticipants { get; init; }
    public DbSet<Status> Statuses { get; init; }
    public DbSet<TelegramFile> TelegramFiles { get; init; }
    public DbSet<StorageFile> StorageFiles { get; init; }
    public DbSet<StorageReferenceOperation> StorageReferenceOperations { get; init; }
    public DbSet<TelegramMessage> TelegramMessages { get; init; }
    public DbSet<TelegramMediaGroup> TelegramMediaGroups { get; init; }
    public DbSet<LinkedTelegramChat> LinkedTelegramChats { get; init; }
    public DbSet<ApiKey> ApiKeys { get; init; }
    public DbSet<IssueAgentRun> IssueAgentRuns { get; init; }
    public DbSet<IssueLink> IssueLinks { get; init; }
    public DbSet<IssueOnboardingHint> IssueOnboardingHints { get; init; }
    public DbSet<AgentSignInRequest> AgentSignInRequests { get; init; }
    public DbSet<OAuthAuthorizationRequest> OAuthAuthorizationRequests { get; init; }
    public DbSet<SpaceLink> SpaceLinks { get; init; }
    
    public DbSet<Attribute> Attributes { get; set; }
    public DbSet<AttributeListValue> AttributeListValues { get; set; }
    public DbSet<SpaceAttributeSetting> SpaceAttributeSettings { get; init; }
    public DbSet<EpicAttributeSetting> EpicAttributeSettings { get; init; }
    public DbSet<IssueAttributeListValue> IssueAttributeListValues { get; set; }
    public DbSet<IssueAttributeTextValue> IssueAttributeTextValues { get; set; }
    public DbSet<IssueAttributeIntegerValue> IssueAttributeIntegerValues { get; set; }
    public DbSet<IssueAttributeDecimalValue> IssueAttributeDecimalValues { get; set; }
    public DbSet<IssueAttributeDateValue> IssueAttributeDateValues { get; set; }
    public DbSet<IssueAttributeDateTimeValue> IssueAttributeDateTimeValues { get; set; }

    public DbSet<Update> Updates { get; set; }
    public DbSet<FailedUpdate> FailedUpdates { get; set; }
    public DbSet<InterceptorStateModel<Guid>> InterceptorState { get; set; }
    
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("uuid-ossp");
        modelBuilder.HasPostgresExtension("pg_trgm");
        
        modelBuilder.Entity<Issue>(entity =>
        {
            entity
                .HasIndex(x => x.Content)
                .HasMethod("gin")
                .HasOperators("gin_trgm_ops");

            entity
                .HasIndex(x => x.Title)
                .HasMethod("gin")
                .HasOperators("gin_trgm_ops");

            entity.HasIndex(x => x.AssigneeId);

            entity
                .HasOne(x => x.CreatedByApiKey)
                .WithMany()
                .HasForeignKey(x => x.CreatedByApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.Property(x => x.LexoRank)
                .HasMaxLength(34)
                .IsFixedLength()
                .UseCollation("C")
                .IsRequired();

            entity.HasIndex(x => x.LexoRank);

            // Deleting the user who deleted an issue must not be blocked by, or wipe out, the
            // issue's own audit trail - the issue stays and simply loses that attribution.
            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<IssueLink>(entity =>
        {
            // One link per pair of issues, whatever its type and direction, is the unique expression
            // index Constraints.IssueLinkPairIndexName, created by raw SQL in the AddIssueLinks migration.
            // The foreign key indexes cover reading an issue's links from either side.
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_issue_links_not_self", "source_issue_id <> target_issue_id");

                // RelatesTo is symmetric and stored once: the lower id is always the source.
                table.HasCheckConstraint(
                    "ck_issue_links_relates_to_ordered",
                    $"type <> {(int)IssueLinkType.RelatesTo} OR source_issue_id < target_issue_id");
            });
        });

        modelBuilder.Entity<IssueNumber>(entity =>
        {
            entity.HasKey(x => x.IssueId);
            
            entity
                .HasIndex(x => new { x.SpaceId, x.Number })
                .IsUnique();
        });
        
        modelBuilder.Entity<SpaceAttributeSetting>(entity =>
        {
            entity.HasKey(x => new { x.SpaceId, x.AttributeId });
            entity.HasIndex(x => x.AttributeId);
        });

        modelBuilder.Entity<EpicAttributeSetting>(entity =>
        {
            entity.HasKey(x => new { x.EpicId, x.AttributeId });
            entity.HasIndex(x => x.AttributeId);
        });

        modelBuilder.Entity<IssueAttributeTextValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId, });
            entity
                .HasIndex(x => x.Value)
                .HasMethod("gin")
                .HasOperators("gin_trgm_ops");
        });
        
        modelBuilder.Entity<IssueAttributeListValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId });
            entity.HasIndex(x => x.AttributeListValueId);
        });

        modelBuilder.Entity<IssueAttributeIntegerValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId, });
            entity.HasIndex(x => x.Value);
        });

        modelBuilder.Entity<IssueAttributeDecimalValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId, });
            entity.Property(x => x.Value).HasPrecision(18, 4);
            entity.HasIndex(x => x.Value);
        });

        modelBuilder.Entity<IssueAttributeDateValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId, });
            entity.HasIndex(x => x.Value);
        });

        modelBuilder.Entity<IssueAttributeDateTimeValue>(entity =>
        {
            entity.HasKey(x => new { x.IssueId, x.AttributeId, });
            entity.HasIndex(x => x.Value);
        });
        
        modelBuilder.Entity<Space>(entity =>
        {
            // Filtered so a soft-deleted space's key can be reused - a hard unique index would
            // otherwise permanently reserve it.
            entity
                .HasIndex(x => new { x.OrganizationId, x.Key })
                .IsUnique()
                .HasDatabaseName(Constraints.SpaceKeyIndexName)
                .HasFilter("deleted_at IS NULL");

            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Epic>(entity =>
        {
            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Status>(entity =>
        {
            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SpaceCounter>(entity =>
        {
            entity.HasKey(x => x.SpaceId);
        });

        modelBuilder.Entity<IssuePeriodCount>(entity =>
        {
            entity.HasKey(x => new { x.OrganizationId, x.PeriodStartedAt });
        });
        
        modelBuilder.Entity<TelegramMediaGroup>(entity =>
        {
            entity
                .HasIndex(x => x.ExternalId)
                .IsUnique();
        });
        
        modelBuilder.Entity<TelegramMessage>(entity =>
        {
            entity
                .HasIndex(x => new { x.ExternalMessageId, x.ExternalChatId })
                .IsUnique();

            entity.HasIndex(x => x.SkippedFileUniqueId);
        });
        
        modelBuilder.Entity<UserOnboarding>(entity =>
        {
            entity.HasKey(x => new { x.UserId, x.OnboardingId });
        });

        modelBuilder.Entity<IssueOnboardingHint>(entity =>
        {
            // At most one hint per issue; the key also serves the metrics' join from the issue.
            entity.HasKey(x => x.IssueId);
            entity.Property(x => x.IssueId).ValueGeneratedNever();
            entity.HasOne(x => x.Issue)
                .WithOne()
                .HasForeignKey<IssueOnboardingHint>(x => x.IssueId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserBotMessage>(entity =>
        {
            // One message of each kind per user; a second insert is a duplicate send and is refused.
            entity.HasKey(x => new { x.UserId, x.Kind });
            // boards_bot_messages_in_window reads messages sent in the last 1/7/30 days.
            entity.HasIndex(x => x.SentAt);
        });
        
        modelBuilder.Entity<UserOrganizationPreferences>(entity =>
        {
            entity.HasKey(x => new { x.OrganizationId, x.UserId });
        });
        
        modelBuilder.Entity<Organization>(entity =>
        {
            entity
                .HasIndex(x => new { x.OwnerId, x.Type })
                .HasFilter("type = 1")
                .IsUnique();
            
            entity
                .HasIndex(x => x.JoinCode)
                .IsUnique();
            
            entity
                .HasIndex(x => new { x.SlugPostfix, x.Slug })
                .IsUnique();

            entity
                .HasIndex(x => x.BillingId)
                .IsUnique();

            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity
                .HasIndex(x => x.KeyHash)
                .IsUnique();

            entity.HasIndex(x => new { x.OrganizationId, x.CreatedByUserId });
        });

        modelBuilder.Entity<IssueAgentRun>(entity =>
        {
            // The race-free "one open run per issue" check: a second Ready/Working row for the same
            // issue is a unique violation.
            entity
                .HasIndex(x => x.IssueId)
                .IsUnique()
                .HasDatabaseName(Constraints.OpenAgentRunIndexName)
                .HasFilter($"state IN ({(int)AgentRunState.Ready}, {(int)AgentRunState.Working})");

            // The latest run of an issue, and the runs of an issue in order.
            entity.HasIndex(x => new { x.IssueId, x.Id });

            entity.HasIndex(x => x.State);

            // Revoking (deleting) the runner's key must not lose the run - it only loses that attribution.
            entity
                .HasOne(x => x.ClaimedByApiKey)
                .WithMany()
                .HasForeignKey(x => x.ClaimedByApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SpaceLink>(entity =>
        {
            // A URL once per space; a second one is detected by the violation itself.
            entity
                .HasIndex(x => new { x.SpaceId, x.Url })
                .IsUnique()
                .HasDatabaseName(Constraints.SpaceLinkUrlIndexName);
        });

        modelBuilder.Entity<AgentSignInRequest>(entity =>
        {
            entity
                .HasIndex(x => x.DeviceCodeHash)
                .IsUnique();

            // Unique for good, not only among pending requests: there's no cleanup of old rows, and the Allow page
            // looks a request up by this code alone.
            entity
                .HasIndex(x => x.UserCode)
                .IsUnique();

            // Deleting the issued key keeps the request - it only loses the link.
            entity
                .HasOne(x => x.ApiKey)
                .WithMany()
                .HasForeignKey(x => x.ApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);

            entity
                .HasOne(x => x.ReplacesApiKey)
                .WithMany()
                .HasForeignKey(x => x.ReplacesApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<OAuthAuthorizationRequest>(entity =>
        {
            // The snake case convention would split "OAuth" into "o_auth".
            entity.ToTable("oauth_authorization_requests");

            // The token request finds the request by its code; set only on Allow.
            entity
                .HasIndex(x => x.CodeHash)
                .IsUnique()
                .HasFilter("code_hash IS NOT NULL");

            // Connecting a client again finds the key it got before for the same person and organization.
            entity
                .HasIndex(x => new { x.OrganizationId, x.UserId, x.ClientId })
                .HasFilter("api_key_id IS NOT NULL");

            // Deleting the issued key keeps the request - it only loses the link.
            entity
                .HasOne(x => x.ApiKey)
                .WithMany()
                .HasForeignKey(x => x.ApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Retro>(entity =>
        {
            entity
                .HasIndex(x => new { x.OrganizationId, x.CreatedAt })
                .IsDescending(false, true);
        });

        modelBuilder.Entity<RetroSection>(entity =>
        {
            entity
                .HasIndex(x => new { x.RetroId, x.SortOrder })
                .IsUnique();
        });

        modelBuilder.Entity<RetroCard>(entity =>
        {
            // Removing a person must not be blocked by an action they were once given; the action
            // stays and simply loses its owner.
            entity
                .HasOne(x => x.Assignee)
                .WithMany()
                .HasForeignKey(x => x.AssigneeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RetroCardGroup>(entity =>
        {
            entity.HasIndex(x => x.RetroId);

            // Ungrouping is just deleting the group - the notes stay, they only lose the pointer.
            entity
                .HasMany(x => x.Cards)
                .WithOne(x => x.Group!)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RetroCardVote>(entity =>
        {
            entity.HasKey(x => new { x.CardId, x.UserId });
        });

        modelBuilder.Entity<RetroParticipant>(entity =>
        {
            entity.HasKey(x => new { x.RetroId, x.UserId });
        });
        
        modelBuilder.Entity<User>(builder =>
        {
            builder.HasIndex(x => x.TelegramId).IsUnique();
            builder.HasIndex(x => x.GoogleSubject).IsUnique();
            builder
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        
        modelBuilder.Entity<StorageFile>(builder =>
        {
            builder.HasIndex(x => x.FileId).IsUnique();
        });

        modelBuilder.Entity<StorageReferenceOperation>(builder =>
        {
            // StorageReferenceOperationsSender: the ones due now.
            builder.HasIndex(x => x.NextAttemptAt);
        });

        modelBuilder.Entity<IssueAttachment>(builder =>
        {
            builder.HasKey(x => new { x.IssueId, x.AttachmentId });
        });
        
        modelBuilder.Entity<IssueCommentAttachment>(builder =>
        {
            builder.HasKey(x => new { x.CommentId, x.AttachmentId });
        });

        modelBuilder.Entity<IssueComment>(entity =>
        {
            entity
                .HasOne(x => x.DeletedByUser)
                .WithMany()
                .HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<OrganizationLog>(builder =>
        {
            builder
                .HasIndex(x => new { x.OrganizationId, x.CreatedAt })
                .IsDescending(false, true);

            builder
                .HasIndex(x => new { x.EntityId, x.EntityType })
                .IsDescending(false, true);

            builder
                .HasIndex(x => new { x.OrganizationId, x.OwnerId, x.CreatedAt })
                .IsDescending(false, false, true);

            builder
                .HasOne(x => x.ApiKey)
                .WithMany()
                .HasForeignKey(x => x.ApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        
        modelBuilder.Entity<LinkedTelegramChat>(entity =>
        {
            entity
                .HasIndex(x => x.ExternalChatId)
                .IsUnique();

            entity.HasIndex(x => x.LinkedAt);
            entity.HasIndex(x => x.UnlinkedAt);
        });
    }
}
