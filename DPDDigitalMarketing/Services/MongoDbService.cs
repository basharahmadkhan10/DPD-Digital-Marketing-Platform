using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.EntityFrameworkCore;
using DPDDigitalMarketing.Data;
using DPDDigitalMarketing.Models;

namespace DPDDigitalMarketing.Services
{
    public class MongoDbService : IMongoDbService
    {
        private readonly ILogger<MongoDbService> _logger;
        private readonly IConfiguration _configuration;
        private IMongoDatabase? _database;
        public bool IsConnected { get; private set; }

        public MongoDbService(ILogger<MongoDbService> logger, IConfiguration configuration)
        {
            _logger = logger;
            _configuration = configuration;

            try
            {
                var connectionString = _configuration["MongoDbSettings:ConnectionString"]
                    ?? "mongodb+srv://bash24k:bash24135@cluster0.tzjstz1.mongodb.net/?retryWrites=true&w=majority";
                var databaseName = _configuration["MongoDbSettings:DatabaseName"] ?? "dpd_marketing";

                var client = new MongoClient(connectionString);
                _database = client.GetDatabase(databaseName);
                IsConnected = true;
                _logger.LogInformation("MongoDB Atlas Client initialized successfully for database: {Db}", databaseName);
            }
            catch (Exception ex)
            {
                IsConnected = false;
                _logger.LogWarning("MongoDB Atlas initial connection skipped or failed: {Message}", ex.Message);
            }
        }

