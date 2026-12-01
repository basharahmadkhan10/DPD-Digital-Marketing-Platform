using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.AspNetCore.Identity;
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

        public async Task InitializeAndSeedAsync(AppDbContext context, IServiceProvider serviceProvider)
        {
            if (_database == null) return;

            try
            {
                _logger.LogInformation("Connecting to MongoDB Atlas Cluster and syncing collections...");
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

                // 3. User Accounts Deduplication & Two-Way Sync
                using (var scope = serviceProvider.CreateScope())
                {
                    var userManager = scope.ServiceProvider.GetService<UserManager<ApplicationUser>>();
                    var roleManager = scope.ServiceProvider.GetService<RoleManager<IdentityRole>>();
                    var usersCol = _database.GetCollection<BsonDocument>("users");

                    if (userManager != null && roleManager != null)
                    {
                        // Step A: Clean up any existing duplicate documents in MongoDB Atlas 'users' collection
                        var allAtlasUsers = await usersCol.Find(new BsonDocument()).ToListAsync();
                        var groupedByEmail = allAtlasUsers
                            .Where(d => d.Contains("email") && !string.IsNullOrWhiteSpace(d["email"].AsString))
                            .GroupBy(d => d["email"].AsString.Trim().ToLowerInvariant())
                            .ToList();

                        foreach (var group in groupedByEmail)
                        {
                            if (group.Count() > 1)
                            {
                                // Keep the best document: one with passwordHash and newest creation
                                var bestDoc = group
                                    .OrderByDescending(d => d.Contains("passwordHash") && !string.IsNullOrEmpty(d["passwordHash"].AsString))
                                    .ThenByDescending(d => d.Contains("createdAt") ? d["createdAt"].ToUniversalTime() : DateTime.MinValue)
                                    .First();

                                var bestId = bestDoc["_id"];
                                foreach (var dup in group)
                                {
                                    if (dup["_id"] != bestId)
                                    {
                                        await usersCol.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", dup["_id"]));
                                        _logger.LogInformation("Removed duplicate Atlas user document {Id} for email {Email}", dup["_id"], group.Key);
                                    }
                                }
                            }
                        }

                        // Step B: Ensure Unique Index on 'email' in MongoDB Atlas so duplicates are physically impossible
                        try
                        {
                            var indexKeys = Builders<BsonDocument>.IndexKeys.Ascending("email");
                            var indexOpts = new CreateIndexOptions { Unique = true, Name = "unique_email_idx" };
                            await usersCol.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(indexKeys, indexOpts));
                            _logger.LogInformation("Unique index on 'users.email' verified in MongoDB Atlas.");
                        }
                        catch (Exception idxEx)
                        {
                            _logger.LogInformation("Unique index status: {Message}", idxEx.Message);
                        }

                        // Step C: Purge any local SQLite users that were deleted from MongoDB Atlas
                        var cleanAtlasUsers = await usersCol.Find(new BsonDocument()).ToListAsync();
                        var atlasEmails = cleanAtlasUsers
                            .Where(d => d.Contains("email") && !string.IsNullOrWhiteSpace(d["email"].AsString))
                            .Select(d => d["email"].AsString.Trim().ToLowerInvariant())
                            .ToHashSet();

                        var localUsers = await userManager.Users.ToListAsync();
                        foreach (var lUser in localUsers)
                        {
                            var lEmail = (lUser.Email ?? "").Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(lEmail) && !atlasEmails.Contains(lEmail))
                            {
                                // User was deleted in MongoDB Atlas -> delete from local cache as well
                                await userManager.DeleteAsync(lUser);
                                _logger.LogInformation("Purged user {Email} from local SQLite because it was deleted in MongoDB Atlas.", lEmail);
                            }
                        }

                        // Step D: Restore/Update Atlas users into local memory/SQLite
                        foreach (var uDoc in cleanAtlasUsers)
                        {
                            var uEmail = uDoc.GetValue("email", "").AsString.Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(uEmail))
                            {
                                var existing = await userManager.FindByEmailAsync(uEmail);
                                if (existing == null)
                                {
                                    var restoredUser = new ApplicationUser
                                    {
                                        Id = uDoc.GetValue("userId", Guid.NewGuid().ToString()).AsString,
                                        UserName = uDoc.GetValue("userName", uEmail).AsString,
                                        Email = uEmail,
                                        NormalizedEmail = uEmail.ToUpperInvariant(),
                                        NormalizedUserName = uDoc.GetValue("userName", uEmail).AsString.ToUpperInvariant(),
                                        FullName = uDoc.GetValue("fullName", "").AsString,
                                        PasswordHash = uDoc.GetValue("passwordHash", "").AsString,
                                        SecurityStamp = uDoc.GetValue("securityStamp", Guid.NewGuid().ToString()).AsString,
                                        ConcurrencyStamp = uDoc.GetValue("concurrencyStamp", Guid.NewGuid().ToString()).AsString,
                                        CreatedAt = uDoc.GetValue("createdAt", DateTime.UtcNow).ToUniversalTime()
                                    };

                                    var cr = await userManager.CreateAsync(restoredUser);
                                    if (cr.Succeeded)
                                    {
                                        var role = uDoc.GetValue("role", "Customer").AsString;
                                        if (!await roleManager.RoleExistsAsync(role))
                                        {
                                            await roleManager.CreateAsync(new IdentityRole(role));
                                        }
                                        await userManager.AddToRoleAsync(restoredUser, role);
                                        _logger.LogInformation("Restored user {Email} from MongoDB Atlas into local Identity store.", uEmail);
                                    }
                                }
                                else
                                {
                                    // Ensure local password hash is in sync with Atlas
                                    var atlasHash = uDoc.GetValue("passwordHash", "").AsString;
                                    if (!string.IsNullOrEmpty(atlasHash) && existing.PasswordHash != atlasHash)
                                    {
                                        existing.PasswordHash = atlasHash;
                                        existing.SecurityStamp = uDoc.GetValue("securityStamp", existing.SecurityStamp ?? Guid.NewGuid().ToString()).AsString;
                                        await userManager.UpdateAsync(existing);
                                    }
                                }
                            }
                        }
                    }
                }

                // 4. Differential Sync for Orders: Restore any orders from MongoDB Atlas that are missing locally
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                var atlasOrderCount = await ordersCol.CountDocumentsAsync(new BsonDocument());

                if (atlasOrderCount > 0)
                {
                    var atlasOrders = await ordersCol.Find(new BsonDocument()).ToListAsync();
                    var localOrderIds = await context.Orders.Select(o => o.Id).ToListAsync();
                    var localOrderSet = localOrderIds.ToHashSet();

                    var validProductIds = await context.Products.Select(p => p.Id).ToListAsync();
                    var validProductSet = validProductIds.ToHashSet();

                    int restoredCount = 0;
                    foreach (var doc in atlasOrders)
                    {
                        var oId = doc.GetValue("orderId", 0).ToInt32();
                        if (oId > 0 && !localOrderSet.Contains(oId))
                        {
                            var order = new Order
                            {
                                Id = oId,
                                CustomerName = doc.GetValue("customerName", "Customer").AsString,
                                CustomerEmail = doc.GetValue("customerEmail", "").AsString,
                                CustomerPhone = doc.GetValue("customerPhone", "").AsString,
                                ShippingAddress = doc.GetValue("shippingAddress", "").AsString,
                                TotalAmount = (decimal)doc.GetValue("totalAmount", 0.0).ToDouble(),
                                SaleChannel = doc.GetValue("saleChannel", "Website").AsString,
                                Status = doc.GetValue("status", "Completed").AsString,
                                OrderDate = doc.GetValue("orderDate", DateTime.UtcNow).ToUniversalTime(),
                                OrderItems = new List<OrderItem>()
                            };

                            if (doc.Contains("items") && doc["items"].IsBsonArray)
                            {
                                foreach (var itemVal in doc["items"].AsBsonArray)
                                {
                                    if (itemVal.IsBsonDocument)
                                    {
                                        var itemDoc = itemVal.AsBsonDocument;
                                        var pId = itemDoc.GetValue("productId", 1).ToInt32();
                                        if (validProductSet.Contains(pId))
                                        {
                                            order.OrderItems.Add(new OrderItem
                                            {
                                                ProductId = pId,
                                                Quantity = itemDoc.GetValue("quantity", 1).ToInt32(),
                                                UnitPrice = (decimal)itemDoc.GetValue("unitPrice", 20.0).ToDouble()
                                            });
                                        }
                                    }
                                }
                            }

                            context.Orders.Add(order);
                            localOrderSet.Add(oId);
                            restoredCount++;
                        }
                    }

                    if (restoredCount > 0)
                    {
                        await context.SaveChangesAsync();
                        _logger.LogInformation("Successfully restored {Count} missing orders from MongoDB Atlas into local store!", restoredCount);
                    }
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

                var filter = Builders<BsonDocument>.Filter.Eq("orderId", order.Id);
                await ordersCol.ReplaceOneAsync(filter, doc, new ReplaceOptions { IsUpsert = true });
                _logger.LogInformation("Saved order #{Id} to MongoDB Atlas 'orders' collection.", order.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not persist order to MongoDB Atlas: {Message}", ex.Message);
            }
        }

        public async Task SaveUserAsync(ApplicationUser user, string role)
        {
            if (_database == null || string.IsNullOrWhiteSpace(user.Email)) return;

            try
            {
                var usersCol = _database.GetCollection<BsonDocument>("users");
                var normalizedEmail = user.Email.Trim().ToLowerInvariant();

                var doc = new BsonDocument
                {
                    { "userId", user.Id },
                    { "email", normalizedEmail },
                    { "userName", user.UserName ?? normalizedEmail },
                    { "fullName", user.FullName ?? "" },
                    { "passwordHash", user.PasswordHash ?? "" },
                    { "securityStamp", user.SecurityStamp ?? "" },
                    { "concurrencyStamp", user.ConcurrencyStamp ?? "" },
                    { "role", role },
                    { "createdAt", user.CreatedAt }
                };

                // Match strictly by email (case-insensitive regex) and replace or insert exactly ONE document
                var filter = Builders<BsonDocument>.Filter.Regex("email", new BsonRegularExpression($"^{Regex.Escape(normalizedEmail)}$", "i"));
                await usersCol.ReplaceOneAsync(filter, doc, new ReplaceOptions { IsUpsert = true });
                _logger.LogInformation("User {Email} credentials backed up to MongoDB Atlas 'users' collection.", normalizedEmail);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not persist user to MongoDB Atlas: {Message}", ex.Message);
            }
        }

        public async Task<BsonDocument?> FindUserByEmailAsync(string email)
        {
            if (_database == null || string.IsNullOrWhiteSpace(email)) return null;

            try
            {
                var usersCol = _database.GetCollection<BsonDocument>("users");
                var filter = Builders<BsonDocument>.Filter.Regex("email", new BsonRegularExpression($"^{Regex.Escape(email.Trim())}$", "i"));
                return await usersCol.Find(filter).FirstOrDefaultAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error querying user from MongoDB Atlas: {Message}", ex.Message);
                return null;
            }
        }

        public async Task DeleteUserByEmailAsync(string email)
        {
            if (_database == null || string.IsNullOrWhiteSpace(email)) return;

            try
            {
                var usersCol = _database.GetCollection<BsonDocument>("users");
                var filter = Builders<BsonDocument>.Filter.Regex("email", new BsonRegularExpression($"^{Regex.Escape(email.Trim())}$", "i"));
                await usersCol.DeleteManyAsync(filter);
                _logger.LogInformation("Deleted user {Email} from MongoDB Atlas 'users' collection.", email);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error deleting user from MongoDB Atlas: {Message}", ex.Message);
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

        public async Task<List<Order>> GetOrdersAsync(string? customerEmail = null)
        {
            var list = new List<Order>();
            if (_database == null) return list;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                FilterDefinition<BsonDocument> filter = new BsonDocument();

                if (!string.IsNullOrWhiteSpace(customerEmail))
                {
                    filter = Builders<BsonDocument>.Filter.Regex("customerEmail", new BsonRegularExpression($"^{Regex.Escape(customerEmail.Trim())}$", "i"));
                }

                var sort = Builders<BsonDocument>.Sort.Descending("orderDate");
                var docs = await ordersCol.Find(filter).Sort(sort).ToListAsync();

                foreach (var doc in docs)
                {
                    var order = new Order
                    {
                        Id = doc.GetValue("orderId", 0).ToInt32(),
                        CustomerName = doc.GetValue("customerName", "Customer").AsString,
                        CustomerEmail = doc.GetValue("customerEmail", "").AsString,
                        CustomerPhone = doc.GetValue("customerPhone", "").AsString,
                        ShippingAddress = doc.GetValue("shippingAddress", "").AsString,
                        TotalAmount = (decimal)doc.GetValue("totalAmount", 0.0).ToDouble(),
                        SaleChannel = doc.GetValue("saleChannel", "Website").AsString,
                        Status = doc.GetValue("status", "Completed").AsString,
                        OrderDate = doc.GetValue("orderDate", DateTime.UtcNow).ToUniversalTime(),
                        OrderItems = new List<OrderItem>()
                    };

                    if (doc.Contains("items") && doc["items"].IsBsonArray)
                    {
                        foreach (var itemVal in doc["items"].AsBsonArray)
                        {
                            if (itemVal.IsBsonDocument)
                            {
                                var itemDoc = itemVal.AsBsonDocument;
                                order.OrderItems.Add(new OrderItem
                                {
                                    OrderId = order.Id,
                                    ProductId = itemDoc.GetValue("productId", 0).ToInt32(),
                                    Quantity = itemDoc.GetValue("quantity", 1).ToInt32(),
                                    UnitPrice = (decimal)itemDoc.GetValue("unitPrice", 0.0).ToDouble(),
                                    Product = new Product
                                    {
                                        Id = itemDoc.GetValue("productId", 0).ToInt32(),
                                        Title = itemDoc.GetValue("productTitle", "DPD Publication").AsString,
                                        Price = (decimal)itemDoc.GetValue("unitPrice", 0.0).ToDouble()
                                    }
                                });
                            }
                        }
                    }

                    list.Add(order);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error fetching orders directly from MongoDB Atlas: {Message}", ex.Message);
            }

            return list;
        }

        public async Task<Order?> GetOrderByIdAsync(int orderId)
        {
            if (_database == null) return null;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                var filter = Builders<BsonDocument>.Filter.Eq("orderId", orderId);
                var doc = await ordersCol.Find(filter).FirstOrDefaultAsync();
                if (doc == null) return null;

                var order = new Order
                {
                    Id = doc.GetValue("orderId", orderId).ToInt32(),
                    CustomerName = doc.GetValue("customerName", "Customer").AsString,
                    CustomerEmail = doc.GetValue("customerEmail", "").AsString,
                    CustomerPhone = doc.GetValue("customerPhone", "").AsString,
                    ShippingAddress = doc.GetValue("shippingAddress", "").AsString,
                    TotalAmount = (decimal)doc.GetValue("totalAmount", 0.0).ToDouble(),
                    SaleChannel = doc.GetValue("saleChannel", "Website").AsString,
                    Status = doc.GetValue("status", "Completed").AsString,
                    OrderDate = doc.GetValue("orderDate", DateTime.UtcNow).ToUniversalTime(),
                    OrderItems = new List<OrderItem>()
                };

                if (doc.Contains("items") && doc["items"].IsBsonArray)
                {
                    foreach (var itemVal in doc["items"].AsBsonArray)
                    {
                        if (itemVal.IsBsonDocument)
                        {
                            var itemDoc = itemVal.AsBsonDocument;
                            order.OrderItems.Add(new OrderItem
                            {
                                OrderId = order.Id,
                                ProductId = itemDoc.GetValue("productId", 0).ToInt32(),
                                Quantity = itemDoc.GetValue("quantity", 1).ToInt32(),
                                UnitPrice = (decimal)itemDoc.GetValue("unitPrice", 0.0).ToDouble(),
                                Product = new Product
                                {
                                    Id = itemDoc.GetValue("productId", 0).ToInt32(),
                                    Title = itemDoc.GetValue("productTitle", "DPD Publication").AsString,
                                    Price = (decimal)itemDoc.GetValue("unitPrice", 0.0).ToDouble()
                                }
                            });
                        }
                    }
                }

                return order;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error fetching order #{Id} from MongoDB Atlas: {Message}", orderId, ex.Message);
                return null;
            }
        }

        public async Task<bool> HasUserPurchasedProductAsync(string? email, int productId)
        {
            if (_database == null || string.IsNullOrWhiteSpace(email)) return false;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                var filter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Regex("customerEmail", new BsonRegularExpression($"^{Regex.Escape(email.Trim())}$", "i")),
                    Builders<BsonDocument>.Filter.Eq("status", "Completed"),
                    Builders<BsonDocument>.Filter.ElemMatch("items", Builders<BsonDocument>.Filter.Eq("productId", productId))
                );

                return await ordersCol.Find(filter).AnyAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error verifying purchase status directly from MongoDB Atlas: {Message}", ex.Message);
                return false;
            }
        }

        public async Task<int> GetNextOrderIdAsync()
        {
            if (_database == null) return 1001;

            try
            {
                var ordersCol = _database.GetCollection<BsonDocument>("orders");
                var sort = Builders<BsonDocument>.Sort.Descending("orderId");
                var highest = await ordersCol.Find(new BsonDocument()).Sort(sort).Limit(1).FirstOrDefaultAsync();
                if (highest != null && highest.Contains("orderId"))
                {
                    var maxId = highest["orderId"].ToInt32();
                    if (maxId >= 1) return maxId + 1;
                }
            }
            catch { }

            return 1001;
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
