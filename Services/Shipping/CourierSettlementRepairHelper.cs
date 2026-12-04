using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;

namespace Sportive.API.Services.Shipping;

public static class CourierSettlementRepairHelper
{
    private static readonly ConcurrentDictionary<string, byte> _repairedConnections = new(StringComparer.Ordinal);

    public static async Task RepairCorruptedFlagsOncePerTenantAsync(AppDbContext db)
    {
        if (!db.Database.IsRelational())
            return;

        var connKey = db.Database.GetConnectionString() ?? "__default__";
        if (_repairedConnections.ContainsKey(connKey))
            return;

        try
        {
            await RepairCorruptedFlagsAsync(db);
        }
        catch
        {
            // Do not block settlements screen if repair encounters a transient lock; allow retry next time
            return;
        }

        _repairedConnections.TryAdd(connKey, 1);
    }

    public static string? ExtractBatchTimestamp(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        var parts = reference.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4)
        {
            var last = parts[^1];
            if (last.Length == 14 && last.All(char.IsDigit))
                return last;
        }
        return null;
    }

    /// <summary>
    /// Repairs corrupted courier settlement flags caused by Excel reconciliation resets or partial return settlement closures
    /// without creating, modifying, or deleting any JournalEntries.
    /// </summary>
    public static async Task<int> RepairCorruptedFlagsAsync(AppDbContext db)
    {
        var activeSettleEntries = await db.JournalEntries
            .AsNoTracking()
            .Include(j => j.Lines)
            .Where(j => j.Status != JournalEntryStatus.Reversed &&
                        j.Reference != null &&
                        j.Reference.StartsWith("SETTLE-"))
            .Select(j => new
            {
                j.Reference,
                OrderIds = j.Lines.Where(l => l.OrderId.HasValue).Select(l => l.OrderId!.Value).ToList()
            })
            .ToListAsync();

        var activeRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeTimestampKeys = new HashSet<string>(StringComparer.Ordinal);
        var uncollectedOrderIds = new HashSet<int>();

        foreach (var e in activeSettleEntries)
        {
            if (string.IsNullOrWhiteSpace(e.Reference))
                continue;

            activeRefs.Add(e.Reference);
            var ts = ExtractBatchTimestamp(e.Reference);
            if (!string.IsNullOrEmpty(ts))
                activeTimestampKeys.Add(ts);

            if (e.Reference.StartsWith("SETTLE-UNCOLLECTED-", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var oid in e.OrderIds)
                    uncollectedOrderIds.Add(oid);
            }
        }

        bool HasActiveSettlement(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                return false;

            string effectiveRef = reference.StartsWith("RTN-CHILD:", StringComparison.OrdinalIgnoreCase)
                ? reference.Substring("RTN-CHILD:".Length)
                : reference.StartsWith("PARENT-SETTLED:", StringComparison.OrdinalIgnoreCase)
                    ? reference.Substring("PARENT-SETTLED:".Length)
                    : reference;

            if (!effectiveRef.StartsWith("SETTLE-", StringComparison.OrdinalIgnoreCase))
                return true; // Historical bulk settlement marker

            if (activeRefs.Contains(effectiveRef))
                return true;

            var ts = ExtractBatchTimestamp(effectiveRef);
            return ts != null && activeTimestampKeys.Contains(ts);
        }

        var returnStatuses = new[]
        {
            OrderStatus.Returned,
            OrderStatus.PartiallyReturned,
            OrderStatus.ReturnInShipping
        };

        var candidateOrders = await db.Orders
            .Include(o => o.StatusHistory)
            .Where(o =>
                (!o.IsSettledWithCourier && !string.IsNullOrEmpty(o.CourierSettlementReference))
                ||
                (!o.IsReturnSettledWithCourier && !string.IsNullOrEmpty(o.ReturnCourierSettlementReference))
                ||
                (o.IsSettledWithCourier && !o.IsReturnSettledWithCourier &&
                 (o.OrderNumber.EndsWith("-RTN") ||
                  returnStatuses.Contains(o.Status) ||
                  (int)o.Status == 11))
                ||
                ((!o.IsSettledWithCourier || !o.IsReturnSettledWithCourier) &&
                 o.Status != OrderStatus.Cancelled &&
                 o.OrderNumber.EndsWith("-RTN")))
            .ToListAsync();

        if (candidateOrders.Count == 0)
            return 0;

        var parentRtnNamesToCheck = candidateOrders
            .Where(o => o.IsSettledWithCourier && !o.IsReturnSettledWithCourier && !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
            .Select(o => o.OrderNumber + "-RTN")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var settledRtnByNumber = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        if (parentRtnNamesToCheck.Count > 0)
        {
            foreach (var chunk in parentRtnNamesToCheck.Chunk(500))
            {
                var list = chunk.ToList();
                var matches = await db.Orders
                    .AsNoTracking()
                    .Where(r => r.Status != OrderStatus.Cancelled && r.IsSettledWithCourier && list.Contains(r.OrderNumber))
                    .ToListAsync();

                foreach (var r in matches)
                {
                    settledRtnByNumber[r.OrderNumber] = r;
                }
            }
        }

        var childRtnParentNamesToCheck = candidateOrders
            .Where(o => (!o.IsSettledWithCourier || !o.IsReturnSettledWithCourier) &&
                        o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                        o.OrderNumber.Length > 4)
            .Select(o => o.OrderNumber[..^4])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var settledParentByNumber = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        if (childRtnParentNamesToCheck.Count > 0)
        {
            foreach (var chunk in childRtnParentNamesToCheck.Chunk(500))
            {
                var list = chunk.ToList();
                var matches = await db.Orders
                    .AsNoTracking()
                    .Where(p => p.Status != OrderStatus.Cancelled &&
                                p.IsSettledWithCourier &&
                                p.IsReturnSettledWithCourier &&
                                list.Contains(p.OrderNumber))
                    .ToListAsync();

                foreach (var p in matches)
                {
                    settledParentByNumber[p.OrderNumber] = p;
                }
            }
        }

        int repairedCount = 0;

        foreach (var o in candidateOrders)
        {
            bool changed = false;

            // Rule 1: PrepareExcelReconciliation reset IsSettledWithCourier = false leaving active settlement reference intact
            if (!o.IsSettledWithCourier && HasActiveSettlement(o.CourierSettlementReference))
            {
                o.IsSettledWithCourier = true;
                o.CourierSettlementDate ??= o.UpdatedAt ?? o.CreatedAt;
                changed = true;
            }

            // Rule 2: PrepareExcelReconciliation reset IsReturnSettledWithCourier = false leaving active return settlement reference intact
            if (!o.IsReturnSettledWithCourier && HasActiveSettlement(o.ReturnCourierSettlementReference))
            {
                o.IsReturnSettledWithCourier = true;
                o.ReturnCourierSettlementDate ??= o.CourierSettlementDate ?? o.UpdatedAt ?? o.CreatedAt;
                if (!o.IsSettledWithCourier && HasActiveSettlement(o.CourierSettlementReference ?? o.ReturnCourierSettlementReference))
                {
                    o.IsSettledWithCourier = true;
                    o.CourierSettlementReference ??= o.ReturnCourierSettlementReference;
                    o.CourierSettlementDate ??= o.ReturnCourierSettlementDate;
                }
                changed = true;
            }

            // Rule 3: Orders whose first settlement (or child -RTN settlement) already covered their return
            if (o.IsSettledWithCourier && !o.IsReturnSettledWithCourier)
            {
                bool isRtnOrder = o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase);
                bool hasValidBatch = string.IsNullOrWhiteSpace(o.CourierSettlementReference) || HasActiveSettlement(o.CourierSettlementReference);

                if (isRtnOrder && hasValidBatch)
                {
                    o.IsReturnSettledWithCourier = true;
                    o.ReturnCourierSettlementDate ??= o.CourierSettlementDate;
                    o.ReturnCourierSettlementReference ??= o.CourierSettlementReference;
                    if (!o.ReturnActualDeliveryCost.HasValue || o.ReturnActualDeliveryCost.Value == 0)
                        o.ReturnActualDeliveryCost = o.ActualDeliveryCost;
                    changed = true;
                }
                else if (!isRtnOrder && settledRtnByNumber.TryGetValue(o.OrderNumber + "-RTN", out var childRtn))
                {
                    o.IsReturnSettledWithCourier = true;
                    o.ReturnCourierSettlementDate ??= childRtn.CourierSettlementDate;
                    o.ReturnCourierSettlementReference ??= !string.IsNullOrEmpty(childRtn.CourierSettlementReference)
                        ? $"RTN-CHILD:{childRtn.CourierSettlementReference}"
                        : null;
                    if (!o.ReturnActualDeliveryCost.HasValue || o.ReturnActualDeliveryCost.Value == 0)
                        o.ReturnActualDeliveryCost = childRtn.ActualDeliveryCost;
                    changed = true;
                }
                else if (hasValidBatch && (returnStatuses.Contains(o.Status) || (int)o.Status == 11))
                {
                    DateTime? earliestReturnHistAt = o.StatusHistory?
                        .Where(h => h.Status == OrderStatus.Returned ||
                                    h.Status == OrderStatus.PartiallyReturned ||
                                    h.Status == OrderStatus.ReturnInShipping)
                        .Select(h => (DateTime?)h.CreatedAt)
                        .Min();

                    bool wasAlreadyReturnedBeforeSettlement =
                        o.CourierSettlementDate.HasValue &&
                        earliestReturnHistAt.HasValue &&
                        earliestReturnHistAt.Value <= o.CourierSettlementDate.Value.AddSeconds(5);

                    bool isUncollectedReturn = uncollectedOrderIds.Contains(o.Id);
                    bool neverDelivered = !o.ActualDeliveryDate.HasValue;

                    if (neverDelivered || isUncollectedReturn || wasAlreadyReturnedBeforeSettlement)
                    {
                        o.IsReturnSettledWithCourier = true;
                        o.ReturnCourierSettlementDate ??= o.CourierSettlementDate;
                        o.ReturnCourierSettlementReference ??= o.CourierSettlementReference;
                        if (!o.ReturnActualDeliveryCost.HasValue || o.ReturnActualDeliveryCost.Value == 0)
                            o.ReturnActualDeliveryCost = o.ActualDeliveryCost;
                        changed = true;
                    }
                }
            }

            // Rule 4: Close unsettled -RTN shadow order when its parent order already has an active return settlement
            if ((!o.IsSettledWithCourier || !o.IsReturnSettledWithCourier) &&
                o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                o.OrderNumber.Length > 4 &&
                settledParentByNumber.TryGetValue(o.OrderNumber[..^4], out var settledParent))
            {
                string? parentRetRef = !string.IsNullOrWhiteSpace(settledParent.ReturnCourierSettlementReference)
                    ? settledParent.ReturnCourierSettlementReference
                    : settledParent.CourierSettlementReference;

                bool parentHasActiveReturn = string.IsNullOrWhiteSpace(parentRetRef) || HasActiveSettlement(parentRetRef);
                if (parentHasActiveReturn && SyncChildRtnFromSettledParent(o, settledParent, o.UpdatedAt ?? o.CreatedAt))
                    changed = true;
            }

            if (changed)
                repairedCount++;
        }

        if (repairedCount > 0)
        {
            await db.SaveChangesAsync();
        }

        return repairedCount;
    }

    /// <summary>
    /// Propagates a parent order's completed delivery+return settlement flags to its shadow -RTN record
    /// without altering any JournalEntries.
    /// </summary>
    public static bool SyncChildRtnFromSettledParent(Order childRtn, Order settledParent, DateTime? fallbackDate = null)
    {
        if (!settledParent.IsSettledWithCourier || !settledParent.IsReturnSettledWithCourier)
            return false;

        string? parentRetRef = !string.IsNullOrWhiteSpace(settledParent.ReturnCourierSettlementReference)
            ? settledParent.ReturnCourierSettlementReference
            : settledParent.CourierSettlementReference;
        string? rawParentRef = parentRetRef != null && parentRetRef.StartsWith("RTN-CHILD:", StringComparison.OrdinalIgnoreCase)
            ? parentRetRef.Substring("RTN-CHILD:".Length)
            : parentRetRef;
        string? markerRef = !string.IsNullOrWhiteSpace(rawParentRef)
            ? (rawParentRef.StartsWith("PARENT-SETTLED:", StringComparison.OrdinalIgnoreCase) ? rawParentRef : $"PARENT-SETTLED:{rawParentRef}")
            : null;
        DateTime? retDate = settledParent.ReturnCourierSettlementDate ?? settledParent.CourierSettlementDate ?? fallbackDate ?? childRtn.UpdatedAt ?? childRtn.CreatedAt;

        bool changed = false;
        if (!childRtn.IsSettledWithCourier)
        {
            childRtn.IsSettledWithCourier = true;
            childRtn.CourierSettlementDate ??= retDate;
            childRtn.CourierSettlementReference ??= markerRef;
            changed = true;
        }
        if (!childRtn.IsReturnSettledWithCourier)
        {
            childRtn.IsReturnSettledWithCourier = true;
            childRtn.ReturnCourierSettlementDate ??= retDate;
            childRtn.ReturnCourierSettlementReference ??= markerRef;
            changed = true;
        }
        if (!childRtn.ReturnActualDeliveryCost.HasValue || childRtn.ReturnActualDeliveryCost.Value == 0)
            childRtn.ReturnActualDeliveryCost = settledParent.ReturnActualDeliveryCost ?? childRtn.ActualDeliveryCost;

        return changed;
    }
}