        public async Task InitializeAndSeedAsync(AppDbContext context)
        {
            if (_database == null) return;

            try
            {
                _logger.LogInformation("Connecting to MongoDB Atlas Cluster and syncing collections...");
                // Test ping
                await _database.RunCommandAsync((Command<BsonDocument>)"{ping:1}");
                IsConnected = true;

                // 1. Sync Products collection
                var productsCol = _database.GetCollection<BsonDocument>("products");
                var productCount = await productsCol.CountDocumentsAsync(new BsonDocument());

                if (productCount == 0)
                {
                    var sqlProducts = await context.Products.ToListAsync();
                    var docs = sqlProducts.Select(p => new BsonDocument
                    {
                        { "productId", p.Id },
                        { "title", p.Title },
                        { "description", p.Description ?? "" },
                        { "price", (double)p.Price },
                        { "category", p.Category },
                        { "language", p.Language },
                        { "coverImageUrl", p.CoverImageUrl ?? "" },
                        { "amazonUrl", p.AmazonUrl ?? "" },
                        { "flipkartUrl", p.FlipkartUrl ?? "" },
                        { "isActive", p.IsActive },
                        { "createdAt", p.CreatedAt }
                    }).ToList();

                    if (docs.Any())
                    {
                        await productsCol.InsertManyAsync(docs);
                        _logger.LogInformation("Seeded {Count} publications into MongoDB Atlas 'products' collection.", docs.Count);
                    }
                }

                // 2. Sync Campaigns collection
                var campaignsCol = _database.GetCollection<BsonDocument>("campaigns");
                var campaignCount = await campaignsCol.CountDocumentsAsync(new BsonDocument());

                if (campaignCount == 0)
                {
                    var sqlCampaigns = await context.Campaigns.ToListAsync();
                    var docs = sqlCampaigns.Select(c => new BsonDocument
                    {
                        { "campaignId", c.Id },
                        { "campaignName", c.CampaignName },
                        { "channel", c.Channel },
                        { "cost", (double)c.Cost },
                        { "revenueGenerated", (double)c.RevenueGenerated },
                        { "conversions", c.Conversions },
                        { "status", c.Status }
                    }).ToList();

                    if (docs.Any())
                    {
                        await campaignsCol.InsertManyAsync(docs);
                        _logger.LogInformation("Seeded {Count} campaigns into MongoDB Atlas 'campaigns' collection.", docs.Count);
                    }
                }

                // 3. Restore existing orders from Atlas to SQLite (Crucial for Render container restarts!)
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                var atlasOrderCount = await ordersCol.CountDocumentsAsync(new BsonDocument());
                var localOrderCount = await context.Orders.CountAsync();

                if (atlasOrderCount > 0 && localOrderCount == 0)
                {
                    _logger.LogInformation("Restoring {Count} orders from MongoDB Atlas into local memory...", atlasOrderCount);
                    var atlasOrders = await ordersCol.Find(new BsonDocument()).ToListAsync();

                    foreach (var doc in atlasOrders)
                    {
                        var order = new Order
                        {
                            CustomerName = doc.GetValue("customerName", "Guest").AsString,
                            CustomerEmail = doc.GetValue("customerEmail", "").AsString,
                            TotalAmount = (decimal)doc.GetValue("totalAmount", 0.0).ToDouble(),
                            SaleChannel = doc.GetValue("saleChannel", "Website").AsString,
                            Status = doc.GetValue("status", "Completed").AsString,
                            OrderDate = doc.GetValue("orderDate", DateTime.UtcNow).ToUniversalTime()
                        };

                        if (doc.Contains("items") && doc["items"].IsBsonArray)
                        {
                            foreach (var itemVal in doc["items"].AsBsonArray)
                            {
                                var itemDoc = itemVal.AsBsonDocument;
                                order.OrderItems.Add(new OrderItem
                                {
                                    ProductId = itemDoc.GetValue("productId", 1).AsInt32,
                                    Quantity = itemDoc.GetValue("quantity", 1).AsInt32,
                                    UnitPrice = (decimal)itemDoc.GetValue("unitPrice", 20.0).ToDouble()
                                });
                            }
                        }

                        context.Orders.Add(order);
                    }

                    await context.SaveChangesAsync();
                    _logger.LogInformation("Successfully restored {Count} orders from MongoDB Atlas!", atlasOrders.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("MongoDB Atlas sync encountered an issue: {Message}. (App continues seamlessly).", ex.Message);
            }
        }

        public async Task SaveOrderAsync(Order order)
        {
            if (_database == null) return;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");

                var itemsArray = new BsonArray();
                foreach (var item in order.OrderItems)
                {
                    itemsArray.Add(new BsonDocument
                    {
                        { "productId", item.ProductId },
                        { "productTitle", item.Product?.Title ?? "DPD Publication" },
                        { "quantity", item.Quantity },
                        { "unitPrice", (double)item.UnitPrice }
                    });
                }

                var doc = new BsonDocument
                {
                    { "orderId", order.Id },
                    { "customerName", order.CustomerName },
                    { "customerEmail", order.CustomerEmail },
                    { "customerPhone", order.CustomerPhone ?? "" },
                    { "shippingAddress", order.ShippingAddress ?? "" },
                    { "totalAmount", (double)order.TotalAmount },
                    { "saleChannel", order.SaleChannel },
                    { "status", order.Status },
                    { "orderDate", order.OrderDate },
                    { "items", itemsArray }
                };

                await ordersCol.InsertOneAsync(doc);
                _logger.LogInformation("Saved order #{Id} to MongoDB Atlas 'orders' collection.", order.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not persist order to MongoDB Atlas: {Message}", ex.Message);
            }
        }

        public async Task SaveUserAsync(ApplicationUser user, string role)
        {
            if (_database == null) return;

            try
            {
                var usersCol = _database.GetCollection<BsonDocument>("users");
                var doc = new BsonDocument
                {
                    { "userId", user.Id },
                    { "email", user.Email ?? "" },
                    { "userName", user.UserName ?? "" },
                    { "fullName", user.FullName ?? "" },
                    { "role", role },
                    { "createdAt", user.CreatedAt }
                };

                // Upsert based on userId
                var filter = Builders<BsonDocument>.Filter.Eq("userId", user.Id);
                await usersCol.ReplaceOneAsync(filter, doc, new ReplaceOptions { IsUpsert = true });
                _logger.LogInformation("User {Email} saved to MongoDB Atlas 'users' collection.", user.Email);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not persist user to MongoDB Atlas: {Message}", ex.Message);
            }
        }

        public async Task SaveSubscriberAsync(Subscriber subscriber)
        {
            if (_database == null) return;

            try
            {
                var subscribersCol = _database.GetCollection<BsonDocument>("subscribers");
                var doc = new BsonDocument
                {
                    { "email", subscriber.Email },
                    { "fullName", subscriber.FullName ?? "" },
                    { "preference", subscriber.Preference },
                    { "subscribedAt", subscriber.SubscribedAt }
                };

                await subscribersCol.InsertOneAsync(doc);
                _logger.LogInformation("Subscriber {Email} saved to MongoDB Atlas.", subscriber.Email);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not persist subscriber to MongoDB Atlas: {Message}", ex.Message);
            }
        }

        public async Task DeleteAllOrdersAsync()
        {
            if (_database == null) return;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                await ordersCol.DeleteManyAsync(new BsonDocument());
                _logger.LogInformation("Cleared all documents from MongoDB Atlas 'orders' collection.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not clear MongoDB Atlas orders: {Message}", ex.Message);
            }
        }
    }
}
