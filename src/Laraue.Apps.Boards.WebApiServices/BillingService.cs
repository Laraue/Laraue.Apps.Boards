using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.DataAccess.Extensions;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Core.Exceptions.Web;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Boards.WebApiServices;

public record GetBillingTransactionsRequest : IPaginatedRequest
{
    public OrganizationAuthData AuthData { get; set; }
    public required PaginationData Pagination { get; set; }
}

/// <summary>
/// A capped resource's total allowance, how much of it has been used, and how much is left.
/// <see cref="Remaining"/> isn't always just <see cref="Limit"/> minus <see cref="Used"/> - the
/// token bucket's <see cref="Remaining"/> is the full currently-spendable balance (plan tokens
/// plus any purchased top-ups), while <see cref="Used"/> only tracks spend against the plan's own
/// grant, since a purchased pack has no single "included" figure to count against.
/// </summary>
public sealed record LimitUsage
{
    public required long Limit { get; init; }
    public required long Used { get; init; }
    public required long Remaining { get; init; }
}

/// <summary>
/// Split personal/team rather than one flat shape with an always-nullable
/// <c>FreeTeamOrganizations</c> field, since a null there would otherwise mean two different
/// things depending on context (team org - not applicable at all, vs. personal org - genuinely
/// unlimited) with nothing in the shape itself to tell them apart. Mirrors how Billing's own
/// subscription rpc already discriminates <c>LaraueBoardsPersonalSubscription</c> vs.
/// <c>LaraueBoardsTeamSubscription</c>.
/// </summary>
[JsonDerivedType(typeof(PersonalBillingSummary), "personal")]
[JsonDerivedType(typeof(TeamBillingSummary), "team")]
public abstract record BillingSummary
{
    public required string SubscriptionCode { get; init; }

    /// <summary>
    /// Whether the caller can pay for the plan - only the organization's owner can.
    /// </summary>
    public required bool CanPay { get; init; }

    /// <summary>
    /// Null means unlimited - nothing to show.
    /// </summary>
    public required LimitUsage? IssuesPerMonth { get; init; }

    /// <summary>
    /// The tokens left in the plan (<see cref="LimitUsage.Remaining"/> is the plan's own tokens only).
    /// </summary>
    public required LimitUsage Tokens { get; init; }

    /// <summary>
    /// Tokens bought in packs, on top of the plan: spent after the plan's own.
    /// </summary>
    public required long PurchasedTokensCount { get; init; }

    /// <summary>
    /// When the purchased tokens that expire first run out. Null when there are none.
    /// </summary>
    public required DateTime? PurchasedTokensExpireAt { get; init; }

    /// <summary>
    /// How many of the purchased tokens expire at <see cref="PurchasedTokensExpireAt"/>.
    /// </summary>
    public required long PurchasedTokensExpiringCount { get; init; }

    /// <summary>
    /// When the current period of the plan ends. Null when it has no end.
    /// </summary>
    public required DateTime? PeriodEndsAt { get; init; }

    /// <summary>
    /// True when the plan's allowance starts over at <see cref="PeriodEndsAt"/> (a Free plan), false
    /// when the plan ends then (a paid one).
    /// </summary>
    public required bool PeriodResets { get; init; }

    public bool AutoRenews { get; init; }

    public BillingScheduledChange? ScheduledChange { get; init; }

    /// <summary>
    /// When the count of <see cref="IssuesPerMonth"/> starts over: the end of the rolling month of a Free
    /// plan, the start of the next calendar month for a paid one (whose limits are counted per calendar
    /// month, unlike its own period). Null when there is no issue limit.
    /// </summary>
    public required DateTime? IssuesResetAt { get; init; }

    /// <summary>
    /// The organization's file storage (BRD-340): what its uploads take and what its plan gives.
    /// </summary>
    public required StorageUsage Storage { get; init; }
}

/// <summary>
/// An organization's file storage. Over the quota is possible (a paid plan that ended leaves the files in place):
/// new uploads are refused until enough is deleted.
/// </summary>
public sealed record StorageUsage
{
    public required long UsedBytes { get; init; }

    /// <summary>
    /// The plan's storage plus the storage add-on's.
    /// </summary>
    public required long QuotaBytes { get; init; }

    /// <summary>
    /// The storage add-on the plan has, as Billing's tariffs endpoint lists it. Null for none.
    /// </summary>
    public required Guid? StorageAddonId { get; init; }
}

