namespace OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects;

/// <summary>
/// TB2 commercial catalog: S/ 89.00 / month for up to 3 equipment, S/ 29.00 per extra unit.
/// Owner plans keep existing maxEquipment (6 / 12 / 24). Provider ladder is 1:2:4 from the base tariff.
/// </summary>
public static class CatalogPrice
{
    /// <summary>ISO 4217 code of every catalog amount (soles). Stripe receives it lowercased.</summary>
    public const string Currency = "PEN";

    public const decimal BaseTariff = 89.00m;
    public const decimal ExtraEquipment = 29.00m;
    public const int IncludedEquipment = 3;

    public static decimal ForEquipment(int maxEquipment) =>
        BaseTariff + ExtraEquipment * Math.Max(0, maxEquipment - IncludedEquipment);

    public static readonly decimal Basic = ForEquipment(6);
    public static readonly decimal Standard = ForEquipment(12);
    public static readonly decimal Premium = ForEquipment(24);
    public static readonly decimal SmallCompany = BaseTariff;
    public static readonly decimal MediumCompany = BaseTariff * 2;
    public static readonly decimal EnterprisePremium = BaseTariff * 4;

    public static IReadOnlyDictionary<int, decimal> ByPlanId { get; } = new Dictionary<int, decimal>
    {
        [1] = Basic,
        [2] = Standard,
        [3] = Premium,
        [4] = SmallCompany,
        [5] = MediumCompany,
        [6] = EnterprisePremium
    };
}
