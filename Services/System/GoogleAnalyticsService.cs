using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Google.Analytics.Data.V1Beta;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportive.API.Data;

namespace Sportive.API.Services
{
    public interface IGoogleAnalyticsService
    {
        Task<object> GetStoreVisitorsStatsAsync(DateTime? startDate = null, DateTime? endDate = null);
    }

    public class GoogleAnalyticsService : IGoogleAnalyticsService
    {
        private readonly ILogger<GoogleAnalyticsService> _logger;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;
        private readonly IServiceScopeFactory _scopeFactory;

        private readonly string _defaultPropertyId = "538049228";
        private string _propertyId = "538049228";

        public GoogleAnalyticsService(
            ILogger<GoogleAnalyticsService> logger,
            IMemoryCache cache,
            IConfiguration config,
            IServiceScopeFactory scopeFactory)
        {
            _logger = logger;
            _cache = cache;
            _config = config;
            _scopeFactory = scopeFactory;
        }

        private static string FormatDuration(double seconds)
        {
            if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "00:00";
            var ts = TimeSpan.FromSeconds(seconds);
            return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
        }

        private static double ParseDouble(string? s)
        {
            return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0.0;
        }

        private static long ParseLong(string? s)
        {
            return long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0L;
        }

        private static string NormalizeTrafficSourceName(string raw)
        {
            var lower = (raw ?? "").Trim().ToLowerInvariant();
            if (lower.Contains("facebook") || lower == "fb" || lower.Contains("fbclid")) return "فيسبوك (Facebook)";
            if (lower.Contains("instagram") || lower == "ig") return "إنستجرام (Instagram)";
            if (lower.Contains("tiktok")) return "تيك توك (TikTok)";
            if (lower.Contains("snapchat") || lower == "snap") return "سناب شات (Snapchat)";
            if (lower.Contains("google")) return "جوجل (Google)";
            if (lower.Contains("youtube") || lower == "youtu.be") return "يوتيوب (YouTube)";
            if (lower.Contains("whatsapp") || lower == "wa.me") return "واتساب (WhatsApp)";
            if (lower == "(direct)" || lower == "direct" || lower == "(none)" || string.IsNullOrEmpty(lower)) return "زيارة مباشرة (Direct)";
            if (lower.Contains("bing")) return "بينج (Bing)";
            if (lower.Contains("twitter") || lower == "t.co" || lower == "x.com") return "إكس / تويتر (X)";
            return raw.Trim();
        }