public sealed record PersonalBillingSummary : BillingSummary
{
    /// <summary>
    /// Null means the plan doesn't cap it.
    /// </summary>
    public required LimitUsage? FreeTeamOrganizations { get; init; }
}

public sealed record TeamBillingSummary : BillingSummary;

public sealed record BillingTransaction
{
    public required Guid Id { get; init; }
    public required TokenTransactionStatus Status { get; init; }
    public required TokenTransactionReason Reason { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime? FinishedAt { get; init; }
    public required long Delta { get; init; }
    public required string? Error { get; init; }
}

public sealed record ChangePlanRequest(Guid TariffId, Guid? StorageAddonId);

public sealed record SubscriptionManagementLink(string? Url);

public sealed record CreateCheckoutRequest
{
    /// <summary>
    /// What is being bought: a tariff or a token pack.
    /// </summary>
    public required BillingItemKind Kind { get; init; }

    /// <summary>
    /// The tariff id or the token pack id, as Billing's tariffs endpoint returns it.
    /// </summary>
    public required Guid ItemId { get; init; }

    /// <summary>
    /// ISO 4217 code the customer pays in, e.g. <c>RUB</c>.
    /// </summary>
    [Required]
    [StringLength(3, MinimumLength = 3)]
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// A storage add-on bought with the tariff, as Billing's tariffs endpoint lists it (BRD-341). Null for none:
    /// paying for the tariff without one removes the add-on the plan has.
    /// </summary>
    public Guid? StorageAddonId { get; init; }
}

/// <summary>
/// A started payment, or a refusal: <see cref="StorageOverLimit"/> is set (and nothing else) when the tariff and
/// add-on would give less storage than the organization already uses.
/// </summary>
public sealed record CheckoutDto
{
    public required Guid? PaymentId { get; init; }

    /// <summary>
    /// The address to send the customer to in order to pay.
    /// </summary>
    public required string? Url { get; init; }

    public required StorageOverLimit? StorageOverLimit { get; init; }
}

/// <summary>
/// How much the organization uses, how much the chosen tariff and add-on would give, and how much has to be deleted
/// first.
/// </summary>
public sealed record StorageOverLimit
{
    public required long UsedBytes { get; init; }
    public required long QuotaBytes { get; init; }
    public required long ExcessBytes { get; init; }
}

public sealed record TariffName
{
    public required string Name { get; init; }
}

public interface IBillingService
{
    /// <summary>
    /// Just the tariff's display name - kept separate from <see cref="GetSummary"/> (which already
    /// includes it as <c>SubscriptionCode</c>) for a caller that wants a cheap "your plan: X" label
    /// without paying for the balance/limit round trips <see cref="GetSummary"/> also does.
    /// </summary>
    Task<TariffName> GetTariffName(OrganizationAuthData authData, CancellationToken cancellationToken);

    /// <summary>
    /// Current plan and remaining token balance for the caller's organization - one round trip
    /// combining <see cref="IBillingSubscriptionClient"/> and <see cref="IBillingTokenClient"/>
    /// rather than making the frontend call two endpoints for one screen.
    /// </summary>
    Task<BillingSummary> GetSummary(OrganizationAuthData authData, CancellationToken cancellationToken);

