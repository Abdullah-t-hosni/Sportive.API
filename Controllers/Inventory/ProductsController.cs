using System.Security.Claims;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sportive.API.DTOs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Utils;

using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Extensions;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ProductsController : ControllerBase
{
    private readonly IProductService _products;
    private readonly IAuditService _audit;
    private readonly AppDbContext _db;
    public ProductsController(IProductService products, IAuditService audit, AppDbContext db)
    {
        _products = products;
        _audit = audit;
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] ProductFilterDto filter)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedWarehouseId = User.GetWarehouseId();
            if (isolatedWarehouseId.HasValue)
            {
                filter.WarehouseId = isolatedWarehouseId.Value;
                // Force OnlyInStock if they are only allowed to see their own inventory
                // Though for a storekeeper, seeing all products but only their stock might be needed.
                // We'll just enforce WarehouseId so totalStock calculations in ProductService use it.
            }
        }
        return Ok(await _products.GetProductsAsync(filter));
    }

    /// <summary>عدد المنتجات منخفضة المخزون (خفيف جداً للشريط الجانبي)</summary>
    [HttpGet("low-stock-count")]
    public async Task<IActionResult> GetLowStockCount([FromQuery] int maxStock = 5)
    {
        var count = await _db.Products
            .AsNoTracking()
            .CountAsync(p => p.TotalStock <= maxStock && p.TotalStock >= 0 && p.Status == ProductStatus.Active);
        return Ok(new { count });
    }

    /// <summary>أعلى رقم SKU في قاعدة البيانات (للعرض في فورم الإضافة)</summary>
    [HttpGet("last-sku")]
    public async Task<IActionResult> GetLastSku()
    {
        var allSkus = await _db.Products
            .Where(p => p.SKU != null && p.SKU != "")
            .Select(p => p.SKU!)
            .ToListAsync();

        string? maxSku = null;
        int maxNum = -1;
        foreach (var sku in allSkus)
        {
            var digits = new string(sku.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int num) && num > maxNum)
            {
                maxNum = num;
                maxSku = sku;
            }
        }

        return Ok(new { lastSku = maxSku, lastNum = maxNum < 0 ? (int?)null : maxNum });
    }


    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id, [FromQuery] DiscountApplyTo? source = null, [FromQuery] int? warehouseId = null, [FromQuery] bool rawPricing = false, [FromQuery] int? categoryId = null)
    {
        var product = await _products.GetProductByIdAsync(id, source, warehouseId, rawPricing, categoryId);
        return product == null ? NotFound() : Ok(product);
    }

    [HttpGet("slug/{slug}")]
    public async Task<IActionResult> GetBySlug(string slug, [FromQuery] DiscountApplyTo? source = null, [FromQuery] int? warehouseId = null, [FromQuery] int? categoryId = null)
    {
        if (int.TryParse(slug, out int id))
        {
            var productById = await _products.GetProductByIdAsync(id, source, warehouseId, false, categoryId);
            if (productById != null) return Ok(productById);
        }
        var product = await _products.GetProductBySlugAsync(slug, source, warehouseId, false, categoryId);
        return product == null ? NotFound() : Ok(product);
    }

    [HttpGet("featured")]
    public async Task<IActionResult> GetFeatured([FromQuery] int count = 8, [FromQuery] int? warehouseId = null) =>
        Ok(await _products.GetFeaturedProductsAsync(count, warehouseId));

    [HttpGet("{id}/related")]
    public async Task<IActionResult> GetRelated(int id, [FromQuery] int count = 4, [FromQuery] int? warehouseId = null) =>
        Ok(await _products.GetRelatedProductsAsync(id, count, warehouseId));

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateProductDto dto)
    {
        var product = await _products.CreateProductAsync(dto);
        var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == product.Id);
        try { await _audit.LogChangeAsync<Product>("CreateProduct", "Product", product.Id.ToString(), null, newProduct, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return CreatedAtAction(nameof(GetById), new { id = product.Id }, product);
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateProductDto dto)
    {
        try { 
            var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            var result = await _products.UpdateProductAsync(id, dto);
            var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            try { await _audit.LogChangeAsync<Product>("UpdateProduct", "Product", id.ToString(), oldProduct, newProduct, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
            await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل منتج #{id}", $"Product Edited #{id}", $"تعديل بيانات المنتج #{id}", $"edited product #{id}", id, $"/admin/products/edit/{id}");
            return Ok(result); 
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        try { 
            var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            await _products.DeleteProductAsync(id); 
            try { await _audit.LogChangeAsync<Product>("DeleteProduct", "Product", id.ToString(), oldProduct, null, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
            await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"حذف منتج ({oldProduct?.NameAr ?? $"#{id}"})", $"Product Deleted ({oldProduct?.NameEn ?? $"#{id}"})", $"حذف المنتج ({oldProduct?.NameAr ?? $"#{id}"})", $"deleted product ({oldProduct?.NameEn ?? $"#{id}"})", null, "/admin/products");
            return NoContent(); 
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPatch("{id}/cost")]
    public async Task<IActionResult> UpdateCost(int id, [FromBody] decimal? costPrice)
    {
        var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        var success = await _products.UpdateCostPriceAsync(id, costPrice);
        if (success) { 
            var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            try { await _audit.LogChangeAsync<Product>("UpdateProductCost", "Product", id.ToString(), oldProduct, newProduct, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { } 
            await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل تكلفة منتج #{id}", $"Product Cost Edited #{id}", $"تعديل تكلفة المنتج #{id}: {oldProduct?.CostPrice ?? 0m:N2} ← {newProduct?.CostPrice ?? 0m:N2} ج.م", $"edited cost of product #{id}: {oldProduct?.CostPrice ?? 0m:N2} -> {newProduct?.CostPrice ?? 0m:N2}", id, $"/admin/products/edit/{id}");
            return Ok(); 
        }
        return NotFound();
    }

    [RequirePermission($"{ModuleKeys.Products},{ModuleKeys.SizeGuides}", requireEdit: true)]
    [HttpPatch("{id}/size-chart")]
    public async Task<IActionResult> UpdateSizeChart(int id, [FromBody] UpdateSizeChartDto dto)
    {
        var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        var success = await _products.UpdateSizeChartAsync(id, dto.SizeChartJson, dto.SizeChartImageUrl);
        if (success) { 
            var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            try { await _audit.LogChangeAsync<Product>("UpdateSizeChart", "Product", id.ToString(), oldProduct, newProduct, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { } 
            return Ok(); 
        }
        return NotFound();
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPatch("{id}/status")]
    public async Task<IActionResult> UpdateStatus(int id, [FromBody] UpdateProductStatusDto dto)
    {
        var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        if (oldProduct == null) return NotFound(new { message = "Product not found" });

        var product = await _db.Products.FindAsync(id);
        if (product == null) return NotFound(new { message = "Product not found" });

        product.Status = dto.Status;
        product.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        try { 
            await _audit.LogChangeAsync<Product>("UpdateProductStatus", "Product", id.ToString(), 
                oldProduct, newProduct, 
                User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); 
        } catch { }
        return Ok(new { id = product.Id, status = product.Status.ToString() });
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPatch("variants/{variantId}/stock")]
    public async Task<IActionResult> UpdateStock(int variantId, [FromBody] int quantity)
    {
        var oldVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variantId);
        var success = await _products.UpdateStockAsync(variantId, quantity);
        if (success) { 
            var newVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variantId);
            try { await _audit.LogChangeAsync<ProductVariant>("UpdateVariantStock", "ProductVariant", variantId.ToString(), oldVariant, newVariant, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { } 
            await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل مخزون متغير #{variantId}", $"Variant Stock Edited #{variantId}", $"تعديل مخزون المتغير #{variantId} يدوياً", $"edited stock of variant #{variantId}", null, "/admin/products");
            return Ok(); 
        }
        return NotFound();
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPatch("{id}/stock")]
    public async Task<IActionResult> UpdateProductStock(int id, [FromBody] int quantity)
    {
        var oldProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        var success = await _products.UpdateProductStockAsync(id, quantity);
        if (success) { 
            var newProduct = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            try { await _audit.LogChangeAsync<Product>("UpdateProductStock", "Product", id.ToString(), oldProduct, newProduct, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { } 
            await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل مخزون منتج #{id}", $"Product Stock Edited #{id}", $"تعديل مخزون المنتج #{id}: {oldProduct?.TotalStock ?? 0} ← {newProduct?.TotalStock ?? quantity}", $"edited stock of product #{id}: {oldProduct?.TotalStock ?? 0} -> {newProduct?.TotalStock ?? quantity}", id, $"/admin/products/edit/{id}");
            return Ok(); 
        }
        return NotFound();
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPost("{productId}/variants")]
    public async Task<IActionResult> AddVariant(int productId, [FromBody] CreateVariantDto dto)
    {
        var variant = await _products.AddVariantAsync(productId, dto);
        var newVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variant.Id);
        try { await _audit.LogChangeAsync<ProductVariant>("AddVariant", "ProductVariant", variant.Id.ToString(), null, newVariant, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return Ok(variant);
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpPatch("variants/{variantId}")]
    public async Task<IActionResult> UpdateVariant(int variantId, [FromBody] CreateVariantDto dto)
    {
        var oldVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variantId);
        var variant = await _products.UpdateVariantAsync(variantId, dto);
        var newVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variantId);
        try { await _audit.LogChangeAsync<ProductVariant>("UpdateVariant", "ProductVariant", variantId.ToString(), oldVariant, newVariant, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return Ok(variant);
    }

    [RequirePermission(ModuleKeys.Products, requireEdit: true)]
    [HttpDelete("variants/{variantId}")]
    public async Task<IActionResult> DeleteVariant(int variantId)
    {
        var oldVariant = await _db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == variantId);
        var success = await _products.DeleteVariantAsync(variantId);
        if (success) { 
            try { await _audit.LogChangeAsync<ProductVariant>("DeleteVariant", "ProductVariant", variantId.ToString(), oldVariant, null, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { } 
            return NoContent(); 
        }
        return NotFound();
    }

    [HttpGet("fix-warehouse-stock-discrepancy/{identifier}")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> FixStockDiscrepancy(string identifier)
    {
        identifier = identifier.Trim();
        var product = await _db.Products.Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id.ToString() == identifier || p.SKU.Contains(identifier) || p.Variants.Any(v => v.Id.ToString() == identifier));
        if (product == null) return NotFound("Product not found.");

        var defaultWarehouse = await _db.Warehouses.FirstOrDefaultAsync(w => w.IsActive);
        if (defaultWarehouse == null) return BadRequest("No active warehouse found.");

        int fixedVariants = 0;
        foreach (var variant in product.Variants)
        {
            var warehouseStocks = await _db.ProductWarehouseStocks
                .Where(w => w.ProductVariantId == variant.Id)
                .ToListAsync();
            
            var totalWarehouseStock = warehouseStocks.Sum(w => w.Quantity);
            var diff = variant.StockQuantity - totalWarehouseStock;

            if (diff != 0)
            {
                var ws = warehouseStocks.FirstOrDefault(w => w.WarehouseId == defaultWarehouse.Id);
                if (ws != null)
                {
                    ws.Quantity += diff;
                }
                else
                {
                    _db.ProductWarehouseStocks.Add(new ProductWarehouseStock
                    {
                        WarehouseId = defaultWarehouse.Id,
                        ProductVariantId = variant.Id,
                        Quantity = diff, // assign the missing amount here
                        CreatedAt = Sportive.API.Utils.TimeHelper.GetEgyptTime()
                    });
                }
                fixedVariants++;
            }
        }
        
        await _db.SaveChangesAsync();
        return Ok(new { message = $"Discrepancy fixed successfully. {fixedVariants} variants updated.", defaultWarehouseId = defaultWarehouse.Id });
    }

    [HttpPatch("variant/{variantId}/toggle-active")]
    [RequirePermission(ModuleKeys.Products)]
    public async Task<IActionResult> ToggleVariantActive(int variantId)
    {
        var variant = await _db.ProductVariants.FindAsync(variantId);
        if (variant == null) return NotFound();

        variant.IsActive = !variant.IsActive;
        variant.UpdatedAt = Sportive.API.Utils.TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();

        return Ok(new { variantId = variant.Id, isActive = variant.IsActive });
    }

    [HttpGet("customer-last-prices")]
    public async Task<IActionResult> GetCustomerLastPrices(
        [FromQuery] int customerId,
        [FromQuery] string? productIds = null)
    {
        if (customerId <= 0) return Ok(new Dictionary<string, decimal>());

        var pIdList = string.IsNullOrWhiteSpace(productIds)
            ? new List<int>()
            : productIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => int.TryParse(s, out var id) ? id : 0)
                        .Where(id => id > 0)
                        .Distinct()
                        .ToList();

        var query = _db.OrderItems
            .AsNoTracking()
            .Where(oi => oi.Order.CustomerId == customerId && oi.Order.Status != OrderStatus.Cancelled);

        if (pIdList.Count > 0)
        {
            query = query.Where(oi => oi.ProductId.HasValue && pIdList.Contains(oi.ProductId.Value));
        }

        var items = await query
            .Where(oi => oi.ProductId.HasValue)
            .OrderByDescending(oi => oi.Order.CreatedAt)
            .Select(oi => new {
                ProductId = oi.ProductId!.Value,
                oi.ProductVariantId,
                oi.UnitPrice
            })
            .ToListAsync();

        var result = new Dictionary<string, decimal>();
        foreach (var item in items)
        {
            if (item.ProductVariantId.HasValue && item.ProductVariantId.Value > 0)
            {
                var vKey = $"{item.ProductId}_{item.ProductVariantId.Value}";
                if (!result.ContainsKey(vKey))
                {
                    result[vKey] = item.UnitPrice;
                }
            }

            var pKey = $"{item.ProductId}";
            if (!result.ContainsKey(pKey))
            {
                result[pKey] = item.UnitPrice;
            }
        }

        return Ok(result);
    }

    [HttpGet("{id:int}/sales-intelligence")]
    public async Task<IActionResult> GetSalesIntelligence(
        int id,
        [FromQuery] int? customerId = null,
        [FromQuery] int? variantId = null)
    {
        var product = await _db.Products
            .AsNoTracking()
            .Include(p => p.Brand)
            .Include(p => p.Category)
            .Include(p => p.Unit)
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (product == null) return NotFound("الصنف غير موجود");

        // 1. Last sale to this specific customer
        decimal? lastCustomerSalePrice = null;
        DateTime? lastCustomerSaleDate = null;
        string? lastCustomerOrderNumber = null;
        int? lastCustomerSaleQty = null;

        if (customerId.HasValue && customerId.Value > 0)
        {
            var lastOrderQuery = _db.OrderItems
                .AsNoTracking()
                .Include(oi => oi.Order)
                .Where(oi => oi.ProductId == id
                          && oi.Order.CustomerId == customerId.Value
                          && oi.Order.Status != OrderStatus.Cancelled);

            var matchedSale = variantId.HasValue && variantId.Value > 0
                ? await lastOrderQuery
                    .Where(oi => oi.ProductVariantId == variantId.Value)
                    .OrderByDescending(oi => oi.Order.CreatedAt)
                    .Select(oi => new { oi.UnitPrice, oi.Order.CreatedAt, oi.Order.OrderNumber, oi.Quantity })
                    .FirstOrDefaultAsync()
                : null;

            matchedSale ??= await lastOrderQuery
                .OrderByDescending(oi => oi.Order.CreatedAt)
                .Select(oi => new { oi.UnitPrice, oi.Order.CreatedAt, oi.Order.OrderNumber, oi.Quantity })
                .FirstOrDefaultAsync();

            if (matchedSale != null)
            {
                lastCustomerSalePrice = matchedSale.UnitPrice;
                lastCustomerSaleDate = matchedSale.CreatedAt;
                lastCustomerOrderNumber = matchedSale.OrderNumber;
                lastCustomerSaleQty = matchedSale.Quantity;
            }
        }

        // 2 & 3. Purchase history
        var purchaseHistory = await _db.PurchaseInvoiceItems
            .AsNoTracking()
            .Include(pi => pi.Invoice)
                .ThenInclude(inv => inv.Supplier)
            .Where(pi => pi.ProductId == id
                      && pi.Invoice.Status != PurchaseInvoiceStatus.Cancelled
                      && pi.Invoice.Status != PurchaseInvoiceStatus.Draft)
            .OrderByDescending(pi => pi.Invoice.InvoiceDate)
            .ThenByDescending(pi => pi.Id)
            .Select(pi => new {
                Quantity = pi.Quantity,
                pi.Unit,
                pi.UnitCost,
                pi.Invoice.InvoiceDate,
                pi.Invoice.InvoiceNumber,
                SupplierName = pi.Invoice.Supplier != null ? pi.Invoice.Supplier.Name : null
            })
            .ToListAsync();

        var lastPurchase = purchaseHistory.FirstOrDefault();

        // Opening balance items (or fallback OpeningBalance movements)
        var obItems = await _db.InventoryOpeningBalanceItems
            .AsNoTracking()
            .Where(oi => oi.ProductId == id && oi.Quantity > 0)
            .Select(oi => new { oi.Quantity, oi.CostPrice })
            .ToListAsync();

        decimal openingBalancePieces = 0m;
        decimal openingBalanceSpend = 0m;
        decimal openingBalanceAvgCost = 0m;

        if (obItems.Count > 0)
        {
            openingBalancePieces = obItems.Sum(x => (decimal)x.Quantity);
            openingBalanceSpend = obItems.Sum(x => (decimal)x.Quantity * x.CostPrice);
        }
        else
        {
            var obMovements = await _db.InventoryMovements
                .AsNoTracking()
                .Where(m => m.ProductId == id && m.Type == InventoryMovementType.OpeningBalance)
                .Select(m => new { m.Quantity, m.UnitCost })
                .ToListAsync();
            var netObQty = obMovements.Sum(m => (decimal)m.Quantity);
            if (netObQty > 0m)
            {
                openingBalancePieces = netObQty;
                openingBalanceSpend = obMovements.Sum(m => (decimal)m.Quantity * m.UnitCost);
            }
        }

        if (openingBalancePieces > 0m && openingBalanceSpend > 0m)
        {
            openingBalanceAvgCost = Math.Round(openingBalanceSpend / openingBalancePieces, 2);
        }

        decimal masterCostPrice = product.CostPrice ?? 0m;
        decimal totalPurchasedQty = purchaseHistory.Sum(p => p.Quantity);
        decimal totalPurchaseSpend = purchaseHistory.Sum(p => p.Quantity * p.UnitCost);
        decimal averagePurchasePrice = purchaseHistory.Count > 0
            ? (totalPurchasedQty > 0m
                ? Math.Round(totalPurchaseSpend / totalPurchasedQty, 2)
                : Math.Round(purchaseHistory.Average(p => p.UnitCost), 2))
            : masterCostPrice;

        // 4. Warehouse stocks
        var warehouseStocks = await _db.ProductWarehouseStocks
            .AsNoTracking()
            .Include(pws => pws.Warehouse)
            .Include(pws => pws.ProductVariant)
            .Where(pws => pws.ProductVariant.ProductId == id && pws.Warehouse.IsActive)
            .GroupBy(pws => new { pws.WarehouseId, pws.Warehouse.Name })
            .Select(g => new {
                warehouseId = g.Key.WarehouseId,
                warehouseName = g.Key.Name,
                stock = (decimal)g.Sum(x => x.Quantity)
            })
            .ToListAsync();

        var selectedVariant = variantId.HasValue
            ? product.Variants.FirstOrDefault(v => v.Id == variantId.Value)
            : null;

        decimal effectiveCost = masterCostPrice > 0m
            ? masterCostPrice
            : (averagePurchasePrice > 0m ? averagePurchasePrice : (lastPurchase?.UnitCost ?? 0m));

        decimal currentSellingPrice = product.Price + (selectedVariant?.PriceAdjustment ?? 0m);
        decimal profitMarginAmount = Math.Round(currentSellingPrice - effectiveCost, 2, MidpointRounding.AwayFromZero);
        decimal profitMarginPercent = currentSellingPrice > 0m ? Math.Round((profitMarginAmount / currentSellingPrice) * 100m, 1) : 0m;

        return Ok(new
        {
            productId = product.Id,
            variantId = selectedVariant?.Id,
            productNameAr = product.NameAr,
            productNameEn = product.NameEn,
            sku = product.SKU,
            brandNameAr = product.Brand?.NameAr,
            brandNameEn = product.Brand?.NameEn,
            categoryNameAr = product.Category?.NameAr,
            categoryNameEn = product.Category?.NameEn,
            productUnitNameAr = product.Unit?.NameAr,
            productUnitNameEn = product.Unit?.NameEn,
            costingMethod = "WeightedAverage",
            currentSellingPrice,
            masterCostPrice,
            totalStock = (decimal)product.TotalStock,

            lastCustomerSalePrice,
            lastCustomerSaleDate = lastCustomerSaleDate?.ToString("yyyy-MM-dd HH:mm"),
            lastCustomerOrderNumber,
            lastCustomerSaleQty,

            lastPurchasePrice = lastPurchase?.UnitCost,
            lastPurchaseUnit = lastPurchase?.Unit,
            lastPurchaseDate = lastPurchase?.InvoiceDate.ToString("yyyy-MM-dd"),
            lastPurchaseInvoiceNumber = lastPurchase?.InvoiceNumber,
            lastPurchaseSupplierName = lastPurchase?.SupplierName,
            lastPurchaseQty = lastPurchase?.Quantity,

            averagePurchasePrice,
            hasPurchaseHistory = purchaseHistory.Count > 0,
            totalPurchasedQty,
            totalPurchasedPieces = totalPurchasedQty,
            totalPurchaseInvoicesCount = purchaseHistory.Count,
            hasOpeningBalance = openingBalancePieces > 0m,
            openingBalanceContributesToWac = openingBalancePieces > 0m,
            openingBalancePieces,
            openingBalancePieceCost = openingBalanceAvgCost,
            combinedInflowPieces = openingBalancePieces + totalPurchasedQty,

            effectiveCost,
            profitMarginAmount,
            profitMarginPercent,

            warehouseStocks
        });
    }
}

