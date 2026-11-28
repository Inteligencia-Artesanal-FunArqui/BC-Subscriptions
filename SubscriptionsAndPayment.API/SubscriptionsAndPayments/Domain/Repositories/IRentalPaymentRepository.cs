using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;

namespace OsitoPolar.Subscriptions.Service.Domain.Repositories;

public interface IRentalPaymentRepository
{
    Task<RentalPayment?> FindByStripeSessionIdAsync(string sessionId);
    Task AddAsync(RentalPayment payment);
}
