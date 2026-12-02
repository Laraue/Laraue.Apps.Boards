namespace Laraue.Apps.Boards.Services.Billing;

/// <summary>
/// Stands in for <see cref="BillingPaymentClient"/> when running locally without a live Billing
/// instance (see "MockExternalServices" in <c>WebApplicationBuilderExtensions.AddCoreServices</c>).
/// Returns a made-up checkout address, nothing is charged.
/// </summary>
public class FakeBillingPaymentClient : IBillingPaymentClient
{
    public Task<BillingPlanChange> ChangePlanAsync(
        long organizationId, Guid userId, Guid tariffId, BillingStorageCheckout storage,
        bool preview, CancellationToken cancellationToken)
        => Task.FromResult(new BillingPlanChange(
            Laraue.Apps.Billing.Internal.Contracts.SubscriptionChangeOutcome.Refused,
            0,
            string.Empty,
            null,
            Laraue.Apps.Billing.Internal.Contracts.SubscriptionChangeRefusal.NoRenewingPlan,
            null));

    public Task<string?> GetManagementUrlAsync(long organizationId, Guid userId, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

    public Task<BillingCheckout> CreateCheckoutAsync(
        long organizationId,
        Guid userId,
        BillingItemKind kind,
        Guid itemId,
        string currencyCode,
        BillingStorageCheckout? storage,
        CancellationToken cancellationToken)
    {
        var paymentId = Guid.NewGuid();

        return Task.FromResult(new BillingCheckout(
            paymentId,
            $"https://localhost/fake-checkout?paymentId={paymentId}&item={itemId}&currency={currencyCode}"));
    }
}
