namespace OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;

/// <summary>
/// Completed equipment rental charge. One row per Stripe session (unique), used as replay guard.
/// </summary>
public class RentalPayment
{
    public int Id { get; private set; }
    public string StripeSessionId { get; private set; } = string.Empty;
    public int EquipmentId { get; private set; }
    public int OwnerId { get; private set; }
    public int ProviderId { get; private set; }
    public int Months { get; private set; }
    public decimal MonthlyFee { get; private set; }
    public decimal TotalAmount { get; private set; }
    public decimal PlatformFee { get; private set; }
    public decimal ProviderAmount { get; private set; }
    public DateTimeOffset StartDate { get; private set; }
    public DateTimeOffset EndDate { get; private set; }
    public bool EventPublished { get; private set; }

    private RentalPayment() { }

    public RentalPayment(string stripeSessionId, int equipmentId, int ownerId, int providerId, int months,
        decimal monthlyFee, decimal platformFeePercentage, DateTimeOffset start)
    {
        StripeSessionId = stripeSessionId;
        EquipmentId = equipmentId;
        OwnerId = ownerId;
        ProviderId = providerId;
        Months = months;
        MonthlyFee = monthlyFee;
        TotalAmount = monthlyFee * months;
        PlatformFee = Math.Round(TotalAmount * (platformFeePercentage / 100), 2);
        ProviderAmount = TotalAmount - PlatformFee;
        StartDate = start;
        EndDate = start.AddMonths(months);
    }

    public void MarkEventPublished() => EventPublished = true;
}