    /// <summary>
    /// Paginated token transaction ledger - kept separate from <see cref="GetSummary"/> since it's
    /// a different shape of request (paginated) serving a different part of the UI (a history list
    /// vs. a one-shot balance card).
    /// </summary>
    Task<ShortPaginatedResult<BillingTransaction>> GetTransactions(
        GetBillingTransactionsRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Starts a payment for the caller's organization and returns where to send the customer. Only
    /// the organization's owner pays for it.
    /// </summary>
    Task<BillingPlanChange> ChangePlan(
        OrganizationAuthData authData, ChangePlanRequest request, bool preview, CancellationToken cancellationToken);

    Task<SubscriptionManagementLink> GetManagementLink(
        OrganizationAuthData authData, CancellationToken cancellationToken);

    Task<CheckoutDto> CreateCheckout(
        OrganizationAuthData authData,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken);
}

public class BillingService(
    IBillingSubscriptionClient subscriptionClient,
    IBillingTokenClient tokenClient,
    IIssuePeriodCountService issuePeriodCountService,
    IUsageLimitService usageLimitService,
    IBillingPaymentClient paymentClient,
    IAccessService accessService,
    IStorageQuotaService storageQuotaService,
    ILogger<BillingService> logger) : IBillingService
{
    public async Task<BillingPlanChange> ChangePlan(
        OrganizationAuthData authData,
        ChangePlanRequest request,
        bool preview,
        CancellationToken cancellationToken)
    {
        await EnsureCanPay(authData, cancellationToken);
        var usedBytes = await storageQuotaService.GetUsageBytes(authData.OrganizationId, cancellationToken);
        return await paymentClient.ChangePlanAsync(
            authData.OrganizationId,
            authData.UserId,
            request.TariffId,
            new BillingStorageCheckout(request.StorageAddonId, usedBytes),
            preview,
            cancellationToken);
    }

    public async Task<SubscriptionManagementLink> GetManagementLink(
        OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        await EnsureCanPay(authData, cancellationToken);
        var url = await paymentClient.GetManagementUrlAsync(
            authData.OrganizationId, authData.UserId, cancellationToken);
        return new SubscriptionManagementLink(url);
    }

    private async Task EnsureCanPay(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        if (!await accessService.IsOrganizationOwner(authData, cancellationToken))
        {
            throw new ForbiddenException(ErrorMessages.OnlyOrganizationOwnerCanPay);
        }
    }

    public async Task<CheckoutDto> CreateCheckout(
        OrganizationAuthData authData,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        if (!await accessService.IsOrganizationOwner(authData, cancellationToken))
        {
            logger.LogWarning(
                "User {UserId} tried to pay for organization {OrganizationId} but is not its owner",
                authData.UserId,
                authData.OrganizationId);

            throw new ForbiddenException(ErrorMessages.OnlyOrganizationOwnerCanPay);
        }

        // A tariff is checked against the storage already used, so nobody moves to less than they have.
        BillingStorageCheckout? storage = null;
        if (request.Kind == BillingItemKind.Subscription || request.StorageAddonId is not null)
        {
            var usedBytes = await storageQuotaService.GetUsageBytes(authData.OrganizationId, cancellationToken);
            storage = new BillingStorageCheckout(request.StorageAddonId, usedBytes);
        }

        logger.LogInformation(
            "Starting a payment: {Kind} {ItemId} with storage add-on {StorageAddonId} in {CurrencyCode} for organization {OrganizationId} by owner {UserId}, storage used {UsedBytes}",
            request.Kind,
            request.ItemId,
            request.StorageAddonId,
            request.CurrencyCode,
            authData.OrganizationId,
            authData.UserId,
            storage?.UsageBytes);

        BillingCheckout checkout;
        try
        {
            checkout = await paymentClient.CreateCheckoutAsync(
                authData.OrganizationId,
                authData.UserId,
                request.Kind,
                request.ItemId,
                request.CurrencyCode.ToUpperInvariant(),
                storage,
                cancellationToken);
        }
        catch (StorageOverLimitException ex)
        {
            logger.LogInformation(
                "Payment for organization {OrganizationId} refused: {UsedBytes} bytes used, the checkout gives {QuotaBytes}",
                authData.OrganizationId,
                ex.UsageBytes,
                ex.QuotaBytes);

            return new CheckoutDto
            {
                PaymentId = null,
                Url = null,
                StorageOverLimit = new StorageOverLimit
                {
                    UsedBytes = ex.UsageBytes,
                    QuotaBytes = ex.QuotaBytes,
                    ExcessBytes = ex.UsageBytes - ex.QuotaBytes,
                },
            };
        }

        logger.LogInformation(
            "Payment {PaymentId} started for organization {OrganizationId}",
            checkout.PaymentId,
            authData.OrganizationId);

        return new CheckoutDto { PaymentId = checkout.PaymentId, Url = checkout.Url, StorageOverLimit = null };
    }

    public async Task<TariffName> GetTariffName(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        var name = await subscriptionClient.GetTariffNameAsync(
            authData.OrganizationId, authData.UserId, cancellationToken);

        return new TariffName { Name = name };
    }

    public async Task<BillingSummary> GetSummary(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        var subscription = await subscriptionClient.GetActiveSubscriptionAsync(
            authData.OrganizationId, authData.UserId, cancellationToken);

        var balance = await tokenClient.GetBalanceAsync(
            authData.OrganizationId, authData.UserId, cancellationToken);

        var canPay = await accessService.IsOrganizationOwner(authData, cancellationToken);

        var storage = new StorageUsage
        {
            UsedBytes = await storageQuotaService.GetUsageBytes(authData.OrganizationId, cancellationToken),
            QuotaBytes = subscription.StorageQuotaBytes,
            StorageAddonId = subscription.StorageAddonId,
        };

        LimitUsage? issuesPerMonth = null;
        if (subscription.LimitIssuesPerMonth is { } issuesLimit)
        {
            // Counted in the period Billing reports for the plan, the same one the limit is checked in.
            var issuesUsed = await issuePeriodCountService.GetCount(
                authData.OrganizationId, subscription.LimitPeriodStartedAt, cancellationToken);

            issuesPerMonth = new LimitUsage
            {
                Limit = issuesLimit,
                Used = issuesUsed,
                Remaining = Math.Max(0, issuesLimit - issuesUsed),
            };
        }

        // What is left of the plan's own allowance: a paid plan's tokens are in the subscription bucket,
        // a Free plan's monthly allowance in the free one (its subscription bucket stays empty), so both
        // count. Purchased packs are not part of the plan: they are reported on their own, so the
        // remaining tokens always agree with the used ones.
        var planTokensLeft = balance.SubscriptionTokensCount + balance.FreeTokensCount;
        var tokensUsed = Math.Max(0, subscription.IncludedTokensCount - planTokensLeft);

        // A Free plan counts issues in its rolling month, a paid one in the calendar month.
        DateTime? issuesResetAt = subscription.LimitIssuesPerMonth is null
            ? null
            : subscription.PeriodResets
                ? subscription.PeriodEndsAt
                : subscription.LimitPeriodStartedAt.AddMonths(1);

        var tokens = new LimitUsage
        {
            Limit = subscription.IncludedTokensCount,
            Used = tokensUsed,
            Remaining = planTokensLeft,
        };

        if (!subscription.IsPersonal)
        {
            return new TeamBillingSummary
            {
                SubscriptionCode = subscription.Code,
                CanPay = canPay,
                IssuesPerMonth = issuesPerMonth,
                Tokens = tokens,
                PurchasedTokensCount = balance.PurchasedTokensCount,
                PurchasedTokensExpireAt = balance.PurchasedTokensExpireAt,
                PurchasedTokensExpiringCount = balance.PurchasedTokensExpiringCount,
                PeriodEndsAt = subscription.PeriodEndsAt,
                PeriodResets = subscription.PeriodResets,
                AutoRenews = subscription.AutoRenews,
                ScheduledChange = subscription.ScheduledChange,
                IssuesResetAt = issuesResetAt,
                Storage = storage,
            };
        }

        LimitUsage? freeTeamOrganizations = null;
        if (subscription.LimitFreeTeamOrganizationsCount is { } organizationsLimit)
        {
            var organizationsUsed = await usageLimitService.GetOwnedTeamOrganizationsCountAsync(
                authData.UserId, cancellationToken);

            freeTeamOrganizations = new LimitUsage
            {
                Limit = organizationsLimit,
                Used = organizationsUsed,
                Remaining = Math.Max(0, organizationsLimit - organizationsUsed),
            };
        }

        return new PersonalBillingSummary
        {
            SubscriptionCode = subscription.Code,
            CanPay = canPay,
            IssuesPerMonth = issuesPerMonth,
            Tokens = tokens,
            PurchasedTokensCount = balance.PurchasedTokensCount,
            PurchasedTokensExpireAt = balance.PurchasedTokensExpireAt,
            PurchasedTokensExpiringCount = balance.PurchasedTokensExpiringCount,
            PeriodEndsAt = subscription.PeriodEndsAt,
            PeriodResets = subscription.PeriodResets,
            AutoRenews = subscription.AutoRenews,
            ScheduledChange = subscription.ScheduledChange,
            IssuesResetAt = issuesResetAt,
            Storage = storage,
            FreeTeamOrganizations = freeTeamOrganizations,
        };
    }

    public async Task<ShortPaginatedResult<BillingTransaction>> GetTransactions(
        GetBillingTransactionsRequest request,
        CancellationToken cancellationToken)
    {
        var page = await tokenClient.GetTransactionsAsync(
            request.AuthData.OrganizationId,
            request.AuthData.UserId,
            request.Pagination,
            cancellationToken);

        return page.MapTo(item => new BillingTransaction
        {
            Id = item.Id,
            Status = item.Status,
            Reason = item.Reason,
            CreatedAt = item.CreatedAt,
            FinishedAt = item.FinishedAt,
            Delta = item.Delta,
            Error = item.Error,
        });
    }
}
