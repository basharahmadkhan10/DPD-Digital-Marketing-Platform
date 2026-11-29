using DPDDigitalMarketing.Data;
using Microsoft.EntityFrameworkCore;

namespace DPDDigitalMarketing.Services
{
    public class CampaignTrackingMiddleware
    {
        private readonly RequestDelegate _next;

        public CampaignTrackingMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context, IServiceProvider serviceProvider)
        {
            var query = context.Request.Query;
            string? source = null;

            if (query.ContainsKey("utm_source"))
            {
                source = query["utm_source"].ToString().Trim();
            }
            else if (query.ContainsKey("channel"))
            {
                source = query["channel"].ToString().Trim();
            }
            else if (query.ContainsKey("ref"))
            {
                source = query["ref"].ToString().Trim();
            }

            if (!string.IsNullOrEmpty(source))
            {
                try
                {
                    context.Session.SetString("Traffic_Source", source);
                }
                catch { }

                var src = source;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = serviceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                        var campaign = await db.Campaigns.FirstOrDefaultAsync(c =>
                            c.Channel.ToLower() == src.ToLower() ||
                            c.CampaignName.ToLower().Contains(src.ToLower()));

                        if (campaign != null)
                        {
                            campaign.Clicks += 1;
                            campaign.Impressions += 1;
                            await db.SaveChangesAsync();
                        }
                    }
                    catch { }
                });
            }

            await _next(context);
        }
    }
}
