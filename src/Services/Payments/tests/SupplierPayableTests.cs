using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;

namespace ThreeCommerce.Payments.Tests;

public class SupplierPayableTests
{
    [Fact]
    public void Supplier_bank_account_requires_approval_before_payout_instruction()
    {
        var bank = NewBankAccount();

        Assert.Throws<SupplierPayableRuleException>(() => PayoutInstruction.Create(bank, PayoutCadence.Weekly, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Supplier_bank_account_approval_requires_reason()
    {
        var bank = NewBankAccount();

        Assert.Throws<SupplierPayableRuleException>(() => bank.Approve(Checker, " ", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Payout_instruction_uses_approved_bank_account_route()
    {
        var bank = NewBankAccount();
        bank.Approve(Checker, "verified by operator", DateTimeOffset.UtcNow);

        var instruction = PayoutInstruction.Create(bank, PayoutCadence.Fortnightly, DateTimeOffset.UtcNow);

        Assert.Equal(bank.TenantId, instruction.TenantId);
        Assert.Equal(bank.SupplierEntityId, instruction.SupplierEntityId);
        Assert.Equal(bank.Id, instruction.BankAccountId);
        Assert.True(instruction.Active);
    }

    [Fact]
    public void A_bank_account_is_never_approved_by_its_creator_or_its_last_editor()
    {
        var bank = NewBankAccount();
        Assert.Equal(Maker, bank.CreatedBy);
        Assert.Throws<FourEyesViolationException>(() => bank.Approve(Maker, "my own account", DateTimeOffset.UtcNow));

        // Another operator re-keys it: now neither the creator nor that editor may approve it — a third person does.
        var editor = Guid.CreateVersion7();
        bank.UpdateDetails("Supplier Pty Ltd", "AU", "***-456", "******321", "vault:supplier-bank:456", editor);
        Assert.Equal(editor, bank.LastEditedBy);
        Assert.Throws<FourEyesViolationException>(() => bank.Approve(editor, "re-keyed it myself", DateTimeOffset.UtcNow));
        Assert.Throws<FourEyesViolationException>(() => bank.Approve(Maker, "my own account", DateTimeOffset.UtcNow));
        Assert.Equal(SupplierBankAccountState.PendingApproval, bank.State);

        bank.Approve(Checker, "verified with the supplier", DateTimeOffset.UtcNow);
        Assert.Equal(SupplierBankAccountState.Active, bank.State);
    }

    [Fact]
    public void Supplier_payable_policy_calculates_net_after_commission()
    {
        var policy = NewPolicy(commissionBps: 1_500);

        var payable = SupplierPayable.Create(policy.TenantId, policy.SupplierEntityId, Guid.CreateVersion7(), 10_000, "AUD", policy, DateTimeOffset.UtcNow);

        Assert.Equal(1_500, payable.CommissionMinor);
        Assert.Equal(8_500, payable.NetPayableMinor);
    }

    [Fact]
    public void Supplier_payable_rejects_cross_supplier_policy()
    {
        var policy = NewPolicy(commissionBps: 1_000);

        Assert.Throws<SupplierPayableRuleException>(() =>
            SupplierPayable.Create(policy.TenantId, Guid.CreateVersion7(), Guid.CreateVersion7(), 10_000, "AUD", policy, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Supplier_payable_posts_balanced_accrual_entry()
    {
        var policy = NewPolicy(commissionBps: 2_000);
        var payable = SupplierPayable.Create(policy.TenantId, policy.SupplierEntityId, Guid.CreateVersion7(), 10_000, "AUD", policy, DateTimeOffset.UtcNow);

        var entry = payable.ToAccrualEntry(DateTimeOffset.UtcNow);

        Assert.Equal(entry.Lines.Sum(l => l.DebitMinor), entry.Lines.Sum(l => l.CreditMinor));
        Assert.Contains(entry.Lines, l => l.AccountCode == Accounts.ExpenseCostOfGoodsSold && l.DebitMinor == 8_000);
        Assert.Contains(entry.Lines, l => l.AccountCode == Accounts.LiabilitySupplierPayable && l.CreditMinor == 8_000);
        // Every line must carry the entry's currency — a balance is keyed by (AccountCode, Currency), and
        // the Financials per-currency P&L filters COGS by line currency. An empty currency dropped COGS out
        // of the per-currency view while it still showed in the by-store column (the two disagreed).
        Assert.All(entry.Lines, l => Assert.Equal("AUD", l.Currency));
    }

    private static SupplierBankAccount NewBankAccount() =>
        SupplierBankAccount.Create(
            tenantId: Guid.CreateVersion7(),
            supplierEntityId: Guid.CreateVersion7(),
            accountName: "Supplier Pty Ltd",
            bankCountry: "AU",
            routingNumberMasked: "***-123",
            accountNumberMasked: "******789",
            accountTokenRef: "vault:supplier-bank:123",
            now: DateTimeOffset.UtcNow,
            createdBy: Maker);

    private static readonly Guid Maker = Guid.CreateVersion7();
    private static readonly Guid Checker = Guid.CreateVersion7();

    private static SupplierPayablePolicy NewPolicy(int commissionBps)
    {
        var tenantId = Guid.CreateVersion7();
        var supplierId = Guid.CreateVersion7();
        return new SupplierPayablePolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            SupplierEntityId = supplierId,
            CommissionBps = commissionBps,
            Cadence = PayoutCadence.Weekly,
        };
    }
}
