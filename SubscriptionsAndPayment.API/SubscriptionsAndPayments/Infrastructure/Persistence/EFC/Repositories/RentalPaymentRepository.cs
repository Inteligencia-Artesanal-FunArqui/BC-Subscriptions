using Microsoft.EntityFrameworkCore;
using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Configuration;

namespace OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Repositories;

public class RentalPaymentRepository(SubscriptionsDbContext context) : IRentalPaymentRepository
{
    public Task<RentalPayment?> FindByStripeSessionIdAsync(string sessionId) =>
        context.Set<RentalPayment>().FirstOrDefaultAsync(r => r.StripeSessionId == sessionId);

    public async Task AddAsync(RentalPayment payment) => await context.Set<RentalPayment>().AddAsync(payment);
}
