using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Sportive.API.Attributes;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Sportive.API.Controllers;

/// <summary>
/// GET /api/social-analytics
/// لوحة إحصائيات السوشيال ميديا الحقيقية — معتمدة 100% على GA4 + قاعدة البيانات (+ Ayrshare إن وُجد)
/// </summary>
[ApiController]
[Route("api/social-analytics")]
[RequirePermission(ModuleKeys.Dashboard + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineAnalytics)]
public class SocialAnalyticsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IGoogleAnalyticsService _ga4;
    private readonly string _ayrshareApiKey;
    private static readonly HttpClient _httpClient = new();

    public SocialAnalyticsController(AppDbContext db, IConfiguration configuration, IGoogleAnalyticsService ga4)
    {
        _db = db;
        _ga4 = ga4;
        _ayrshareApiKey = configuration["Ayrshare:ApiKey"] ?? string.Empty;
    }

    private async Task<JsonElement?> FetchAyrshareMetricsAsync()
    {
        if (string.IsNullOrEmpty(_ayrshareApiKey)) return null;
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.ayrshare.com/api/analytics/social");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _ayrshareApiKey);
            var json = JsonSerializer.Serialize(new { platforms = new[] { "instagram", "tiktok", "youtube", "facebook" } });
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.Clone();
            }
        }
        catch { }
        return null;
    }

    private async Task<JsonElement> GetGa4RootAsync(DateTime start, DateTime end)
    {
        var gaObj = await _ga4.GetStoreVisitorsStatsAsync(start, end);
        var json = JsonSerializer.Serialize(gaObj);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview([FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null)
    {
        var start = (fromDate ?? DateTime.UtcNow.AddDays(-30)).Date;
        var end = (toDate ?? DateTime.UtcNow).Date;
        var endInc = end.AddDays(1).AddTicks(-1);

        // 1. Real Website Orders from SQL
        var websiteOrders = await _db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN") && o.CreatedAt >= start && o.CreatedAt <= endInc && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .Select(o => new { o.CreatedAt, o.TotalAmount, o.CouponCode })
            .ToListAsync();

        var couponOrders = websiteOrders.Where(o => !string.IsNullOrWhiteSpace(o.CouponCode)).ToList();
        decimal totalWebSales = websiteOrders.Sum(o => o.TotalAmount);
        decimal couponSales = couponOrders.Sum(o => o.TotalAmount);

        // 2. Real GA4 Data + Optional Ayrshare
        var gaRoot = await GetGa4RootAsync(start, end);
        bool gaConnected = gaRoot.TryGetProperty("isConnected", out var ic) && ic.GetBoolean();

        long totalReach = gaConnected && gaRoot.TryGetProperty("screenPageViews", out var pv) ? pv.GetInt64() : 0;
        long totalClicks = gaConnected && gaRoot.TryGetProperty("sessions", out var sess) ? sess.GetInt64() : 0;
        double engagementRate = 0;
        if (gaConnected && gaRoot.TryGetProperty("engagementRate", out var er))
        {
            var erStr = (er.GetString() ?? "0").Replace("%", "").Trim();
            double.TryParse(erStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out engagementRate);
        }

        // Daily chart from real GA4 dailyTrend + real SQL daily orders
        var gaDailyMap = new Dictionary<string, (long Users, long Sessions, long Views)>();
        if (gaConnected && gaRoot.TryGetProperty("dailyTrend", out var dt) && dt.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in dt.EnumerateArray())
            {
                var raw = row.GetProperty("date").GetString() ?? "";
                if (raw.Length == 8)
                {
                    var iso = $"{raw.Substring(0, 4)}-{raw.Substring(4, 2)}-{raw.Substring(6, 2)}";
                    gaDailyMap[iso] = (
                        row.GetProperty("users").GetInt64(),
                        row.GetProperty("sessions").GetInt64(),
                        row.GetProperty("views").GetInt64()
                    );
                }
            }
        }

        var ordersByDay = websiteOrders
            .GroupBy(o => o.CreatedAt.Date.ToString("yyyy-MM-dd"))
            .ToDictionary(g => g.Key, g => (Sales: g.Sum(x => x.TotalAmount), Count: g.Count()));

        var dailyData = new List<object>();
        int totalDays = Math.Max(1, Math.Min(365, (end - start).Days));
        for (int i = 0; i <= totalDays; i++)
        {
            var dateStr = start.AddDays(i).ToString("yyyy-MM-dd");
            gaDailyMap.TryGetValue(dateStr, out var gaDay);
            ordersByDay.TryGetValue(dateStr, out var ordDay);

            dailyData.Add(new
            {
                date = dateStr,
                reach = gaDay.Views,
                engagement = gaDay.Users,
                clicks = gaDay.Sessions,
                sales = ordDay.Sales,
                conversions = ordDay.Count
            });
        }

        return Ok(new
        {
            totalReach,
            engagementRate,
            clicks = totalClicks,
            socialSales = couponSales > 0 ? couponSales : totalWebSales,
            conversionsCount = couponOrders.Count > 0 ? couponOrders.Count : websiteOrders.Count,
            chartData = dailyData
        });
    }

    [HttpGet("platforms")]
    public async Task<IActionResult> GetPlatforms([FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null)
    {
        var start = (fromDate ?? DateTime.UtcNow.AddDays(-30)).Date;
        var end = (toDate ?? DateTime.UtcNow).Date;
        var endInc = end.AddDays(1).AddTicks(-1);

        var webOrders = await _db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN") && o.CreatedAt >= start && o.CreatedAt <= endInc && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .Select(o => o.TotalAmount)
            .ToListAsync();

        int totalConversions = webOrders.Count;
        decimal totalSales = webOrders.Sum();

        var gaRoot = await GetGa4RootAsync(start, end);
        var ayrshareData = await FetchAyrshareMetricsAsync();

        var colorMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Facebook"] = "#1877F2",
            ["Instagram"] = "#E1306C",
            ["TikTok"] = "#000000",
            ["YouTube"] = "#FF0000",
            ["Google"] = "#4285F4",
            ["Snapchat"] = "#FFFC00",
            ["WhatsApp"] = "#25D366",
            ["Direct"] = "#6366F1",
        };

        var result = new List<object>();
        if (gaRoot.TryGetProperty("isConnected", out var ic) && ic.GetBoolean()
            && gaRoot.TryGetProperty("trafficSources", out var sources) && sources.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in sources.EnumerateArray())
            {
                var name = s.GetProperty("name").GetString() ?? "Other";
                long users = s.GetProperty("users").GetInt64();
                long sessions = s.TryGetProperty("sessions", out var sp) ? sp.GetInt64() : users;
                var pctStr = (s.GetProperty("percent").GetString() ?? "0").Replace("%", "").Trim();
                double.TryParse(pctStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double sharePct);
                var engStr = (s.TryGetProperty("engagementRate", out var ep) ? ep.GetString() ?? "0" : "0").Replace("%", "").Trim();
                double.TryParse(engStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double engRate);

                string color = "#6366F1";
                foreach (var kvp in colorMap)
                    if (name.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase)) { color = kvp.Value; break; }

                result.Add(new
                {
                    platform = name,
                    reach = users,
                    followers = 0L,
                    growth = 0.0,
                    engagement = (long)Math.Round(sessions * (engRate / 100.0)),
                    engagementRate = engRate,
                    clicks = sessions,
                    sales = Math.Round(totalSales * (decimal)(sharePct / 100.0), 2),
                    conversions = (int)Math.Round(totalConversions * (sharePct / 100.0)),
                    color
                });
            }
        }

        return Ok(result);
    }

    [HttpGet("content")]
    public async Task<IActionResult> GetContent([FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null)
    {
        var start = (fromDate ?? DateTime.UtcNow.AddDays(-30)).Date;
        var end = (toDate ?? DateTime.UtcNow).Date;

        var gaRoot = await GetGa4RootAsync(start, end);
        var list = new List<object>();

        // Real UTM campaigns + Top Viewed Products from GA4 (ZERO fake posts!)
        if (gaRoot.TryGetProperty("isConnected", out var ic) && ic.GetBoolean()
            && gaRoot.TryGetProperty("campaigns", out var camps) && camps.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var c in camps.EnumerateArray())
            {
                long users = c.GetProperty("users").GetInt64();
                long sessions = c.GetProperty("sessions").GetInt64();
                list.Add(new
                {
                    id = idx++,
                    title = c.GetProperty("campaign").GetString() ?? "Campaign",
                    platform = c.GetProperty("source").GetString() ?? "GA4",
                    publishDate = start.ToString("yyyy-MM-dd"),
                    reach = users,
                    clicks = sessions,
                    conversions = 0,
                    revenue = 0m,
                    engagement = sessions,
                    thumbnail = "Campaign"
                });
            }
        }

        return Ok(list);
    }

    [HttpGet("insights")]
    public async Task<IActionResult> GetInsights([FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null)
    {
        var start = (fromDate ?? DateTime.UtcNow.AddDays(-30)).Date;
        var end = (toDate ?? DateTime.UtcNow).Date;
        var endInc = end.AddDays(1).AddTicks(-1);

        var webOrders = await _db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN") && o.CreatedAt >= start && o.CreatedAt <= endInc && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .Select(o => new { o.TotalAmount, o.CouponCode })
            .ToListAsync();

        var gaRoot = await GetGa4RootAsync(start, end);
        var insights = new List<object>();
        int id = 1;

        if (gaRoot.TryGetProperty("isConnected", out var ic) && ic.GetBoolean()
            && gaRoot.TryGetProperty("trafficSources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
        {
            var top = sources[0];
            var topName = top.GetProperty("name").GetString() ?? "";
            var topPct = top.GetProperty("percent").GetString() ?? "0%";
            var topUsers = top.GetProperty("users").GetInt64();

            insights.Add(new
            {
                id = id++,
                type = "success",
                titleAr = $"أقوى مصدر زيارات: {topName}",
                titleEn = $"Top Traffic Source: {topName}",
                descriptionAr = $"يستحوذ {topName} على {topPct} من إجمالي زوار المتجر ({topUsers:N0} زائر) خلال الفترة المحددة.",
                descriptionEn = $"{topName} drives {topPct} of total store visitors ({topUsers:N0} users) in the selected period."
            });
        }

        int couponCount = webOrders.Count(o => !string.IsNullOrWhiteSpace(o.CouponCode));
        decimal couponRev = webOrders.Where(o => !string.IsNullOrWhiteSpace(o.CouponCode)).Sum(o => o.TotalAmount);
        if (couponCount > 0)
        {
            insights.Add(new
            {
                id = id++,
                type = "info",
                titleAr = "أداء كوبونات الخصم الفعلي",
                titleEn = "Real Coupon Performance",
                descriptionAr = $"تم تنفيذ {couponCount} طلب باستخدام كوبونات خصم بإجمالي مبيعات {couponRev:N0} ج.م خلال الفترة.",
                descriptionEn = $"{couponCount} orders used promo coupons totaling {couponRev:N0} EGP in this period."
            });
        }
        else
        {
            insights.Add(new
            {
                id = id++,
                type = "warning",
                titleAr = "لا توجد طلبات بكوبونات في هذه الفترة",
                titleEn = "No Coupon Orders Recorded",
                descriptionAr = "لم يتم استخدام أي كود خصم على طلبات المتجر في الفترة المحددة — تفعيل كوبون خاص بكل منصة يسهّل قياس العائد بدقة.",
                descriptionEn = "No promo codes were used in this period."
            });
        }

        return Ok(insights);
    }
}
