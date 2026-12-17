using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Interfaces;

namespace Sportive.API.Services
{
    public static class AuditQueueProcessor
    {
        private static readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);

        public static void EnqueueAuditLogs(List<AuditLog> logs, IServiceScopeFactory scopeFactory, Tenant tenant)
        {
            if (logs == null || logs.Count == 0) return;

            // Fire and forget
            _ = Task.Run(async () =>
            {
                await _semaphore.WaitAsync();
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
                    tenantContext.SetTenant(tenant);

                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    db.BypassAuditLogging = true; // Disable recursive logging

                    // 1. Get the last record's hash
                    var lastRecord = await db.AuditLogs.OrderByDescending(x => x.Id).FirstOrDefaultAsync();
                    var previousHash = lastRecord?.Hash ?? "GENESIS";

                    // 2. Resolve Configuration for Secret
                    var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                    var secret = config["Security:AuditSecret"];
                    if (string.IsNullOrEmpty(secret) || secret == "${AUDIT_SECRET}")
                    {
                        secret = Environment.GetEnvironmentVariable("AUDIT_SECRET");
                    }
                    if (string.IsNullOrEmpty(secret))
                    {
                        secret = "DefaultSecretKeyForAuditingPleaseChangeThisInProduction";
                    }

                    // 3. Compute hash and add each record
                    foreach (var log in logs)
                    {
                        // --- INJECT PRODUCT NAME FOR READABILITY ---
                        if (log.EntityType == "CartItem" || log.EntityType == "OrderItem")
                        {
                            try
                            {
                                async Task<string?> GetProductName(string? json)
                                {
                                    if (string.IsNullOrEmpty(json)) return null;
                                    var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                    if (dict != null && dict.TryGetValue("productId", out var pidObj) && pidObj != null)
                                    {
                                        if (int.TryParse(pidObj.ToString(), out int productId))
                                        {
                                            var product = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId);
                                            return product?.NameAr;
                                        }
                                    }
                                    return null;
                                }

                                var newProductName = await GetProductName(log.NewValues);
                                if (!string.IsNullOrEmpty(newProductName))
                                {
                                    var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(log.NewValues ?? "{}", new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                    if (dict != null) {
                                        dict["productName"] = newProductName;
                                        log.NewValues = System.Text.Json.JsonSerializer.Serialize(dict);
                                    }
                                }

                                var oldProductName = await GetProductName(log.OldValues);
                                if (!string.IsNullOrEmpty(oldProductName))
                                {
                                    var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(log.OldValues ?? "{}", new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                    if (dict != null) {
                                        dict["productName"] = oldProductName;
                                        log.OldValues = System.Text.Json.JsonSerializer.Serialize(dict);
                                    }
                                }
                            }
                            catch { /* Ignore parsing errors */ }
                        }
                        // -------------------------------------------

                        log.PreviousHash = previousHash;
                        var payload = $"{log.Action}{log.UserId ?? ""}{log.CreatedAt:yyyy-MM-dd HH:mm:ss}{previousHash}";
                        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(secret));
                        var hashBytes = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload));
                        log.Hash = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();

                        db.AuditLogs.Add(log);
                        previousHash = log.Hash;
                    }

                    // 4. Save to DB
                    await db.SaveChangesAsync();

                    // 5. Trigger notifications if any of the logs are critical
                    var notificationService = scope.ServiceProvider.GetService<INotificationService>();
                    if (notificationService != null)
                    {
                        foreach (var log in logs)
                        {
                            await CheckAndTriggerAlertAsync(notificationService, log.Action, log.EntityType, log.EntityId, log.UserName);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AuditQueueProcessor] Critical Error processing audit logs: {ex}");
                }
                finally
                {
                    _semaphore.Release();
                }
            });
        }

        private static async Task CheckAndTriggerAlertAsync(INotificationService notificationService, string action, string entityType, string? entityId, string? userName)
        {
            var isCritical = false;
            var alertTitleEn = "🛡️ Security Alert";
            var alertTitleAr = "🛡️ تنبيه أمني";
            var alertMsgEn = "";
            var alertMsgAr = "";
            var actorAr = !string.IsNullOrWhiteSpace(userName) ? userName : "مستخدم غير معروف";
            var actorEn = !string.IsNullOrWhiteSpace(userName) ? userName : "Unknown user";
            var idSuffixAr = !string.IsNullOrWhiteSpace(entityId) ? $" رقم ({entityId})" : "";
            var idSuffixEn = !string.IsNullOrWhiteSpace(entityId) ? $" (#{entityId})" : "";

            if (action.Contains("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                var (entityAr, entityEn) = entityType switch
                {
                    "JournalEntry" => ("قيد محاسبي", "Journal Entry"),
                    "Account" => ("حساب مالي", "Financial Account"),
                    "PaymentVoucher" => ("سند صرف", "Payment Voucher"),
                    "ReceiptVoucher" => ("سند قبض", "Receipt Voucher"),
                    "AuditLog" => ("سجل تدقيق", "Audit Log"),
                    _ => (string.Empty, string.Empty)
                };

                if (!string.IsNullOrEmpty(entityAr))
                {
                    isCritical = true;
                    alertTitleAr = $"🛡️ تنبيه أمني: حذف {entityAr}";
                    alertTitleEn = $"🛡️ Security Alert: {entityEn} Deleted";
                    alertMsgAr = $"قام المستخدم ({actorAr}) بحذف {entityAr}{idSuffixAr}. يرجى مراجعة سجل النظام.";
                    alertMsgEn = $"User ({actorEn}) deleted {entityEn}{idSuffixEn}. Please review the audit logs.";
                }
            }
            else if (action.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && entityType == "OpeningBalance")
            {
                isCritical = true;
                alertTitleAr = "🛡️ تنبيه أمني: تعديل رصيد افتتاحي";
                alertTitleEn = "🛡️ Security Alert: Opening Balance Modified";
                alertMsgAr = $"قام المستخدم ({actorAr}) بتعديل رصيد افتتاحي{idSuffixAr}. يرجى مراجعة سجل النظام.";
                alertMsgEn = $"User ({actorEn}) modified an Opening Balance{idSuffixEn}. Please review the audit logs.";
            }

            if (isCritical)
            {
                try
                {
                    int? parsedId = null;
                    if (int.TryParse(entityId, out var id)) parsedId = id;

                    await notificationService.SendAsync(
                        userId: null,
                        titleAr: alertTitleAr,
                        titleEn: alertTitleEn,
                        msgAr: alertMsgAr,
                        msgEn: alertMsgEn,
                        type: "SecurityAlert",
                        orderId: parsedId
                    );
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AuditQueueProcessor] Failed to send critical notification: {ex}");
                }
            }
        }
    }
}
