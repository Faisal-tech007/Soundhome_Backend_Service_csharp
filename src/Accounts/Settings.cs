namespace SoundHome.Accounts;

/// <summary>Every price and cut, read from configuration (the "Pricing" section). Amounts are in kobo.</summary>
public sealed record Pricing
{
    public string Currency => "NGN";
    public required long PremiumMonthlyKobo { get; init; }
    public required long FanSubscriptionMonthlyKobo { get; init; }
    public required long PremiumPlayKobo { get; init; }
    public required long AdPlayKobo { get; init; }
    public required int StreamCutPercent { get; init; }
    public required int FanSubscriptionCutPercent { get; init; }
    public required int TicketCutPercent { get; init; }
    public required long MinPromotionKobo { get; init; }
    public required long AdViewKobo { get; init; }
    public required long MinWithdrawalKobo { get; init; }

    /// <summary>Rounds down, so a fraction of a kobo always goes to the artist.</summary>
    public static long Cut(long grossKobo, int percent) => grossKobo * percent / 100;

    public void Validate()
    {
        long[] amounts = [PremiumMonthlyKobo, FanSubscriptionMonthlyKobo, PremiumPlayKobo, AdPlayKobo, MinPromotionKobo, AdViewKobo, MinWithdrawalKobo];
        int[] cuts = [StreamCutPercent, FanSubscriptionCutPercent, TicketCutPercent];
        if (amounts.Any(a => a <= 0) || cuts.Any(c => c is < 0 or > 100))
            throw new InvalidOperationException("Pricing needs positive amounts, and cuts from 0 to 100.");
    }
}
