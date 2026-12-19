using System.Security.Claims;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Services;

using Sportive.API.Extensions;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.Inventory, requireEdit: true)]
public class InventoryAdjustmentsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IInventoryService _inventory;
    private readonly ITranslator _t;
    private readonly IAuditService _audit;

    public InventoryAdjustmentsController(AppDbContext db, IInventoryService inventory, ITranslator t, IAuditService audit)
    {
        _db = db;
        _inventory = inventory;
        _t = t;
        _audit = audit;
    }

    /// <summary>
    /// Quick stock adjustment for a single item
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Adjust([FromBody] QuickAdjustmentDto dto)
    {
        if (dto.Quantity == 0) return BadRequest(new { message = _t.Get("Inventory.AdjustmentZeroQty") });

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedWarehouseId = canViewAll ? dto.WarehouseId : (User.GetWarehouseId() ?? dto.WarehouseId);

        await _inventory.LogMovementAsync(
            InventoryMovementType.Adjustment,
            dto.Quantity,
            dto.ProductId,
            dto.ProductVariantId,
            "MANUAL-ADJ",
            dto.Note ?? _t.Get("Inventory.ManualAdminAdjustment"),
            User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            warehouseId: isolatedWarehouseId
        );

        await _db.SaveChangesAsync();
        
        try { await _audit.LogChangeAsync<QuickAdjustmentDto>("InventoryAdjustment", "Inventory", dto.ProductId?.ToString() ?? dto.ProductVariantId?.ToString() ?? "0", null, dto, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var actor = User.FindFirstValue(ClaimTypes.Name) ?? "مستخدم";
                string? prodName = null;
                int? pid = dto.ProductId;
                if (!pid.HasValue && dto.ProductVariantId.HasValue)
                {
                    var v = await _db.ProductVariants.Where(x => x.Id == dto.ProductVariantId.Value).Select(x => new { x.ProductId }).FirstOrDefaultAsync();
                    pid = v?.ProductId;
                }
                if (pid.HasValue)
                    prodName = await _db.Products.Where(p => p.Id == pid.Value).Select(p => p.NameAr ?? p.NameEn).FirstOrDefaultAsync();

                var sign = dto.Quantity > 0 ? "+" : "";
                var prodLabel = !string.IsNullOrWhiteSpace(prodName) ? $"{prodName} • " : "";
                var noteLabel = !string.IsNullOrWhiteSpace(dto.Note) ? $" • السبب: {dto.Note}" : "";
                await notifySvc.SendAsync(null,
                    $"⚖️ تسوية مخزنية يدوية ({sign}{dto.Quantity})",
                    $"⚖️ Manual Stock Adjustment ({sign}{dto.Quantity})",
                    $"{prodLabel}الكمية: {sign}{dto.Quantity} • بواسطة: {actor}{noteLabel}",
                    $"{prodLabel}Qty: {sign}{dto.Quantity} • By: {actor}",
                    "StockAlert", pid, link: pid.HasValue ? $"/admin/products/edit/{pid.Value}" : "/admin/products", excludeUserId: actorId);
            }
        }
        catch { }

        return Ok(new { message = _t.Get("Inventory.AdjustmentSuccess") });
    }
}

public record QuickAdjustmentDto(int? ProductId, int? ProductVariantId, int Quantity, string? Note, int? WarehouseId = null);
