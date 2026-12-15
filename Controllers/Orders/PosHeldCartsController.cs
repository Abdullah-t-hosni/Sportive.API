using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Hubs;
using Sportive.API.Interfaces;
using Sportive.API.Models;

namespace Sportive.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class PosHeldCartsController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<NotificationHub>? _hubContext;
        private readonly ITenantContext? _tenantContext;

        public PosHeldCartsController(
            AppDbContext context,
            IHubContext<NotificationHub>? hubContext = null,
            ITenantContext? tenantContext = null)
        {
            _context = context;
            _hubContext = hubContext;
            _tenantContext = tenantContext;
        }

        private async Task BroadcastHeldCartsUpdatedAsync()
        {
            if (_hubContext == null) return;
            try
            {
                var prefix = _tenantContext?.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";
                await _hubContext.Clients.Group($"{prefix}_Admin").SendAsync("HeldCartsUpdated");
            }
            catch { }
        }

        private bool IsCustomerOnlyUser()
        {
            var roles = User.Claims
                .Where(c => c.Type == ClaimTypes.Role || c.Type == "role" || c.Type.EndsWith("/role", System.StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();

            return roles.Count == 0 || roles.All(r => r.Equals(AppRoles.Customer, System.StringComparison.OrdinalIgnoreCase));
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            if (IsCustomerOnlyUser())
                return Forbid();

            var carts = await _context.PosHeldCarts
                .AsNoTracking()
                .OrderByDescending(c => c.CreatedAt)
                .Take(100)
                .Select(c => new PosHeldCartDto
                {
                    Id = c.Id,
                    ReferenceId = c.ReferenceId,
                    Name = c.Name,
                    Phone = c.Phone,
                    ItemsJson = c.ItemsJson,
                    Total = c.Total,
                    CreatedAt = c.CreatedAt
                })
                .ToListAsync();

            return Ok(new { items = carts });
        }

        private static string ClampString(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var trimmed = value.Trim();
            return trimmed.Length <= maxLen ? trimmed : trimmed.Substring(0, maxLen);
        }

        private static bool HasValidHeldItemsJson(string? itemsJson)
        {
            if (string.IsNullOrWhiteSpace(itemsJson)) return false;
            try
            {
                using var doc = JsonDocument.Parse(itemsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    return doc.RootElement.GetArrayLength() > 0;
                }
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("items", out var nested) &&
                    nested.ValueKind == JsonValueKind.Array)
                {
                    return nested.GetArrayLength() > 0;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreatePosHeldCartDto dto)
        {
            if (IsCustomerOnlyUser())
                return Forbid();

            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            if (!HasValidHeldItemsJson(dto.ItemsJson))
                return BadRequest(new { message = "قائمة أصناف الفاتورة المعلقة فارغة أو غير صالحة." });

            var refId = string.IsNullOrWhiteSpace(dto.ReferenceId)
                ? System.Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant()
                : ClampString(dto.ReferenceId, 50);

            var cleanName = string.IsNullOrWhiteSpace(dto.Name)
                ? "Customer"
                : ClampString(dto.Name, 100);

            var cleanPhone = string.IsNullOrWhiteSpace(dto.Phone)
                ? null
                : ClampString(dto.Phone, 20);

            var cart = new PosHeldCart
            {
                ReferenceId = refId,
                Name = cleanName,
                Phone = cleanPhone,
                ItemsJson = dto.ItemsJson,
                Total = dto.Total
            };

            _context.PosHeldCarts.Add(cart);
            await _context.SaveChangesAsync();
            await BroadcastHeldCartsUpdatedAsync();

            return Ok(new PosHeldCartDto
            {
                Id = cart.Id,
                ReferenceId = cart.ReferenceId,
                Name = cart.Name,
                Phone = cart.Phone,
                ItemsJson = cart.ItemsJson,
                Total = cart.Total,
                CreatedAt = cart.CreatedAt
            });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            if (IsCustomerOnlyUser())
                return Forbid();

            var cart = await _context.PosHeldCarts.FindAsync(id);
            if (cart == null) return NotFound();

            var dto = new PosHeldCartDto
            {
                Id = cart.Id,
                ReferenceId = cart.ReferenceId,
                Name = cart.Name,
                Phone = cart.Phone,
                ItemsJson = cart.ItemsJson,
                Total = cart.Total,
                CreatedAt = cart.CreatedAt
            };

            _context.PosHeldCarts.Remove(cart);
            await _context.SaveChangesAsync();
            await BroadcastHeldCartsUpdatedAsync();

            return Ok(dto);
        }
    }
}