        private static string? ExtractProductSlug(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var clean = path.Split('?')[0].Trim().TrimEnd('/');
            var idx = clean.IndexOf("/products/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) return Uri.UnescapeDataString(clean.Substring(idx + "/products/".Length)).Trim().ToLowerInvariant();
            idx = clean.IndexOf("/product/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) return Uri.UnescapeDataString(clean.Substring(idx + "/product/".Length)).Trim().ToLowerInvariant();
            return null;
        }

        private static string FriendlyPageLabel(string path, string fallbackTitle, Dictionary<string, (int Id, string NameAr, string SKU, int Stock, decimal Price)> slugMap)
        {
            var slug = ExtractProductSlug(path);
            if (slug != null && slugMap.TryGetValue(slug, out var prod) && !string.IsNullOrWhiteSpace(prod.NameAr))
                return prod.NameAr;

            var clean = (path ?? "").Split('?')[0].Trim().TrimEnd('/').ToLowerInvariant();
            if (clean == "" || clean == "/") return "الصفحة الرئيسية";
            if (clean == "/store") return "صفحة المتجر الرئيسية";
            if (clean == "/cart") return "سلة التسوق";
            if (clean == "/checkout") return "صفحة إتمام الطلب";
            if (clean == "/offers" || clean == "/sale") return "صفحة العروض والخصومات";
            if (clean == "/wishlist") return "المفضلة";
            if (clean == "/account" || clean == "/profile") return "حساب العميل";
            return !string.IsNullOrWhiteSpace(fallbackTitle) && fallbackTitle != "Sportive" ? fallbackTitle : path;
        }

        private async Task<RunReportResponse?> SafeRunReportAsync(BetaAnalyticsDataClient client, RunReportRequest req, string label)
        {
            try
            {
                return await client.RunReportAsync(req);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GA4 sub-report failed: {Label}", label);
                return null;
            }
        }

        public async Task<object> GetStoreVisitorsStatsAsync(DateTime? startDate = null, DateTime? endDate = null)
        {
            var start = startDate?.ToString("yyyy-MM-dd") ?? "2020-01-01";
            var end = endDate?.ToString("yyyy-MM-dd") ?? "today";
            string cacheKey = $"GA4_StoreVisitorsStats_v7_{start}_{end}";

            if (_cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult != null)
            {
                return cachedResult;
            }

            try
            {
                var jsonCreds = _config["GoogleAnalytics:CredentialsJson"];
                _propertyId = _config["GoogleAnalytics:PropertyId"] ?? _defaultPropertyId;

                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetService<AppDbContext>();
                    if (db != null)
                    {
                        var store = await db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
                        if (store != null)
                        {
                            if (!string.IsNullOrWhiteSpace(store.Ga4CredentialsJson))
                                jsonCreds = store.Ga4CredentialsJson;
                            if (!string.IsNullOrWhiteSpace(store.Ga4PropertyId))
                                _propertyId = store.Ga4PropertyId;
                        }
                    }
                }
                catch { }

                if (string.IsNullOrWhiteSpace(jsonCreds))
                {
                    _logger.LogWarning("GA4 credentials not configured (GoogleAnalytics:CredentialsJson).");
                    return GetDisconnectedResult("Credentials not configured");
                }

                // Normalize BOM, whitespace, and accidental double-encoded JSON string
                jsonCreds = jsonCreds.Trim().TrimStart('\uFEFF');
                if (jsonCreds.StartsWith("\"") && jsonCreds.EndsWith("\""))
                {
                    try
                    {
                        var unwrapped = System.Text.Json.JsonSerializer.Deserialize<string>(jsonCreds);
                        if (!string.IsNullOrWhiteSpace(unwrapped))
                            jsonCreds = unwrapped.Trim();
                    }
                    catch { }
                }

                GoogleCredential credential;
                try
                {
#pragma warning disable CS0618
                    credential = GoogleCredential.FromJson(jsonCreds)
                        .CreateScoped("https://www.googleapis.com/auth/analytics.readonly");
#pragma warning restore CS0618
                }
                catch (Exception credEx)
                {
                    var detail = credEx.InnerException != null
                        ? $"{credEx.Message} ({credEx.InnerException.Message})"
                        : credEx.Message;
                    _logger.LogError(credEx, "Failed to parse GA4 credentials JSON (length={Len})", jsonCreds.Length);
                    return GetDisconnectedResult($"{detail} [len={jsonCreds.Length}]");
                }

                var client = await new BetaAnalyticsDataClientBuilder { Credential = credential }.BuildAsync();
                string prop = $"properties/{_propertyId}";
                DateRange dr() => new DateRange { StartDate = start, EndDate = end };

                // 1. Realtime active users (also validates auth immediately)
                var realtimeResponse = await client.RunRealtimeReportAsync(new RunRealtimeReportRequest
                {
                    Property = prop,
                    Metrics = { new Metric { Name = "activeUsers" } }
                });
                int activeUsers = realtimeResponse.Rows.Count > 0 ? (int)ParseLong(realtimeResponse.Rows[0].MetricValues[0].Value) : 0;

                // 2. Run ALL analytical reports in parallel for maximum speed!
                var summaryTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Metrics =
                    {
                        new Metric { Name = "totalUsers" },
                        new Metric { Name = "newUsers" },
                        new Metric { Name = "sessions" },
                        new Metric { Name = "screenPageViews" },
                        new Metric { Name = "averageSessionDuration" },
                        new Metric { Name = "bounceRate" },
                        new Metric { Name = "engagementRate" },
                        new Metric { Name = "engagedSessions" },
                        new Metric { Name = "screenPageViewsPerSession" }
                    }
                }, "summary");

                var dailyTrendTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "date" } },
                    Metrics =
                    {
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "sessions" },
                        new Metric { Name = "screenPageViews" }
                    },
                    OrderBys = { new OrderBy { Dimension = new OrderBy.Types.DimensionOrderBy { DimensionName = "date" } } },
                    Limit = 3650
                }, "dailyTrend");

                var hourlyTrafficTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "hour" } },
                    Metrics = { new Metric { Name = "activeUsers" }, new Metric { Name = "sessions" } },
                    OrderBys = { new OrderBy { Dimension = new OrderBy.Types.DimensionOrderBy { DimensionName = "hour" } } },
                    Limit = 24
                }, "hourlyTraffic");

                var geoTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "country" }, new Dimension { Name = "city" } },
                    Metrics =
                    {
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "sessions" },
                        new Metric { Name = "engagementRate" }
                    },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "activeUsers" }, Desc = true } },
                    Limit = 30
                }, "geo");

                var pagesTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "pageTitle" }, new Dimension { Name = "pagePath" } },
                    Metrics =
                    {
                        new Metric { Name = "screenPageViews" },
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "averageSessionDuration" },
                        new Metric { Name = "bounceRate" }
                    },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "screenPageViews" }, Desc = true } },
                    Limit = 150
                }, "pages");

                var landingPagesTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "landingPage" } },
                    Metrics =
                    {
                        new Metric { Name = "sessions" },
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "bounceRate" },
                        new Metric { Name = "averageSessionDuration" }
                    },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "sessions" }, Desc = true } },
                    Limit = 25
                }, "landingPages");

                var eventsTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "eventName" } },
                    Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "eventCount" }, Desc = true } },
                    Limit = 30
                }, "events");

                var sourcesTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "sessionSource" } },
                    Metrics =
                    {
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "sessions" },
                        new Metric { Name = "engagementRate" }
                    },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "activeUsers" }, Desc = true } },
                    Limit = 30
                }, "sources");

                var campaignsTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "sessionCampaignName" }, new Dimension { Name = "sessionSource" } },
                    Metrics =
                    {
                        new Metric { Name = "activeUsers" },
                        new Metric { Name = "sessions" },
                        new Metric { Name = "engagementRate" }
                    },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "sessions" }, Desc = true } },
                    Limit = 20
                }, "campaigns");

                var osTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "operatingSystem" } },
                    Metrics = { new Metric { Name = "activeUsers" } },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "activeUsers" }, Desc = true } },
                    Limit = 10
                }, "os");

                var browserTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "browser" } },
                    Metrics = { new Metric { Name = "activeUsers" } },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "activeUsers" }, Desc = true } },
                    Limit = 10
                }, "browsers");

                var userTypeTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "newVsReturning" } },
                    Metrics = { new Metric { Name = "activeUsers" } }
                }, "userType");

                var searchTask = SafeRunReportAsync(client, new RunReportRequest
                {
                    Property = prop,
                    DateRanges = { dr() },
                    Dimensions = { new Dimension { Name = "searchTerm" } },
                    Metrics = { new Metric { Name = "eventCount" } },
                    OrderBys = { new OrderBy { Metric = new OrderBy.Types.MetricOrderBy { MetricName = "eventCount" }, Desc = true } },
                    Limit = 40
                }, "search");

                await Task.WhenAll(
                    summaryTask, dailyTrendTask, hourlyTrafficTask, geoTask, pagesTask,
                    landingPagesTask, eventsTask, sourcesTask, campaignsTask,
                    osTask, browserTask, userTypeTask, searchTask
                );

                // --- Parse Summary ---
                long totalPeriodUsers = 0, newUsersCount = 0, totalSessions = 0, totalPageViews = 0, engagedSessions = 0;
                string avgDurationStr = "00:00", bounceRateStr = "0%", engagementRateStr = "0%";
                double pagesPerSession = 0;

                if (summaryTask.Result?.Rows.Count > 0)
                {
                    var mv = summaryTask.Result.Rows[0].MetricValues;
                    totalPeriodUsers = ParseLong(mv[0].Value);
                    newUsersCount = ParseLong(mv[1].Value);
                    totalSessions = ParseLong(mv[2].Value);
                    totalPageViews = ParseLong(mv[3].Value);
                    avgDurationStr = FormatDuration(ParseDouble(mv[4].Value));
                    bounceRateStr = $"{ParseDouble(mv[5].Value) * 100:F1}%";
                    engagementRateStr = $"{ParseDouble(mv[6].Value) * 100:F1}%";
                    engagedSessions = ParseLong(mv[7].Value);
                    pagesPerSession = Math.Round(ParseDouble(mv[8].Value), 2);
                }

                // --- Parse Daily Trend ---
                var dailyTrend = new List<object>();
                if (dailyTrendTask.Result != null)
                {
                    foreach (var row in dailyTrendTask.Result.Rows)
                    {
                        var rawDate = row.DimensionValues[0].Value; // yyyyMMdd
                        string label = rawDate.Length == 8 ? $"{rawDate.Substring(6, 2)}/{rawDate.Substring(4, 2)}" : rawDate;
                        dailyTrend.Add(new
                        {
                            date = rawDate,
                            label,
                            users = ParseLong(row.MetricValues[0].Value),
                            sessions = ParseLong(row.MetricValues[1].Value),
                            views = ParseLong(row.MetricValues[2].Value)
                        });
                    }
                }

                // --- Parse Hourly Traffic ---
                var hourlyMap = new Dictionary<int, (long Users, long Sessions)>();
                if (hourlyTrafficTask.Result != null)
                {
                    foreach (var row in hourlyTrafficTask.Result.Rows)
                    {
                        if (int.TryParse(row.DimensionValues[0].Value, out int h) && h >= 0 && h < 24)
                        {
                            hourlyMap[h] = (ParseLong(row.MetricValues[0].Value), ParseLong(row.MetricValues[1].Value));
                        }
                    }
                }
                var hourlyTraffic = Enumerable.Range(0, 24).Select(h => new
                {
                    hour = $"{h:D2}:00",
                    users = hourlyMap.TryGetValue(h, out var v) ? v.Users : 0L,
                    sessions = hourlyMap.TryGetValue(h, out var s) ? s.Sessions : 0L
                }).ToList();

                // --- Parse Geo (Countries + Top 15 Cities) ---
                var countriesList = new List<object>();
                var citiesList = new List<object>();
                var countryMap = new Dictionary<string, long>();
                long totalGeoUsers = 0;

                if (geoTask.Result != null)
                {
                    foreach (var row in geoTask.Result.Rows)
                    {
                        var country = row.DimensionValues[0].Value;
                        var city = row.DimensionValues[1].Value;
                        long users = ParseLong(row.MetricValues[0].Value);
                        long sessions = ParseLong(row.MetricValues[1].Value);
                        double engRate = Math.Round(ParseDouble(row.MetricValues[2].Value) * 100, 1);

                        if (!string.IsNullOrEmpty(city) && city != "(not set)" && citiesList.Count < 15)
                        {
                            citiesList.Add(new { name = city, country, users, sessions, engagementRate = $"{engRate}%" });
                        }
                        countryMap[country] = countryMap.GetValueOrDefault(country) + users;
                        totalGeoUsers += users;
                    }
                    if (totalGeoUsers > 0)
                    {
                        foreach (var kvp in countryMap.OrderByDescending(x => x.Value).Take(8))
                        {
                            var percent = Math.Round((double)kvp.Value / totalGeoUsers * 100, 1);
                            var countryName = kvp.Key == "Egypt" ? "مصر" : kvp.Key == "Saudi Arabia" ? "السعودية" : kvp.Key;
                            countriesList.Add(new { name = countryName, users = kvp.Value, percent = $"{percent}%" });
                        }
                    }
                }

                // --- SQL Enrichment: Real Arabic Product Names, Stock, Actual Units Sold & Search Demand Gap ---
                var productSlugMap = new Dictionary<string, (int Id, string NameAr, string SKU, int Stock, decimal Price)>(StringComparer.OrdinalIgnoreCase);
                var productSoldMap = new Dictionary<int, int>();
                var inStockProductsForSearch = new List<(string NameAr, string NameEn, string CatAr)>();

                try
                {
                    using var enrichScope = _scopeFactory.CreateScope();
                    var enrichDb = enrichScope.ServiceProvider.GetService<AppDbContext>();
                    if (enrichDb != null)
                    {
                        var allProds = await enrichDb.Products.AsNoTracking()
                            .Select(p => new
                            {
                                p.Id,
                                p.Slug,
                                p.NameAr,
                                p.NameEn,
                                p.SKU,
                                p.TotalStock,
                                p.Status,
                                Price = p.OnlineDiscountPrice ?? p.OnlinePrice ?? p.DiscountPrice ?? p.Price,
                                CatAr = p.Category != null ? p.Category.NameAr : ""
                            })
                            .ToListAsync();

                        foreach (var p in allProds)
                        {
                            if (!string.IsNullOrWhiteSpace(p.Slug))
                            {
                                var key = p.Slug.Trim().ToLowerInvariant();
                                if (!productSlugMap.ContainsKey(key))
                                    productSlugMap[key] = (p.Id, string.IsNullOrWhiteSpace(p.NameAr) ? p.NameEn : p.NameAr, p.SKU ?? "", p.TotalStock, p.Price);
                            }
                            if (p.Status == Sportive.API.Models.ProductStatus.Active && p.TotalStock > 0)
                            {
                                inStockProductsForSearch.Add((p.NameAr ?? "", p.NameEn ?? "", p.CatAr ?? ""));
                            }
                        }

                        var salesQuery = enrichDb.OrderItems.AsNoTracking()
                            .Where(oi => oi.ProductId.HasValue
                                && oi.Order.Source == Sportive.API.Models.OrderSource.Website
                                && !oi.Order.OrderNumber.EndsWith("-RTN")
                                && oi.Order.Status != Sportive.API.Models.OrderStatus.Cancelled
                                && oi.Order.Status != Sportive.API.Models.OrderStatus.Returned);
                        if (startDate.HasValue) salesQuery = salesQuery.Where(oi => oi.Order.CreatedAt >= startDate.Value.Date);
                        if (endDate.HasValue)
                        {
                            var endInc = endDate.Value.Date.AddDays(1).AddTicks(-1);
                            salesQuery = salesQuery.Where(oi => oi.Order.CreatedAt <= endInc);
                        }

                        var soldAgg = await salesQuery
                            .GroupBy(oi => oi.ProductId!.Value)
                            .Select(g => new { ProductId = g.Key, Units = g.Sum(x => x.Quantity - x.ReturnedQuantity) })
                            .ToListAsync();
                        foreach (var s in soldAgg)
                            productSoldMap[s.ProductId] = s.Units > 0 ? s.Units : 0;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "GA4 SQL product enrichment failed");
                }

                // --- Parse Top Pages & Top Viewed Products (with real Arabic names, stock, sales & conversion!) ---
                var topPages = new List<object>();
                var topProducts = new List<object>();
                var productOpportunities = new List<object>();

                if (pagesTask.Result != null)
                {
                    foreach (var row in pagesTask.Result.Rows)
                    {
                        var title = row.DimensionValues[0].Value;
                        var path = row.DimensionValues[1].Value;
                        long views = ParseLong(row.MetricValues[0].Value);
                        long users = ParseLong(row.MetricValues[1].Value);
                        string avgDur = FormatDuration(ParseDouble(row.MetricValues[2].Value));
                        double bounce = Math.Round(ParseDouble(row.MetricValues[3].Value) * 100, 1);

                        bool isAdminPage = path.Contains("/admin", StringComparison.OrdinalIgnoreCase) ||
                                           path.Contains("/pos", StringComparison.OrdinalIgnoreCase) ||
                                           path.Contains("/dashboard", StringComparison.OrdinalIgnoreCase) ||
                                           path.StartsWith("admin", StringComparison.OrdinalIgnoreCase);
                        if (isAdminPage) continue;

                        var friendlyTitle = FriendlyPageLabel(path, title, productSlugMap);

                        if (topPages.Count < 12)
                        {
                            topPages.Add(new { path, title = friendlyTitle, views, users, avgDuration = avgDur, bounceRate = $"{bounce}%" });
                        }

                        var slug = ExtractProductSlug(path);
                        if (slug != null)
                        {
                            bool found = productSlugMap.TryGetValue(slug, out var prod);
                            int soldUnits = found && productSoldMap.TryGetValue(prod.Id, out var uSold) ? uSold : 0;
                            double convRate = users > 0 ? Math.Round((double)soldUnits / users * 100, 2) : 0.0;
                            string displayName = found && !string.IsNullOrWhiteSpace(prod.NameAr) ? prod.NameAr : friendlyTitle;

                            if (topProducts.Count < 25)
                            {
                                topProducts.Add(new
                                {
                                    productId = found ? prod.Id : (int?)null,
                                    sku = found ? prod.SKU : "",
                                    name = displayName,
                                    path,
                                    views,
                                    users,
                                    avgDuration = avgDur,
                                    bounceRate = $"{bounce}%",
                                    price = found ? prod.Price : 0m,
                                    stock = found ? prod.Stock : (int?)null,
                                    soldUnits,
                                    conversionRate = convRate
                                });
                            }

                            if (found && productOpportunities.Count < 60)
                            {
                                if (prod.Stock <= 3 && views >= 80)
                                {
                                    productOpportunities.Add(new
                                    {
                                        productId = prod.Id,
                                        path,
                                        type = "out_of_stock",
                                        severity = "critical",
                                        name = displayName,
                                        sku = prod.SKU,
                                        price = prod.Price,
                                        views,
                                        users,
                                        soldUnits,
                                        stock = prod.Stock,
                                        conversionRate = convRate,
                                        bounceRate = $"{bounce}%",
                                        messageAr = prod.Stock == 0
                                            ? $"نفذ من المخزون رغم مشاهدته {views:N0} مرة — أوقف الإعلان أو أعد التوفير فوراً!"
                                            : $"المخزون أوشك على النفاد ({prod.Stock} قطع فقط) مع {views:N0} مشاهدة!"
                                    });
                                }
                                else if (users >= 100 && convRate < 0.8)
                                {
                                    productOpportunities.Add(new
                                    {
                                        productId = prod.Id,
                                        path,
                                        type = "low_conversion",
                                        severity = "warning",
                                        name = displayName,
                                        sku = prod.SKU,
                                        price = prod.Price,
                                        views,
                                        users,
                                        soldUnits,
                                        stock = prod.Stock,
                                        conversionRate = convRate,
                                        bounceRate = $"{bounce}%",
                                        messageAr = $"مشاهدات عالية ({views:N0}) وتحويل ضعيف ({convRate}%) — راجع السعر أو المقاسات المتاحة أو صور المنتج."
                                    });
                                }
                                else if (convRate >= 2.0 && soldUnits >= 4 && prod.Stock >= 5)
                                {
                                    productOpportunities.Add(new
                                    {
                                        productId = prod.Id,
                                        path,
                                        type = "scale_winner",
                                        severity = "opportunity",
                                        name = displayName,
                                        sku = prod.SKU,
                                        price = prod.Price,
                                        views,
                                        users,
                                        soldUnits,
                                        stock = prod.Stock,
                                        conversionRate = convRate,
                                        bounceRate = $"{bounce}%",
                                        messageAr = $"منتج نجم بتحويل ممتاز ({convRate}%) ومخزون جاهز ({prod.Stock} قطعة) — مرشح لزيادة ميزانية الإعلانات!"
                                    });
                                }
                            }
                        }
                    }
                }

                // --- Parse Landing Pages (with friendly Arabic names) ---
                var landingPages = new List<object>();
                if (landingPagesTask.Result != null)
                {
                    foreach (var row in landingPagesTask.Result.Rows)
                    {
                        var path = row.DimensionValues[0].Value;
                        if (string.IsNullOrWhiteSpace(path) || path == "(not set)") continue;
                        if (path.Contains("/admin", StringComparison.OrdinalIgnoreCase) || path.Contains("/dashboard", StringComparison.OrdinalIgnoreCase) || path.Contains("/pos", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (landingPages.Count < 10)
                        {
                            landingPages.Add(new
                            {
                                path,
                                title = FriendlyPageLabel(path, path, productSlugMap),
                                sessions = ParseLong(row.MetricValues[0].Value),
                                users = ParseLong(row.MetricValues[1].Value),
                                bounceRate = $"{Math.Round(ParseDouble(row.MetricValues[2].Value) * 100, 1)}%",
                                avgDuration = FormatDuration(ParseDouble(row.MetricValues[3].Value))
                            });
                        }
                    }
                }

                // --- Parse Events & E-Commerce Funnel ---
                var eventsMap = new Dictionary<string, (long Count, long Users)>(StringComparer.OrdinalIgnoreCase);
                var topEvents = new List<object>();
                if (eventsTask.Result != null)
                {
                    foreach (var row in eventsTask.Result.Rows)
                    {
                        var evName = row.DimensionValues[0].Value;
                        long evCount = ParseLong(row.MetricValues[0].Value);
                        long evUsers = ParseLong(row.MetricValues[1].Value);
                        eventsMap[evName] = (evCount, evUsers);
                        if (topEvents.Count < 12)
                        {
                            topEvents.Add(new { name = evName, count = evCount, users = evUsers });
                        }
                    }
                }

                long GetEvCount(params string[] names)
                {
                    foreach (var n in names)
                        if (eventsMap.TryGetValue(n, out var v)) return v.Count;
                    return 0;
                }
                long GetEvUsers(params string[] names)
                {
                    foreach (var n in names)
                        if (eventsMap.TryGetValue(n, out var v)) return v.Users;
                    return 0;
                }

                var ecommerceFunnel = new
                {
                    pageViews = GetEvCount("page_view"),
                    pageViewUsers = GetEvUsers("page_view"),
                    viewItem = GetEvCount("view_item"),
                    viewItemUsers = GetEvUsers("view_item"),
                    addToCart = GetEvCount("add_to_cart"),
                    addToCartUsers = GetEvUsers("add_to_cart"),
                    beginCheckout = GetEvCount("begin_checkout"),
                    beginCheckoutUsers = GetEvUsers("begin_checkout"),
                    purchase = GetEvCount("purchase"),
                    purchaseUsers = GetEvUsers("purchase"),
                    searches = GetEvCount("search", "view_search_results")
                };

                // --- Parse Deduplicated Traffic Sources (Merges m.facebook.com + l.facebook.com + facebook!) ---
                var sourceAgg = new Dictionary<string, (long Users, long Sessions, double WeightedEng)>();
                long totalSourceUsers = 0;
                if (sourcesTask.Result != null)
                {
                    foreach (var row in sourcesTask.Result.Rows)
                    {
                        var normName = NormalizeTrafficSourceName(row.DimensionValues[0].Value);
                        long u = ParseLong(row.MetricValues[0].Value);
                        long s = ParseLong(row.MetricValues[1].Value);
                        double eng = ParseDouble(row.MetricValues[2].Value);

                        if (sourceAgg.TryGetValue(normName, out var ex))
                            sourceAgg[normName] = (ex.Users + u, ex.Sessions + s, ex.WeightedEng + (eng * s));
                        else
                            sourceAgg[normName] = (u, s, eng * s);

                        totalSourceUsers += u;
                    }
                }
                var trafficSources = sourceAgg
                    .OrderByDescending(x => x.Value.Users)
                    .Take(10)
                    .Select(kvp => new
                    {
                        name = kvp.Key,
                        users = kvp.Value.Users,
                        sessions = kvp.Value.Sessions,
                        percent = totalSourceUsers > 0 ? $"{Math.Round((double)kvp.Value.Users / totalSourceUsers * 100, 1)}%" : "0%",
                        engagementRate = kvp.Value.Sessions > 0 ? $"{Math.Round(kvp.Value.WeightedEng / kvp.Value.Sessions * 100, 1)}%" : "0%"
                    })
                    .ToArray();

                // --- Parse Campaigns (UTM) ---
                var campaignsList = new List<object>();
                if (campaignsTask.Result != null)
                {
                    foreach (var row in campaignsTask.Result.Rows)
                    {
                        var camp = row.DimensionValues[0].Value;
                        var src = NormalizeTrafficSourceName(row.DimensionValues[1].Value);
                        if (string.IsNullOrWhiteSpace(camp) || camp == "(not set)" || camp == "(direct)" || camp == "(organic)" || camp == "(referral)")
                            continue;

                        if (campaignsList.Count < 10)
                        {
                            campaignsList.Add(new
                            {
                                campaign = camp,
                                source = src,
                                users = ParseLong(row.MetricValues[0].Value),
                                sessions = ParseLong(row.MetricValues[1].Value),
                                engagementRate = $"{Math.Round(ParseDouble(row.MetricValues[2].Value) * 100, 1)}%"
                            });
                        }
                    }
                }

                // --- Parse OS & Devices ---
                var osList = new List<object>();
                string mobilePercent = "0%", desktopPercent = "0%";
                if (osTask.Result != null)
                {
                    long totalOsUsers = 0, mobileUsers = 0, desktopUsers = 0;
                    var osMap = new Dictionary<string, long>();
                    foreach (var row in osTask.Result.Rows)
                    {
                        var osName = row.DimensionValues[0].Value;
                        long u = ParseLong(row.MetricValues[0].Value);
                        osMap[osName] = osMap.GetValueOrDefault(osName) + u;
                        totalOsUsers += u;
                        var cat = osName.ToLowerInvariant();
                        if (cat.Contains("android") || cat.Contains("ios")) mobileUsers += u;
                        else desktopUsers += u;
                    }
                    if (totalOsUsers > 0)
                    {
                        mobilePercent = $"{Math.Round((double)mobileUsers / totalOsUsers * 100)}%";
                        desktopPercent = $"{Math.Round((double)desktopUsers / totalOsUsers * 100)}%";
                        foreach (var kvp in osMap.OrderByDescending(x => x.Value).Take(6))
                        {
                            osList.Add(new
                            {
                                name = kvp.Key,
                                users = kvp.Value,
                                percent = $"{Math.Round((double)kvp.Value / totalOsUsers * 100, 1)}%"
                            });
                        }
                    }
                }

                // --- Parse Browsers ---
                var browserList = new List<object>();
                if (browserTask.Result != null)
                {
                    long totalBrowserUsers = 0;
                    var browserMap = new Dictionary<string, long>();
                    foreach (var row in browserTask.Result.Rows)
                    {
                        var bName = row.DimensionValues[0].Value;
                        long u = ParseLong(row.MetricValues[0].Value);
                        browserMap[bName] = browserMap.GetValueOrDefault(bName) + u;
                        totalBrowserUsers += u;
                    }
                    if (totalBrowserUsers > 0)
                    {
                        foreach (var kvp in browserMap.OrderByDescending(x => x.Value).Take(6))
                        {
                            browserList.Add(new
                            {
                                name = kvp.Key,
                                users = kvp.Value,
                                percent = $"{Math.Round((double)kvp.Value / totalBrowserUsers * 100, 1)}%"
                            });
                        }
                    }
                }

                // --- Parse New vs Returning ---
                string newPercent = "0%", returningPercent = "0%";
                if (userTypeTask.Result != null)
                {
                    long nUsers = 0, rUsers = 0, totalType = 0;
                    foreach (var row in userTypeTask.Result.Rows)
                    {
                        var type = row.DimensionValues[0].Value.ToLowerInvariant();
                        long u = ParseLong(row.MetricValues[0].Value);
                        totalType += u;
                        if (type.Contains("new")) nUsers += u;
                        else rUsers += u;
                    }
                    if (totalType > 0)
                    {
                        double nPct = Math.Round((double)nUsers / totalType * 100, 1);
                        newPercent = $"{nPct}%";
                        returningPercent = $"{Math.Round(100.0 - nPct, 1)}%";
                    }
                }

                // --- Parse Top 20 Search Terms ---
                var searchTermsList = new List<object>();
                if (searchTask.Result != null)
                {
                    foreach (var row in searchTask.Result.Rows)
                    {
                        var term = row.DimensionValues[0].Value?.Trim();
                        if (string.IsNullOrWhiteSpace(term) || term == "(not set)") continue;
                        bool isEmployeeCode = Regex.IsMatch(term, @"^(SPT|ORD|INV|POS|RET)-\d+", RegexOptions.IgnoreCase) ||
                                              term.StartsWith("admin", StringComparison.OrdinalIgnoreCase) ||
                                              term.StartsWith("pos", StringComparison.OrdinalIgnoreCase) ||
                                              term.StartsWith("test", StringComparison.OrdinalIgnoreCase);
                        if (!isEmployeeCode && searchTermsList.Count < 20)
                        {
                            int matchingInStock = inStockProductsForSearch.Count(p =>
                                p.NameAr.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                                p.NameEn.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                                p.CatAr.Contains(term, StringComparison.OrdinalIgnoreCase));
                            searchTermsList.Add(new { term, count = ParseLong(row.MetricValues[0].Value), matchingInStock });
                        }
                    }
                }

                var result = new
                {
                    isConnected = true,
                    isMock = false,
                    propertyId = _propertyId,
                    activeUsers,
                    totalUsers = totalPeriodUsers,
                    newUsers = newUsersCount,
                    sessions = totalSessions,
                    screenPageViews = totalPageViews,
                    engagedSessions,
                    engagementRate = engagementRateStr,
                    pagesPerSession,
                    sessionDuration = avgDurationStr,
                    bounceRate = bounceRateStr,
                    devices = new { mobile = mobilePercent, desktop = desktopPercent },
                    userLoyalty = new { newPercent, returningPercent },
                    dailyTrend,
                    hourlyTraffic,
                    ecommerceFunnel,
                    topEvents,
                    countries = countriesList.ToArray(),
                    cities = citiesList,
                    topPages,
                    topProducts,
                    productOpportunities,
                    landingPages,
                    trafficSources,
                    campaigns = campaignsList,
                    operatingSystems = osList,
                    browsers = browserList,
                    searchTerms = searchTermsList
                };

                _cache.Set(cacheKey, result, TimeSpan.FromMinutes(2));
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching GA4 stats");
                return GetDisconnectedResult(ex.Message);
            }
        }

        private object GetDisconnectedResult(string errorMsg = "No Error")
        {
            return new
            {
                isConnected = false,
                isMock = true,
                propertyId = _propertyId,
                error = errorMsg,
                activeUsers = 0,
                totalUsers = 0,
                newUsers = 0,
                sessions = 0,
                screenPageViews = 0,
                engagedSessions = 0,
                engagementRate = "0%",
                pagesPerSession = 0,
                sessionDuration = "00:00",
                bounceRate = "0%",
                devices = new { mobile = "0%", desktop = "0%" },
                userLoyalty = new { newPercent = "0%", returningPercent = "0%" },
                dailyTrend = Array.Empty<object>(),
                hourlyTraffic = Array.Empty<object>(),
                ecommerceFunnel = new
                {
                    pageViews = 0, pageViewUsers = 0,
                    viewItem = 0, viewItemUsers = 0,
                    addToCart = 0, addToCartUsers = 0,
                    beginCheckout = 0, beginCheckoutUsers = 0,
                    purchase = 0, purchaseUsers = 0,
                    searches = 0
                },
                topEvents = Array.Empty<object>(),
                countries = Array.Empty<object>(),
                cities = Array.Empty<object>(),
                topPages = Array.Empty<object>(),
                topProducts = Array.Empty<object>(),
                productOpportunities = Array.Empty<object>(),
                landingPages = Array.Empty<object>(),
                trafficSources = Array.Empty<object>(),
                campaigns = Array.Empty<object>(),
                operatingSystems = Array.Empty<object>(),
                browsers = Array.Empty<object>(),
                searchTerms = Array.Empty<object>()
            };
        }
    }
}
