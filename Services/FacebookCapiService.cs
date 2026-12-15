using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Services;

public interface IFacebookCapiService
{
    Task SendPurchaseEventAsync(Order order, string clientIp, string userAgent, string? fbp, string? fbc, string? eventSourceUrl = null);
    Task SendEventAsync(string eventName, string eventId, string clientIp, string userAgent, string? fbp, string? fbc, object? customData = null, object? userData = null, string? eventSourceUrl = null);
    Task<List<object>> GetAdAccountCampaignsAsync(string? adAccountId = null, DateTime? startDate = null, DateTime? endDate = null);
}

public class FacebookCapiService : IFacebookCapiService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly HttpClient _httpClient;
    private readonly ILogger<FacebookCapiService> _logger;

    public FacebookCapiService(IServiceScopeFactory scopeFactory, HttpClient httpClient, ILogger<FacebookCapiService> logger)
    {
        _scopeFactory = scopeFactory;
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task SendPurchaseEventAsync(Order order, string clientIp, string userAgent, string? fbp, string? fbc, string? eventSourceUrl = null)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var settings = await db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);
            if (settings == null || string.IsNullOrEmpty(settings.FacebookPixelId) || string.IsNullOrEmpty(settings.FacebookCapiToken))
            {
                return; // CAPI not configured
            }

            var url = $"https://graph.facebook.com/v20.0/{settings.FacebookPixelId}/events";
            var unixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var eventData = new
            {
                data = new[]
                {
                    new
                    {
                        event_name = "Purchase",
                        event_time = unixTime,
                        action_source = "website",
                        event_source_url = eventSourceUrl,
                        event_id = order.OrderNumber,
                        user_data = new
                        {
                            client_ip_address = clientIp,
                            client_user_agent = userAgent,
                            em = HashData(order.Customer?.Email),
                            ph = HashData(order.Customer?.Phone),
                            fn = HashData(GetFirstName(order.Customer?.FullName)),
                            ln = HashData(GetLastName(order.Customer?.FullName)),
                            ct = HashData(order.DeliveryAddress?.City),
                            country = HashData("eg"), // Default to Egypt, or extract from address if needed
                            external_id = HashData(order.CustomerId.ToString()),
                            fbp = fbp,
                            fbc = fbc
                        },
                        custom_data = new
                        {
                            currency = "EGP",
                            value = order.TotalAmount,
                            content_ids = order.Items?.Select(i => i.ProductId.ToString()).ToArray() ?? Array.Empty<string>(),
                            content_type = "product",
                            num_items = order.Items?.Count ?? 0
                        }
                    }
                },
                access_token = settings.FacebookCapiToken,
                test_event_code = string.IsNullOrWhiteSpace(settings.FacebookTestEventCode) ? null : settings.FacebookTestEventCode
            };

            var json = JsonSerializer.Serialize(eventData, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(url, content);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogWarning($"Facebook CAPI Error (Purchase): {error}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Facebook CAPI Purchase event");
        }
    }

    public async Task SendEventAsync(string eventName, string eventId, string clientIp, string userAgent, string? fbp, string? fbc, object? customData = null, object? userData = null, string? eventSourceUrl = null)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var settings = await db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);
            if (settings == null || string.IsNullOrEmpty(settings.FacebookPixelId) || string.IsNullOrEmpty(settings.FacebookCapiToken))
            {
                return; // CAPI not configured
            }

            var url = $"https://graph.facebook.com/v20.0/{settings.FacebookPixelId}/events";
            var unixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            object finalUserData;
            if (userData != null)
            {
                var email = GetReflectedProperty(userData, "email");
                var phone = GetReflectedProperty(userData, "phone");
                var fullName = GetReflectedProperty(userData, "fullName");
                var externalId = GetReflectedProperty(userData, "externalId");

                finalUserData = new
                {
                    client_ip_address = clientIp,
                    client_user_agent = userAgent,
                    fbp = fbp,
                    fbc = fbc,
                    em = HashData(email),
                    ph = HashData(phone),
                    fn = HashData(GetFirstName(fullName)),
                    ln = HashData(GetLastName(fullName)),
                    external_id = string.IsNullOrEmpty(externalId) ? null : HashData(externalId)
                };
            }
            else
            {
                finalUserData = new
                {
                    client_ip_address = clientIp,
                    client_user_agent = userAgent,
                    fbp = fbp,
                    fbc = fbc
                };
            }

            var eventData = new
            {
                data = new[]
                {
                    new
                    {
                        event_name = eventName,
                        event_time = unixTime,
                        action_source = "website",
                        event_source_url = eventSourceUrl,
                        event_id = eventId,
                        user_data = finalUserData,
                        custom_data = customData
                    }
                },
                access_token = settings.FacebookCapiToken,
                test_event_code = string.IsNullOrWhiteSpace(settings.FacebookTestEventCode) ? null : settings.FacebookTestEventCode
            };

            var json = JsonSerializer.Serialize(eventData, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(url, content);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogWarning($"Facebook CAPI Error ({eventName}): {error}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Facebook CAPI generic event {EventName}", eventName);
        }
    }

    private string? HashData(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        input = input.Trim().ToLowerInvariant();
        using var sha256 = SHA256.Create();
        var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    private string? GetFirstName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : null;
    }

    private string? GetLastName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[parts.Length - 1] : null;
    }

    private string? GetReflectedProperty(object obj, string propName)
    {
        try
        {
            var prop = obj.GetType().GetProperty(propName, System.Reflection.BindingFlags.IgnoreCase | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (prop == null)
            {
                // Fallback for case-insensitive dictionary lookups if passed as dictionary/json
                if (obj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (je.TryGetProperty(propName, out var val))
                    {
                        return val.GetString();
                    }
                }
                return null;
            }
            return prop.GetValue(obj)?.ToString();
        }
        catch { return null; }
    }

    public async Task<List<object>> GetAdAccountCampaignsAsync(string? adAccountId = null, DateTime? startDate = null, DateTime? endDate = null)
    {
        var result = new List<object>();
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var settings = await db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);

            if (settings == null || string.IsNullOrEmpty(settings.FacebookCapiToken))
            {
                return result;
            }

            var accountIdToUse = !string.IsNullOrWhiteSpace(adAccountId)
                ? adAccountId.Trim()
                : (!string.IsNullOrWhiteSpace(settings.FacebookAdAccountId) ? settings.FacebookAdAccountId.Trim() : (settings.FacebookPixelId ?? ""));

            if (string.IsNullOrEmpty(accountIdToUse)) return result;

            if (!accountIdToUse.StartsWith("act_") && accountIdToUse.All(char.IsDigit))
            {
                accountIdToUse = "act_" + accountIdToUse;
            }

            string insightsRange = (startDate.HasValue && endDate.HasValue)
                ? $"insights.time_range({{'since':'{startDate.Value:yyyy-MM-dd}','until':'{endDate.Value:yyyy-MM-dd}'}})"
                : "insights.date_preset(maximum)";

            var url = $"https://graph.facebook.com/v20.0/{accountIdToUse}/campaigns?fields=id,name,status,effective_status,{insightsRange}{{spend,actions,impressions,clicks,cpc,ctr}}&access_token={settings.FacebookCapiToken}";

            var response = await _httpClient.GetAsync(url);
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(content);
                if (doc.RootElement.TryGetProperty("data", out var dataArray) && dataArray.ValueKind == JsonValueKind.Array)
                {
                    int idx = 1;
                    foreach (var item in dataArray.EnumerateArray())
                    {
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() : $"حملة فيسبوك #{idx}";
                        var status = item.TryGetProperty("effective_status", out var s) ? s.GetString() : "ACTIVE";

                        decimal spendAmount = 0;
                        int ordersCount = 0;
                        long impressions = 0;
                        long clicks = 0;
                        decimal cpc = 0;
                        decimal ctr = 0;

                        if (item.TryGetProperty("insights", out var insightsProp) &&
                            insightsProp.TryGetProperty("data", out var insightsData) &&
                            insightsData.ValueKind == JsonValueKind.Array &&
                            insightsData.GetArrayLength() > 0)
                        {
                            var firstInsight = insightsData[0];
                            if (firstInsight.TryGetProperty("spend", out var spendProp) && decimal.TryParse(spendProp.GetString(), out var sVal))
                            {
                                spendAmount = Math.Round(sVal, 2);
                            }
                            if (firstInsight.TryGetProperty("impressions", out var impProp) && long.TryParse(impProp.GetString(), out var impVal))
                            {
                                impressions = impVal;
                            }
                            if (firstInsight.TryGetProperty("clicks", out var clkProp) && long.TryParse(clkProp.GetString(), out var clkVal))
                            {
                                clicks = clkVal;
                            }
                            if (firstInsight.TryGetProperty("cpc", out var cpcProp) && decimal.TryParse(cpcProp.GetString(), out var cpcVal))
                            {
                                cpc = Math.Round(cpcVal, 2);
                            }
                            if (firstInsight.TryGetProperty("ctr", out var ctrProp) && decimal.TryParse(ctrProp.GetString(), out var ctrVal))
                            {
                                ctr = Math.Round(ctrVal, 2);
                            }
                            if (firstInsight.TryGetProperty("actions", out var actionsProp) && actionsProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var act in actionsProp.EnumerateArray())
                                {
                                    var actionType = act.TryGetProperty("action_type", out var at) ? at.GetString() : "";
                                    if (actionType == "purchase" || actionType == "omni_purchase" || actionType == "offsite_conversion.fb_pixel_purchase")
                                    {
                                        if (act.TryGetProperty("value", out var actVal) && int.TryParse(actVal.GetString(), out var aVal))
                                        {
                                            ordersCount += aVal;
                                        }
                                    }
                                }
                            }
                        }

                        result.Add(new
                        {
                            id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : idx.ToString(),
                            name = name,
                            platform = (name != null && (name.ToLower().Contains("ig") || name.ToLower().Contains("instagram"))) ? "Instagram" : "Facebook",
                            spendAmount = spendAmount,
                            ordersCount = ordersCount,
                            impressions = impressions,
                            clicks = clicks,
                            cpc = cpc,
                            ctr = ctr,
                            status = status
                        });
                        idx++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching Facebook Ad Account campaigns from Graph API");
        }
        return result;
    }
}
