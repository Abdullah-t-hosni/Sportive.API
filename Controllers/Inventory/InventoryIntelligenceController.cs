using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Extensions;
using Sportive.API.Utils;
using System.Security.Claims;

namespace Sportive.API.Controllers;

/// <summary>
/// Inventory Intelligence Controller — Phase 2 Enhancements
/// </summary>
[ApiController]
[Route("api/operationalreports")]
[RequirePermission(ModuleKeys.ReportsMain)]
public class InventoryIntelligenceController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly AccountingCoreService _accounting;
    public InventoryIntelligenceController(AppDbContext db, AccountingCoreService accounting)
    {
        _db = db;
        _accounting = accounting;
    }

    private async Task<int?> ResolveEffectiveBranchIdAsync(int? requestedBranchId)
    {
        if (await User.HasViewAllBranchesAsync(HttpContext))
            return requestedBranchId;
        return User.GetBranchId();
    }

 
    // 13. (Payables Weekly Schedule)
    // GET /api/operationalreports/payables-schedule?weeks=4
 
    [HttpGet("payables-schedule")]
    public async Task<IActionResult> PayablesSchedule([FromQuery] int weeks = 4, [FromQuery] int? branchId = null)
    {
        weeks = Math.Clamp(weeks, 1, 52);
        var today = TimeHelper.GetBusinessDate(TimeHelper.GetEgyptTime());
        var effectiveBranchId = await ResolveEffectiveBranchIdAsync(branchId);

        var invoicesQuery = _db.PurchaseInvoices
            .AsNoTracking()
            .Include(i => i.Supplier)
            .Where(i => i.Status != PurchaseInvoiceStatus.Cancelled
                     && i.Status != PurchaseInvoiceStatus.Returned
                     && i.Status != PurchaseInvoiceStatus.Paid
                     && (i.TotalAmount - i.PaidAmount - i.ReturnedAmount) > 0);

        if (effectiveBranchId.HasValue)
        {
            invoicesQuery = invoicesQuery.Where(i => i.BranchId == effectiveBranchId.Value);
        }

        var invoices = await invoicesQuery.ToListAsync();

        var buckets = new List<object>();
        decimal grandTotal = 0;

        var overdueList = invoices
            .Where(i => i.DueDate.HasValue && i.DueDate.Value.Date < today)
            .ToList();
        var overdueTot = overdueList.Sum(i => i.RemainingAmount);
        grandTotal += overdueTot;

        buckets.Add(new
        {
            week      = 0,
            label     = "متأخرة (Overdue)",
            weekStart = (string?)null,
            weekEnd   = (string?)null,
            isOverdue = true,
            count     = overdueList.Count,
            totalDue  = overdueTot,
            invoices  = overdueList.Select(i => new
            {
                i.Id,
                i.InvoiceNumber,
                SupplierName  = i.Supplier.Name,
                SupplierPhone = i.Supplier.Phone,
                DueDate       = i.DueDate!.Value.ToString("yyyy-MM-dd"),
                i.RemainingAmount,
                i.TotalAmount,
                DaysOverdue   = (int)(today - i.DueDate!.Value.Date).TotalDays
            }).OrderByDescending(x => x.DaysOverdue).ToList<object>()
        });

        for (int w = 1; w <= weeks; w++)
        {
            var wStart = today.AddDays((w - 1) * 7);
            var wEnd   = today.AddDays(w * 7 - 1);

            var wList = invoices
                .Where(i => i.DueDate.HasValue
                         && i.DueDate.Value.Date >= wStart
                         && i.DueDate.Value.Date <= wEnd)
                .ToList();
            var wTot = wList.Sum(i => i.RemainingAmount);
            grandTotal += wTot;

            buckets.Add(new
            {
                week      = w,
                label     = $"أسبوع {w} ({wStart:MM/dd} - {wEnd:MM/dd})",
                weekStart = wStart.ToString("yyyy-MM-dd"),
                weekEnd   = wEnd.ToString("yyyy-MM-dd"),
                isOverdue = false,
                count     = wList.Count,
                totalDue  = wTot,
                invoices  = wList.Select(i => new
                {
                    i.Id,
                    i.InvoiceNumber,
                    SupplierName  = i.Supplier.Name,
                    SupplierPhone = i.Supplier.Phone,
                    DueDate       = i.DueDate!.Value.ToString("yyyy-MM-dd"),
                    i.RemainingAmount,
                    i.TotalAmount,
                    DaysUntilDue  = (int)(i.DueDate!.Value.Date - today).TotalDays
                }).OrderBy(x => x.DaysUntilDue).ToList<object>()
            });
        }

        var horizonEnd = today.AddDays(weeks * 7 - 1);
        var beyondHorizon = invoices
            .Where(i => i.DueDate.HasValue && i.DueDate.Value.Date > horizonEnd)
            .ToList();
        var beyondHorizonAmount = beyondHorizon.Sum(i => i.RemainingAmount);
        var beyondHorizonInvoices = beyondHorizon
            .Select(i => new
            {
                i.Id,
                i.InvoiceNumber,
                SupplierName  = i.Supplier.Name,
                SupplierPhone = i.Supplier.Phone,
                DueDate       = i.DueDate!.Value.ToString("yyyy-MM-dd"),
                i.RemainingAmount,
                i.TotalAmount,
                DaysUntilDue  = (int)(i.DueDate!.Value.Date - today).TotalDays
            })
            .OrderBy(x => x.DaysUntilDue)
            .ToList<object>();

        var undated       = invoices.Where(i => !i.DueDate.HasValue).ToList();
        var undatedAmount = undated.Sum(i => i.RemainingAmount);
        var undatedInvoices = undated
            .Select(i => new
            {
                i.Id,
                i.InvoiceNumber,
                SupplierName  = i.Supplier.Name,
                SupplierPhone = i.Supplier.Phone,
                InvoiceDate   = i.InvoiceDate.ToString("yyyy-MM-dd"),
                i.RemainingAmount,
                i.TotalAmount
            })
            .OrderBy(x => x.InvoiceDate)
            .ToList<object>();

        return Ok(new
        {
            today         = today.ToString("yyyy-MM-dd"),
            weeks,
            grandTotal,
            grandTotalAllDue = grandTotal + undatedAmount + beyondHorizonAmount,
            totalOverdue  = overdueTot,
            buckets,
            undatedCount  = undated.Count,
            undatedAmount,
            undatedInvoices,
            beyondHorizonCount = beyondHorizon.Count,
            beyondHorizonAmount,
            beyondHorizonInvoices
        });
    }

    // GET /api/operationalreports/variant-reorder-alerts?threshold=2
    [HttpGet("variant-reorder-alerts")]
    [HttpGet("variant-reorder")] // Alias for varying client paths
    public async Task<IActionResult> VariantReorderAlerts(
        [FromQuery] int   threshold  = 2,
        [FromQuery] int?  categoryId = null,
        [FromQuery] int?  brandId    = null,
        [FromQuery] bool  zeroOnly   = false,
        [FromQuery] int   page       = 1,
        [FromQuery] int   pageSize   = 50,
        [FromQuery] bool  excel      = false,
        [FromQuery] int?  branchId   = null,
        [FromQuery] int?  warehouseId = null)
    {
        var effectiveBranchId = await ResolveEffectiveBranchIdAsync(branchId);

        await _db.Database.OpenConnectionAsync();
        try
        {
        var q = _db.ProductVariants
            .AsNoTracking()
            .Where(v => v.Product != null
                     && (v.Product.Status == ProductStatus.Active
                      || v.Product.Status == ProductStatus.OutOfStock));

        if (categoryId.HasValue && categoryId > 0)
        {
            var catIds = await FilterHelper.GetCategoryFamilyIds(_db, categoryId);
            q = q.Where(v => v.Product!.CategoryId.HasValue && catIds.Contains(v.Product.CategoryId.Value));
        }

        if (brandId.HasValue && brandId > 0)
        {
            var bIds = await FilterHelper.GetBrandFamilyIds(_db, brandId);
            q = q.Where(v => v.Product!.BrandId.HasValue && bIds.Contains(v.Product.BrandId.Value));
        }

        Dictionary<int, int>? warehouseStockMap = null;
        if (warehouseId.HasValue || effectiveBranchId.HasValue)
        {
            var whQuery = _db.Warehouses
                .AsNoTracking()
                .Where(w => w.IsActive
                         && !w.Name.Contains("هالك")
                         && !w.Name.Contains("تالف")
                         && !w.Name.ToLower().Contains("damaged"));

            if (warehouseId.HasValue)
                whQuery = whQuery.Where(w => w.Id == warehouseId.Value);
            if (effectiveBranchId.HasValue)
                whQuery = whQuery.Where(w => w.BranchId == effectiveBranchId.Value);

            var targetWarehouseIds = await whQuery.Select(w => w.Id).ToListAsync();

            warehouseStockMap = targetWarehouseIds.Count == 0
                ? new Dictionary<int, int>()
                : await _db.ProductWarehouseStocks
                    .AsNoTracking()
                    .Where(s => targetWarehouseIds.Contains(s.WarehouseId))
                    .GroupBy(s => s.ProductVariantId)
                    .Select(g => new { VariantId = g.Key, Qty = g.Sum(s => s.Quantity) })
                    .ToDictionaryAsync(x => x.VariantId, x => x.Qty);
        }

        var rawVariants = await q
            .Select(v => new
            {
                productId    = v.ProductId,
                productName  = v.Product!.NameAr,
                sku          = v.Product!.SKU,
                categoryName = v.Product!.Category != null ? v.Product.Category.NameAr : "",
                variantId    = v.Id,
                size         = v.Size,
                color        = v.ColorAr ?? v.Color,
                globalStock  = v.StockQuantity,
                reorderPoint = v.ReorderLevel > 0 ? v.ReorderLevel : threshold,
                costPrice    = v.Product!.CostPrice ?? 0
            })
            .ToListAsync();

        var alertedVariants = rawVariants
            .Select(v =>
            {
                var stock = warehouseStockMap != null
                    ? warehouseStockMap.GetValueOrDefault(v.variantId, 0)
                    : v.globalStock;
                return new
                {
                    v.productId,
                    v.productName,
                    v.sku,
                    v.categoryName,
                    v.variantId,
                    v.size,
                    v.color,
                    stockQuantity     = stock,
                    reorderPoint      = v.reorderPoint,
                    suggestedQuantity = Math.Max(0, v.reorderPoint - stock),
                    isZero            = stock <= 0,
                    isCritical        = stock == 1,
                    costValue         = (decimal)stock * v.costPrice
                };
            })
            .Where(v => zeroOnly ? v.stockQuantity <= 0 : v.stockQuantity <= v.reorderPoint)
            .OrderBy(v => v.stockQuantity)
            .ThenBy(v => v.productName)
            .ToList();

        var totalAlerts = alertedVariants.Count;
        pageSize = Math.Clamp(pageSize, 1, 200);

        var variants = excel
            ? alertedVariants
            : alertedVariants.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return Ok(new
        {
            threshold,
            totalAlerts,
            zeroStockCount = alertedVariants.Count(v => v.isZero),
            criticalCount  = alertedVariants.Count(v => v.isCritical),
            rows           = variants,
            pagination     = new {
                totalCount = totalAlerts,
                pageSize,
                currentPage = page,
                totalPages = (int)Math.Ceiling(totalAlerts / (double)pageSize)
            }
        });
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    // 15.  (Daily Cycle Count)
    // GET  /api/operationalreports/cycle-count-today?count=5
    // POST /api/operationalreports/cycle-count-submit
    [HttpGet("cycle-count-today")]
    public async Task<IActionResult> CycleCountToday(
        [FromQuery] int     count      = 5,
        [FromQuery] string? search     = null,
        [FromQuery] int?    categoryId = null,
        [FromQuery] int?    brandId    = null,
        [FromQuery] string? color      = null,
        [FromQuery] string? size       = null)
    {
        var bizToday = TimeHelper.GetBusinessDate(TimeHelper.GetEgyptTime());
        var today = bizToday.Date.AddHours(TimeHelper.GetBusinessDayEndHour());

        await _db.Database.OpenConnectionAsync();
        try
        {
        var auditedTodayMovements = await _db.InventoryMovements
            .AsNoTracking()
            .Where(m => m.ProductVariantId.HasValue
                     && m.Type == InventoryMovementType.Audit
                     && m.CreatedAt >= today
                     && m.Reference != null
                     && (m.Reference.StartsWith("CYCLE-") || m.Reference.StartsWith("AUDIT-")))
            .Select(m => m.ProductVariantId!.Value)
            .Distinct()
            .ToListAsync();

        var auditedTodayItems = await _db.InventoryAuditItems
            .AsNoTracking()
            .Where(i => i.ProductVariantId.HasValue
                     && i.InventoryAudit.Status != InventoryAuditStatus.Cancelled
                     && i.InventoryAudit.AuditDate >= today)
            .Select(i => i.ProductVariantId!.Value)
            .Distinct()
            .ToListAsync();

        var auditedToday = auditedTodayMovements
            .Concat(auditedTodayItems)
            .Distinct()
            .ToList();

        var q = _db.ProductVariants
            .AsNoTracking()
            .Where(v => v.Product != null
                     && v.Product.Status == ProductStatus.Active
                     && !auditedToday.Contains(v.Id));

        if (!string.IsNullOrEmpty(search))
        {
            q = q.Where(v => v.Product!.NameAr.Contains(search) || v.Product.SKU.Contains(search));
        }
        if (categoryId.HasValue && categoryId > 0)
        {
            var catIds = await FilterHelper.GetCategoryFamilyIds(_db, categoryId);
            q = q.Where(v => v.Product!.CategoryId.HasValue && catIds.Contains(v.Product.CategoryId.Value));
        }
        if (brandId.HasValue && brandId > 0)
        {
            var bIds = await FilterHelper.GetBrandFamilyIds(_db, brandId);
            q = q.Where(v => v.Product!.BrandId.HasValue && bIds.Contains(v.Product.BrandId.Value));
        }
        if (!string.IsNullOrEmpty(color))
        {
            q = q.Where(v => v.Color == color || v.ColorAr == color);
        }
        if (!string.IsNullOrEmpty(size))
        {
            q = q.Where(v => v.Size == size);
        }

        var isFiltered = !string.IsNullOrEmpty(search) || categoryId.HasValue || brandId.HasValue || !string.IsNullOrEmpty(color) || !string.IsNullOrEmpty(size);

        IQueryable<Models.ProductVariant> targetQuery;
        if (isFiltered)
        {
            targetQuery = q;
        }
        else
        {
            long seed = today.DayOfYear + today.Month * 100 + today.Year;
            var candidateIds = await q.Select(v => v.Id).ToListAsync();
            var pickedIds = candidateIds
                .OrderBy(id => (id * 314159L + seed) % 1000000007)
                .Take(count)
                .ToList();

            targetQuery = _db.ProductVariants
                .AsNoTracking()
                .Where(v => pickedIds.Contains(v.Id));
        }

        var variants = await targetQuery.Select(v => new
        {
            VariantId   = v.Id,
            ProductId   = v.ProductId,
            ProductName = v.Product!.NameAr,
            SKU         = v.Product!.SKU,
            Size        = v.Size,
            Color       = v.ColorAr ?? v.Color,
            SystemStock = v.StockQuantity,
            CostPrice   = v.Product!.CostPrice ?? 0
        }).ToListAsync();

        IEnumerable<object> picked = isFiltered
            ? variants
            : variants.OrderBy(v => (v.VariantId * 314159L + (today.DayOfYear + today.Month * 100 + today.Year)) % 1000000007);

        var pickedList = picked.ToList();

        return Ok(new
        {
            date  = today.ToString("yyyy-MM-dd"),
            count = pickedList.Count,
            items = pickedList
        });
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    [HttpPost("cycle-count-submit")]
    [RequirePermission(ModuleKeys.ReportsMain)]
    public async Task<IActionResult> CycleCountSubmit([FromBody] List<CycleCountItemDto> entries)
    {
        if (entries == null || !entries.Any())
            return BadRequest(new { message = "لا توجد بيانات للجرد" });

        var today = TimeHelper.GetEgyptTime();
        var results = new List<object>();
        
        // 1. Create a Master Audit Record for this cycle count
        var audit = new InventoryAudit
        {
            Title = $"جرد يومي عشوائي - {today:yyyy/MM/dd}",
            Description = "جرد سريع للأصناف المجدولة اليوم",
            AuditDate = today,
            Status = InventoryAuditStatus.Posted,
            Items = new List<InventoryAuditItem>()
        };

        var totalExpectedValue = 0m;
        decimal totalActualValue = 0;
        var createdMovements = new List<InventoryMovement>();

        foreach (var entry in entries)
        {
            var variant = await _db.ProductVariants
                .Include(v => v.Product)
                .FirstOrDefaultAsync(v => v.Id == entry.VariantId);

            if (variant == null) continue;

            var oldStock = variant.StockQuantity;
            var diff = entry.ActualCount - oldStock;
            var unitCost = variant.Product?.CostPrice ?? 0;

            totalExpectedValue += oldStock * unitCost;
            totalActualValue += entry.ActualCount * unitCost;

            // Add to Audit Items
            audit.Items.Add(new InventoryAuditItem
            {
                ProductId = variant.ProductId,
                ProductVariantId = variant.Id,
                ExpectedQuantity = oldStock,
                ActualQuantity = entry.ActualCount,
                UnitCost = unitCost,
                Note = entry.Notes
            });

            if (diff != 0)
            {
                var movement = new InventoryMovement
                {
                    ProductId = variant.ProductId,
                    ProductVariantId = variant.Id,
                    Type = InventoryMovementType.Audit,
                    Quantity = diff,
                    RemainingStock = entry.ActualCount,
                    Reference = $"CYCLE-{today:yyyyMMdd}",
                    Note = entry.Notes ?? "جرد جزئي يومي تلقائي",
                    UnitCost = unitCost,
                    CreatedAt = today
                };
                _db.InventoryMovements.Add(movement);
                createdMovements.Add(movement);

                variant.StockQuantity = entry.ActualCount;

                if (variant.Product != null)
                {
                    var otherStock = await _db.ProductVariants
                        .Where(v => v.ProductId == variant.ProductId && v.Id != variant.Id)
                        .SumAsync(v => v.StockQuantity);
                    variant.Product.TotalStock = otherStock + entry.ActualCount;
                }
            }

            results.Add(new
            {
                entry.VariantId,
                OldStock = oldStock,
                ActualCount = entry.ActualCount,
                Difference = diff,
                HasDifference = diff != 0
            });
        }

        audit.TotalExpectedValue = totalExpectedValue;
        audit.TotalActualValue = totalActualValue;
        _db.InventoryAudits.Add(audit);

        // Save first so audit.Id is generated before posting accounting adjustment & tagging references
        await _db.SaveChangesAsync();

        if (createdMovements.Count > 0)
        {
            foreach (var mv in createdMovements)
                mv.Reference = $"AUDIT-{audit.Id}";
            await _db.SaveChangesAsync();
        }

        //  ACCOUNTING LINK 
        decimal netImpact = audit.TotalActualValue - audit.TotalExpectedValue;
        string? accountingWarning = null;
        if (netImpact != 0)
        {
            try
            {
                var je = await _accounting.PostInventoryAdjustmentAsync(0, netImpact, $"AUDIT-{audit.Id}", User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
                if (je.HasValue)
                {
                    audit.JournalEntryId = je.Value;
                    await _db.SaveChangesAsync();
                }
                else
                {
                    accountingWarning = "تم تحديث المخزون، ولكن تعذر إنشاء قيد التسوية المحاسبي. يرجى مراجعة إعدادات حسابات المخزون والفروق.";
                }
            }
            catch (Exception ex)
            {
                accountingWarning = $"تم تحديث المخزون، ولكن تعذر إنشاء قيد التسوية المحاسبي: {ex.Message}";
            }
        }

        int withDiff = results.Count(r =>
        {
            var prop = r.GetType().GetProperty("HasDifference");
            return prop != null && (bool)(prop.GetValue(r) ?? false);
        });

        return Ok(new
        {
            auditId = audit.Id,
            submittedAt = today.ToString("yyyy-MM-dd HH:mm"),
            totalItems = entries.Count,
            withDifferences = withDiff,
            accountingWarning,
            results
        });
    }
}

//  Cycle Count DTO 
public record CycleCountItemDto(int VariantId, int ActualCount, string? Notes);

