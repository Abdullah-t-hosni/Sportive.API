using Sportive.API.Models;

namespace Sportive.API.Utils;

/// <summary>
/// Centralized online-store pricing and category discount resolution shared by
/// storefront product APIs and external catalog feeds (Meta / TikTok / Snapchat).
/// </summary>
public static class StorePricingHelper
{
    public static bool IsCategoryExcluded(
        string? excludedCategoryIds,
        int? productCatId,
        IEnumerable<int>? ancestors)
    {
        if (string.IsNullOrWhiteSpace(excludedCategoryIds) || !productCatId.HasValue)
            return false;

        var ids = excludedCategoryIds
            .Split(new[] { ',', ';', ' ', '[', ']', '"' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
            .Where(id => id > 0)
            .ToHashSet();

        if (ids.Count == 0) return false;
        if (ids.Contains(productCatId.Value)) return true;
        if (ancestors != null && ancestors.Any(a => ids.Contains(a))) return true;
        return false;
    }

    public static List<int> GetCategoryAncestors(
        int? categoryId,
        IReadOnlyDictionary<int, int?> parentByCategoryId)
    {
        var ancestors = new List<int>();
        if (!categoryId.HasValue) return ancestors;

        var visited = new HashSet<int> { categoryId.Value };
        int? current = categoryId;
        while (current.HasValue && parentByCategoryId.TryGetValue(current.Value, out var parentId) && parentId.HasValue)
        {
            if (!visited.Add(parentId.Value)) break;
            ancestors.Add(parentId.Value);
            current = parentId.Value;
        }
        return ancestors;
    }

    public static ProductDiscount? PickApplicableStoreDiscount(
        IEnumerable<ProductDiscount> activeDiscounts,
        int productId,
        int? effectiveCategoryId,
        IReadOnlyCollection<int> categoryAncestors,
        int? brandId)
    {
        return activeDiscounts
            .Where(d => d.ApplyTo == DiscountApplyTo.All || d.ApplyTo == DiscountApplyTo.Store)
            .Where(d => !IsCategoryExcluded(d.ExcludedCategoryIds, effectiveCategoryId, categoryAncestors))
            .Where(d =>
                d.ProductId == productId ||
                (effectiveCategoryId.HasValue && d.CategoryId.HasValue &&
                    (d.CategoryId.Value == effectiveCategoryId.Value || categoryAncestors.Contains(d.CategoryId.Value))) ||
                (brandId.HasValue && d.BrandId.HasValue && d.BrandId.Value == brandId.Value) ||
                (d.ProductId == null && d.CategoryId == null && d.BrandId == null))
            .OrderByDescending(d => d.ProductId != null ? 4 : (d.CategoryId != null ? 3 : (d.BrandId != null ? 2 : 1)))
            .ThenByDescending(d => d.ApplyTo == DiscountApplyTo.Store ? 1 : 0)
            .FirstOrDefault();
    }

    public static decimal ComputeDiscountedAmount(decimal basePrice, ProductDiscount discount)
    {
        return discount.DiscountType == DiscountType.Percentage
            ? Math.Round(basePrice - (basePrice * discount.DiscountValue / 100m), 2)
            : Math.Round(basePrice - discount.DiscountValue, 2);
    }

    /// <summary>
    /// Resolves online store base price (crossed-out/regular price) and final selling price,
    /// falling back to POS Price/DiscountPrice only when custom OnlinePrice is not set.
    /// </summary>
    public static (decimal SellingPrice, decimal? OriginalPrice) ComputeCatalogFeedPrices(
        Product p,
        ProductDiscount? storeDiscount,
        decimal? discountPercent = null,
        decimal? originalPriceMultiplier = null,
        bool showOriginalPrice = false)
    {
        bool hasOnlinePrice = p.OnlinePrice.HasValue && p.OnlinePrice.Value > 0;
        bool hasOnlineDiscount = p.OnlineDiscountPrice.HasValue && p.OnlineDiscountPrice.Value > 0;

        decimal basePrice = hasOnlinePrice ? p.OnlinePrice!.Value : p.Price;
        decimal sellingPrice = basePrice;
        decimal? originalPrice = null;

        if (storeDiscount != null)
        {
            decimal calculated = ComputeDiscountedAmount(basePrice, storeDiscount);
            if (calculated > 0 && calculated < basePrice)
            {
                originalPrice = basePrice;
                sellingPrice = calculated;
            }
        }
        else if (hasOnlineDiscount)
        {
            decimal onlineDiscount = p.OnlineDiscountPrice!.Value;
            if (onlineDiscount < basePrice)
            {
                originalPrice = basePrice;
                sellingPrice = onlineDiscount;
            }
            else if (onlineDiscount > basePrice)
            {
                originalPrice = onlineDiscount;
                sellingPrice = basePrice;
            }
            else
            {
                sellingPrice = onlineDiscount;
            }
        }
        else if (!hasOnlinePrice && p.DiscountPrice.HasValue && p.DiscountPrice.Value > 0 && p.DiscountPrice.Value != p.Price)
        {
            decimal posDiscount = p.DiscountPrice.Value;
            if (posDiscount < p.Price)
            {
                originalPrice = p.Price;
                sellingPrice = posDiscount;
            }
            else
            {
                originalPrice = posDiscount;
                sellingPrice = p.Price;
            }
        }

        if (!originalPrice.HasValue)
        {
            if (discountPercent.HasValue && discountPercent.Value > 0 && discountPercent.Value < 100)
            {
                decimal factor = 1m - (discountPercent.Value / 100m);
                if (factor > 0)
                {
                    originalPrice = Math.Round(sellingPrice / factor, 2);
                }
            }
            else if (originalPriceMultiplier.HasValue && originalPriceMultiplier.Value > 1m)
            {
                originalPrice = Math.Round(sellingPrice * originalPriceMultiplier.Value, 2);
            }
            else if (showOriginalPrice)
            {
                originalPrice = Math.Round(sellingPrice * 1.25m, 2);
            }
        }

        if (originalPrice.HasValue && originalPrice.Value <= sellingPrice)
        {
            originalPrice = null;
        }

        return (sellingPrice, originalPrice);
    }
}
