namespace ThreeCommerce.Payments.Domain;

/// <summary>
/// A provider whose success webhook does not carry its processing fee (Stripe: the fee lives on the charge's balance
/// transaction) and so must be read back when the sale is booked (audit money F24). Optional seam beside
/// <see cref="IPaymentProvider"/>; adapters whose webhook already carries the fee do not implement it.
/// Fee policy: the fee is booked ONCE with the sale (Dr <c>expense.{provider}_fees</c> / Cr cash). A refund does NOT
/// reverse it — Stripe keeps the fee on a refunded payment — so refunds never touch the fee lines.
/// </summary>
public interface IProcessingFeeProvider
{
    /// <summary>The fee (integer minor units, 0 when the provider charges none) taken on the settled payment intent.</summary>
    public Task<long> GetProcessingFeeAsync(string paymentIntentId, CancellationToken ct);
}
