using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Hubs;

[Authorize]
public class NotificationHub : Hub
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, (string UserId, string UserName)>> _whatsAppChatViewers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _connectionActiveChat = new(StringComparer.Ordinal);

    private readonly Sportive.API.Interfaces.ITenantContext _tenantContext;
    private readonly IServiceScopeFactory _scopeFactory;

    public NotificationHub(
        Sportive.API.Interfaces.ITenantContext tenantContext,
        IServiceScopeFactory scopeFactory)
    {
        _tenantContext = tenantContext;
        _scopeFactory = scopeFactory;
    }

    private string GetPrefix() => _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";

    public override async Task OnConnectedAsync()
    {
        var userId = Context.UserIdentifier;
        var prefix = GetPrefix();
        var connectionId = Context.ConnectionId;

        await Groups.AddToGroupAsync(connectionId, $"{prefix}_All");
        await Groups.AddToGroupAsync(connectionId, "global_All");

        if (!string.IsNullOrEmpty(userId))
        {
            await Groups.AddToGroupAsync(connectionId, $"{prefix}_{userId}");
            await Groups.AddToGroupAsync(connectionId, $"global_{userId}");
        }

        // Admin / Staff group (never include regular storefront customers)
        bool isAdminOrStaff = AppRoles.StaffRoles.Any(r => Context.User?.IsInRole(r) == true);

        if (isAdminOrStaff)
        {
            await Groups.AddToGroupAsync(connectionId, $"{prefix}_Admin");

            // 🖨️ AUTO CATCH-UP PRINT: Send all unprinted store orders to the newly connected print agent
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500); // Give connection time to settle
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                    var pendingStatuses = new[] { OrderStatus.Pending, OrderStatus.Confirmed, OrderStatus.Processing, OrderStatus.ReadyForPickup };
                    var cutoffDate = DateTime.UtcNow.AddDays(-7);

                    var unprintedOrders = await db.Orders
                        .Where(o => !o.IsPrinted 
                                 && o.CreatedAt >= cutoffDate 
                                 && pendingStatuses.Contains(o.Status) 
                                 && o.Source != OrderSource.POS)
                        .OrderBy(o => o.CreatedAt)
                        .Take(20)
                        .ToListAsync();

                    foreach (var order in unprintedOrders)
                    {
                        await Clients.Client(connectionId).SendAsync("ReceiveNewOrderToPrint", order.Id);
                        order.IsPrinted = true;
                        order.PrintedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync();
                        await Task.Delay(800);
                    }
                }
                catch
                {
                    // Fail-safe silence for hub background task
                }
            });
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.UserIdentifier;
        var prefix = GetPrefix();

        await LeaveCurrentWhatsAppChatAsync(prefix);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"{prefix}_All");

        if (!string.IsNullOrEmpty(userId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"{prefix}_{userId}");
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinWhatsAppChat(string phone, string? viewerName = null)
    {
        var normalized = NormalizePhoneKey(phone);
        if (string.IsNullOrEmpty(normalized)) return;

        var prefix = GetPrefix();
        var key = $"{prefix}:{normalized}";
        var connectionId = Context.ConnectionId;
        var userId = Context.UserIdentifier ?? connectionId;
        var userName = !string.IsNullOrWhiteSpace(viewerName)
            ? viewerName.Trim()
            : (Context.User?.FindFirstValue(ClaimTypes.Name) ?? Context.User?.FindFirstValue("fullName") ?? "موظف");

        if (_connectionActiveChat.TryGetValue(connectionId, out var prevKey) && !string.Equals(prevKey, key, StringComparison.OrdinalIgnoreCase))
        {
            await RemoveConnectionFromChatAsync(prevKey, connectionId, prefix);
        }

        var viewersMap = _whatsAppChatViewers.GetOrAdd(key, _ => new ConcurrentDictionary<string, (string, string)>(StringComparer.Ordinal));
        viewersMap[connectionId] = (userId, userName);
        _connectionActiveChat[connectionId] = key;

        await BroadcastChatViewersAsync(prefix, normalized, viewersMap);
    }

    public async Task LeaveWhatsAppChat(string? phone = null)
    {
        var prefix = GetPrefix();
        if (!string.IsNullOrWhiteSpace(phone))
        {
            var normalized = NormalizePhoneKey(phone);
            if (!string.IsNullOrEmpty(normalized))
            {
                await RemoveConnectionFromChatAsync($"{prefix}:{normalized}", Context.ConnectionId, prefix);
                return;
            }
        }
        await LeaveCurrentWhatsAppChatAsync(prefix);
    }

    private async Task LeaveCurrentWhatsAppChatAsync(string prefix)
    {
        if (_connectionActiveChat.TryRemove(Context.ConnectionId, out var prevKey))
        {
            await RemoveConnectionFromChatAsync(prevKey, Context.ConnectionId, prefix);
        }
    }

    private async Task RemoveConnectionFromChatAsync(string key, string connectionId, string prefix)
    {
        if (_whatsAppChatViewers.TryGetValue(key, out var viewersMap))
        {
            viewersMap.TryRemove(connectionId, out _);
            if (viewersMap.IsEmpty)
                _whatsAppChatViewers.TryRemove(key, out _);

            var colonIdx = key.IndexOf(':');
            var phone = colonIdx >= 0 ? key[(colonIdx + 1)..] : key;
            await BroadcastChatViewersAsync(prefix, phone, viewersMap);
        }
    }

    private Task BroadcastChatViewersAsync(string prefix, string phone, ConcurrentDictionary<string, (string UserId, string UserName)> viewersMap)
    {
        var distinctViewers = viewersMap.Values
            .GroupBy(v => v.UserId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { userId = g.Key, userName = g.First().UserName })
            .ToList();

        return Clients.Group($"{prefix}_Admin").SendAsync("WhatsAppChatViewersChanged", new
        {
            phone,
            viewers = distinctViewers
        });
    }

    private static string NormalizePhoneKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("20") && digits.Length >= 12) digits = digits[2..];
        if (digits.StartsWith("01") && digits.Length == 11) return digits;
        if (digits.Length == 10 && digits.StartsWith("1")) return "0" + digits;
        return digits;
    }
}
