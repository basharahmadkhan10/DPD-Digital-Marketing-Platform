using DPDDigitalMarketing.Data;
using DPDDigitalMarketing.Models;

namespace DPDDigitalMarketing.Services
{
    public interface IMongoDbService
    {
        bool IsConnected { get; }
        Task InitializeAndSeedAsync(AppDbContext context);
        Task SaveOrderAsync(Order order);
        Task SaveUserAsync(ApplicationUser user, string role);
        Task SaveSubscriberAsync(Subscriber subscriber);
        Task DeleteAllOrdersAsync();
    }
}
