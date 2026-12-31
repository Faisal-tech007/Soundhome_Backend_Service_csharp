namespace SoundHome.Accounts;

public enum PayoutResult { Paid, Failed, StillProcessing }

/// <summary>
/// The payment company. Connecting a real one means implementing this, and adding a webhook that checks the
/// company's signature and then calls <see cref="Checkouts.Fulfil"/>.
/// </summary>
public interface IPaymentProvider
{
    bool IsSandbox { get; }

    /// <summary>The page where the fan pays, or null in the sandbox.</summary>
    Task<string?> CreatePaymentPage(Guid checkoutId, string email, long amountKobo, string description);

    /// <summary>Called again until it returns Paid or Failed, so it must use the withdrawal ID as the provider's idempotency reference.</summary>
    Task<PayoutResult> SendPayout(Guid withdrawalId, long amountKobo, string bankCode, string accountNumber, string accountName);
}

/// <summary>Stand-in that moves no money. Payouts to account number 0000000000 fail, to try that path.</summary>
public sealed class SandboxPayments : IPaymentProvider
{
    public bool IsSandbox => true;

    public Task<string?> CreatePaymentPage(Guid checkoutId, string email, long amountKobo, string description) => Task.FromResult<string?>(null);

    public Task<PayoutResult> SendPayout(Guid withdrawalId, long amountKobo, string bankCode, string accountNumber, string accountName) =>
        Task.FromResult(accountNumber == "0000000000" ? PayoutResult.Failed : PayoutResult.Paid);
}
