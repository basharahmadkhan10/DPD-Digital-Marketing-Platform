using MongoDB.Bson;
using DPDDigitalMarketing.Data;
using DPDDigitalMarketing.Models;

namespace DPDDigitalMarketing.Services
{
    public interface IMongoDbService
    {
        bool IsConnected { get; }
        Task InitializeAndSeedAsync(AppDbContext context, IServiceProvider serviceProvider);
        Task SaveOrderAsync(Order order);
        Task<List<Order>> GetOrdersAsync(string? customerEmail = null);
        Task<Order?> GetOrderByIdAsync(int orderId);
        Task<bool> HasUserPurchasedProductAsync(string? email, int productId);
        Task<int> GetNextOrderIdAsync();
        Task SaveUserAsync(ApplicationUser user, string role);
        Task<BsonDocument?> FindUserByEmailAsync(string email);
        Task SaveSubscriberAsync(Subscriber subscriber);
        Task DeleteUserByEmailAsync(string email);
        Task DeleteAllOrdersAsync();
    }
}
