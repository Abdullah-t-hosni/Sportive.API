using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Services.HR;

public static class CommissionCalculator
{
    public sealed class PeriodContext
    {
        private readonly IReadOnlyList<Order> _orders;
        private readonly IReadOnlyList<StoreOrderLedger> _storeLedgers;
        private readonly IReadOnlyDictionary<int, GroupCommissionShare> _groupCommissions;
        private readonly IReadOnlyDictionary<int, CommissionScheme> _schemesById;
        private readonly IReadOnlyList<Order> _rtnOrders;
        private readonly IReadOnlyList<CommissionGroup> _groups;
        private readonly DateTime _startOfPeriod;
        private readonly DateTime _endOfPeriodExclusive;

        public PeriodContext(
            IReadOnlyList<Order> orders,
            IReadOnlyList<StoreOrderLedger> storeLedgers,
            IReadOnlyDictionary<int, GroupCommissionShare> groupCommissions,
            IReadOnlyDictionary<int, CommissionScheme> schemesById,
            DateTime startOfPeriod,
            DateTime endOfPeriodExclusive,
            IReadOnlyList<Order>? rtnOrders = null,
            IReadOnlyList<CommissionGroup>? groups = null)
        {
            _orders = orders;
            _storeLedgers = storeLedgers;
            _groupCommissions = groupCommissions;
            _schemesById = schemesById;
            _startOfPeriod = startOfPeriod;
            _endOfPeriodExclusive = endOfPeriodExclusive;
            _rtnOrders = rtnOrders ?? Array.Empty<Order>();
            _groups = groups ?? Array.Empty<CommissionGroup>();
        }

        internal IReadOnlyList<Order> Orders => _orders;
        internal IReadOnlyList<StoreOrderLedger> StoreLedgers => _storeLedgers;
        internal IReadOnlyDictionary<int, GroupCommissionShare> GroupCommissions => _groupCommissions;
        internal IReadOnlyDictionary<int, CommissionScheme> SchemesById => _schemesById;
        internal IReadOnlyList<Order> RtnOrders => _rtnOrders;
        internal IReadOnlyList<CommissionGroup> Groups => _groups;
        internal DateTime StartOfPeriod => _startOfPeriod;
        internal DateTime EndOfPeriodExclusive => _endOfPeriodExclusive;

        public bool HasGroupShare(int employeeId) => _groupCommissions.ContainsKey(employeeId);

        public EmployeeCommissionResult CalculateForEmployee(Employee emp)
            => CommissionCalculator.CalculateForEmployee(
                emp, _orders, _storeLedgers, _groupCommissions, _schemesById, _startOfPeriod, _endOfPeriodExclusive);
    }

    public static async Task<PeriodContext> LoadPeriodContextAsync(
        AppDbContext db,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        var periodRtnOrders = await db.Orders
            .AsNoTracking()
            .Where(o => o.Status != OrderStatus.Cancelled &&
                        o.OrderNumber.EndsWith("-RTN") &&
                        o.CreatedAt >= startOfPeriod &&
                        o.CreatedAt < endOfPeriodExclusive)
            .ToListAsync();

        var orders = await FetchPeriodOrdersAsync(db, startOfPeriod, endOfPeriodExclusive);

        var rtnParentOrderNumbers = periodRtnOrders
            .Where(o => o.Source == OrderSource.Website && o.OrderNumber.Length > 4)
            .Select(o => o.OrderNumber[..^4])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (rtnParentOrderNumbers.Count > 0)
        {
            var loadedOrderNumbers = orders
                .Select(o => o.OrderNumber)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var missingParentNumbers = rtnParentOrderNumbers
                .Where(n => !loadedOrderNumbers.Contains(n))
                .ToList();

            if (missingParentNumbers.Count > 0)
            {
                foreach (var batch in missingParentNumbers.Chunk(500))
                {
                    var batchList = batch.ToList();
                    var parentBatch = await db.Orders
                        .AsNoTracking()
                        .AsSplitQuery()
                        .Include(o => o.Items)
                        .Include(o => o.StatusHistory)
                        .Where(o => o.Status != OrderStatus.Cancelled &&
                                    o.Source == OrderSource.Website &&
                                    batchList.Contains(o.OrderNumber))
                        .ToListAsync();

                    orders.AddRange(parentBatch);
                }

                orders = orders
                    .GroupBy(o => o.Id)
                    .Select(g => g.First())
                    .ToList();
            }
        }

        var storeOrders = orders
            .Where(IsStoreOrderCandidate)
            .ToList();

        var storeOrderIds = storeOrders
            .Select(o => o.Id)
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var returnRequests = new List<ReturnExchangeRequest>();
        foreach (var batch in storeOrderIds.Chunk(500))
        {
            var batchList = batch.ToList();
            var reqBatch = await db.ReturnExchangeRequests
                .AsNoTracking()
                .AsSplitQuery()
                .Include(r => r.Items)
                .Where(r => batchList.Contains(r.OrderId) &&
                            r.Type == ReturnExchangeType.Return &&
                            (r.Status == ReturnExchangeStatus.Approved ||
                             r.Status == ReturnExchangeStatus.ReceivedAtWarehouse ||
                             r.Status == ReturnExchangeStatus.Completed))
                .ToListAsync();

            returnRequests.AddRange(reqBatch);
        }

        var allRtnOrders = new List<Order>(periodRtnOrders);
        var loadedRtnNumbers = allRtnOrders
            .Select(o => o.OrderNumber)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missingRtnNumbers = storeOrders
            .Select(o => o.OrderNumber + "-RTN")
            .Where(n => !loadedRtnNumbers.Contains(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var batch in missingRtnNumbers.Chunk(500))
        {
            var batchList = batch.ToList();
            var rtnBatch = await db.Orders
                .AsNoTracking()
                .Where(o => o.Status != OrderStatus.Cancelled && batchList.Contains(o.OrderNumber))
                .ToListAsync();

            allRtnOrders.AddRange(rtnBatch);
        }

        var mergedOrdersForLedger = orders
            .Concat(allRtnOrders)
            .GroupBy(o => o.Id > 0 ? o.Id.ToString() : o.OrderNumber, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var storeLedgers = BuildStoreOrderLedgers(mergedOrdersForLedger, returnRequests);

        var groups = await db.CommissionGroups
            .AsNoTracking()
            .AsSplitQuery()
            .Include(g => g.Members)
            .Include(g => g.Tiers)
            .ToListAsync();
        var schemesById = await db.CommissionSchemes
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Tiers)
            .ToDictionaryAsync(s => s.Id);

        var groupCommissions = BuildGroupCommissionMap(
            groups, orders, storeLedgers, schemesById, startOfPeriod, endOfPeriodExclusive);

        var distinctRtnOrders = allRtnOrders
            .GroupBy(o => o.Id > 0 ? o.Id.ToString() : o.OrderNumber, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        return new PeriodContext(orders, storeLedgers, groupCommissions, schemesById, startOfPeriod, endOfPeriodExclusive, distinctRtnOrders, groups);
    }

    public readonly record struct TierRule(decimal MinAmount, decimal MaxAmount, decimal Rate);

    public readonly record struct StoreReturnEvent(
        DateTime ReturnDate,
        decimal ReturnedSalesAmount,
        int ReturnedItemsCount,
        string ReturnDateSource = "StatusHistory",
        bool UsedFallbackReturnDate = false,
        string? ReturnNote = null);

    public sealed record StoreOrderLedger(
        Order Order,
        bool WasEverDelivered,
        DateTime EffectiveDeliveryDate,
        decimal NetProductsPaid,
        int TotalItemsCount,
        IReadOnlyList<StoreReturnEvent> ReturnEvents,
        string DeliveryDateSource = "ActualDeliveryDate",
        DateTime? ValidHistoryDeliveredAt = null,
        DateTime? ValidActualDeliveryDate = null);

    public readonly record struct StoreWindowMetrics(
        decimal GrossDeliveredSales,
        decimal ReturnedAfterDeliverySales,
        decimal NetSales,
        int GrossItemsCount,
        int ReturnedItemsCount,
        int NetItemsCount,
        int DeliveredOrdersCount,
        int ReturnedOrdersCount);

    public sealed record GroupCommissionShare(
        decimal EarnedCommission,
        decimal RelevantSales,
        decimal AppliedRate,
        string GroupName,
        CommissionType Type,
        CommissionBasis Basis,
        bool IsStoreBasis,
        int ActiveMembersCount,
        int OrdersCount,
        decimal GrossSales = 0m,
        decimal ReturnedSales = 0m,
        int ReturnedOrdersCount = 0);

    public sealed record EmployeeCommissionResult(
        decimal EarnedCommission,
        decimal RelevantSales,
        decimal AppliedRate,
        decimal DefaultRate,
        decimal TargetAmount,
        CommissionType Type,
        CommissionBasis Basis,
        bool IsStoreBasis,
        bool IsGroup,
        string? GroupName,
        int OrdersCount,
        string? AuditNote);

    public static bool IsStoreEmployee(Employee? emp)
        => emp != null && (emp.BranchId == 5 || emp.CostCenter == OrderSource.Website);

    public static bool IsStoreGroup(CommissionGroup g)
        => g.Members.Any(m => m.BranchId == 5 || m.CostCenter == OrderSource.Website);

    public static bool IsEmployeeEligibleForPayrollPeriod(Employee e, DateTime startOfPeriod, DateTime endOfPeriod)
    {
        if (e.HireDate != default && e.HireDate.Date > endOfPeriod.Date)
            return false;

        if (e.Status == EmployeeStatus.Active)
            return true;

        if (e.TerminationDate.HasValue && e.TerminationDate.Value.Date >= startOfPeriod.Date)
            return true;

        return false;
    }

    public static Task<List<Order>> FetchPeriodOrdersAsync(AppDbContext db, DateTime startOfPeriod, DateTime endOfPeriodExclusive)
    {
        return db.Orders
            .AsNoTracking()
            .AsSplitQuery()
            .Include(o => o.Items)
            .Include(o => o.StatusHistory)
            .Where(o => o.Status != OrderStatus.Cancelled &&
                !o.OrderNumber.EndsWith("-RTN") &&
                (
                    (o.CreatedAt >= startOfPeriod && o.CreatedAt < endOfPeriodExclusive)
                    ||
                    (o.Source == OrderSource.Website &&
                        (
                            (o.ActualDeliveryDate.HasValue && o.ActualDeliveryDate >= startOfPeriod && o.ActualDeliveryDate < endOfPeriodExclusive)
                            || ((o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.ReturnInShipping) &&
                                o.UpdatedAt.HasValue && o.UpdatedAt >= startOfPeriod && o.UpdatedAt < endOfPeriodExclusive)
                            || o.StatusHistory.Any(h =>
                                (h.Status == OrderStatus.Delivered ||
                                 h.Status == OrderStatus.Returned ||
                                 h.Status == OrderStatus.PartiallyReturned ||
                                 h.Status == OrderStatus.ReturnInShipping) &&
                                h.CreatedAt >= startOfPeriod && h.CreatedAt < endOfPeriodExclusive)
                            || db.ReturnExchangeRequests.Any(r =>
                                r.OrderId == o.Id &&
                                r.Type == ReturnExchangeType.Return &&
                                (r.Status == ReturnExchangeStatus.Approved ||
                                 r.Status == ReturnExchangeStatus.ReceivedAtWarehouse ||
                                 r.Status == ReturnExchangeStatus.Completed) &&
                                (r.ReceivedAtWarehouseAt ?? r.UpdatedAt ?? r.CreatedAt) >= startOfPeriod &&
                                (r.ReceivedAtWarehouseAt ?? r.UpdatedAt ?? r.CreatedAt) < endOfPeriodExclusive)
                        ))
                )
            )
            .ToListAsync();
    }

    private static bool IsStoreOrderCandidate(Order o)
        => o.Status != OrderStatus.Cancelled &&
           o.Source == OrderSource.Website &&
           !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase);

    private static bool IsCourierFullReturnRtn(Order rtn)
        => rtn.Status == OrderStatus.Returned &&
           (rtn.TotalAmount <= 0m || string.Equals(rtn.ShippingType, "AS", StringComparison.OrdinalIgnoreCase));

    internal static (DateTime StartInclusive, DateTime EndExclusive)? GetServiceWindow(
        Employee emp,
        DateTime periodStart,
        DateTime periodEndExclusive)
        => ResolveServiceWindow(emp, periodStart, periodEndExclusive);

    private static (DateTime StartInclusive, DateTime EndExclusive)? ResolveServiceWindow(
        Employee emp,
        DateTime periodStart,
        DateTime periodEndExclusive)
    {
        var pStart = periodStart.Date;
        var pEnd = periodEndExclusive.AddDays(-1).Date;
        if (!IsEmployeeEligibleForPayrollPeriod(emp, pStart, pEnd))
            return null;

        var effStart = emp.HireDate != default && emp.HireDate.Date > pStart ? emp.HireDate.Date : pStart;
        var effEnd = emp.Status != EmployeeStatus.Active && emp.TerminationDate.HasValue && emp.TerminationDate.Value.Date < pEnd
            ? emp.TerminationDate.Value.Date
            : pEnd;
        var effEndExclusive = effEnd.AddDays(1);
        return effStart < effEndExclusive ? (effStart, effEndExclusive) : null;
    }

    private static decimal ScaleReturnAmount(decimal rawReturned, decimal itemsSum, decimal netProductsPaid)
    {
        if (rawReturned <= 0m || netProductsPaid <= 0m) return 0m;
        decimal scaled = (itemsSum > 0m && netProductsPaid < itemsSum)
            ? rawReturned * (netProductsPaid / itemsSum)
            : rawReturned;
        return Math.Min(netProductsPaid, scaled);
    }

    /// <summary>
    /// Builds a chronological ledger of store deliveries and post-delivery returns (same-period,
    /// cross-period, partial with discount scaling, and courier -RTN return settlements) while
    /// ignoring failed courier deliveries that never reached Delivered.
    /// </summary>
    public static List<StoreOrderLedger> BuildStoreOrderLedgers(
        IEnumerable<Order> allOrders,
        IEnumerable<ReturnExchangeRequest>? returnRequests = null)
    {
        var orderList = allOrders.ToList();

        var rtnByParentNumber = orderList
            .Where(o => o.Status != OrderStatus.Cancelled &&
                        o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                        o.OrderNumber.Length > 4)
            .GroupBy(o => o.OrderNumber[..^4], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var returnReqsByOrderId = (returnRequests ?? Enumerable.Empty<ReturnExchangeRequest>())
            .Where(r => r.Type == ReturnExchangeType.Return &&
                        (r.Status == ReturnExchangeStatus.Approved ||
                         r.Status == ReturnExchangeStatus.ReceivedAtWarehouse ||
                         r.Status == ReturnExchangeStatus.Completed))
            .GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var storeOrders = orderList
            .Where(IsStoreOrderCandidate)
            .GroupBy(o => o.Id > 0 ? o.Id.ToString() : o.OrderNumber, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var ledgers = new List<StoreOrderLedger>(storeOrders.Count);

        foreach (var o in storeOrders)
        {
            if (o.Status == OrderStatus.Pending ||
                o.Status == OrderStatus.Confirmed ||
                o.Status == OrderStatus.Processing ||
                o.Status == OrderStatus.ReadyForPickup ||
                o.Status == OrderStatus.OutForDelivery)
                continue;

            rtnByParentNumber.TryGetValue(o.OrderNumber, out var matchingRtnList);
            var courierFullReturnRtn = matchingRtnList?
                .Where(IsCourierFullReturnRtn)
                .OrderBy(r => r.CreatedAt)
                .FirstOrDefault();

            DateTime? historyDeliveredAt = o.StatusHistory?
                .Where(h => h.Status == OrderStatus.Delivered)
                .Select(h => (DateTime?)h.CreatedAt)
                .Max();

            // Exclude orders mistakenly marked Delivered and later reverted to pre-delivery before returning.
            DateTime? revertedToPreDeliveryAt = (o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping) && historyDeliveredAt.HasValue
                ? o.StatusHistory?
                    .Where(h => h.CreatedAt > historyDeliveredAt.Value &&
                                (h.Status == OrderStatus.Pending ||
                                 h.Status == OrderStatus.Confirmed ||
                                 h.Status == OrderStatus.Processing ||
                                 h.Status == OrderStatus.ReadyForPickup ||
                                 h.Status == OrderStatus.OutForDelivery))
                    .Select(h => (DateTime?)h.CreatedAt)
                    .Max()
                : null;

            bool deliveryWasRevertedWithoutRedelivery =
                revertedToPreDeliveryAt.HasValue &&
                (!o.ActualDeliveryDate.HasValue || o.ActualDeliveryDate.Value <= revertedToPreDeliveryAt.Value);

            DateTime? validHistoryDeliveredAt = deliveryWasRevertedWithoutRedelivery ? null : historyDeliveredAt;
            DateTime? validActualDeliveryDate = deliveryWasRevertedWithoutRedelivery ? null : o.ActualDeliveryDate;

            bool wasEverDelivered =
                o.Status == OrderStatus.Delivered ||
                o.Status == OrderStatus.PartiallyReturned ||
                validActualDeliveryDate.HasValue ||
                validHistoryDeliveredAt.HasValue;

            if (!wasEverDelivered)
                continue;

            DateTime effectiveDeliveryDate =
                validActualDeliveryDate ??
                validHistoryDeliveredAt ??
                o.CreatedAt;

            string deliveryDateSource = validActualDeliveryDate.HasValue
                ? "ActualDeliveryDate"
                : validHistoryDeliveredAt.HasValue
                    ? "StatusHistory(Delivered)"
                    : "CreatedAt (Fallback)";

            decimal netProductsPaid = Math.Max(0m, o.TotalAmount - o.DeliveryFee);
            var items = o.Items?.ToList() ?? new List<OrderItem>();
            decimal itemsSum = items.Sum(i => i.TotalPrice);
            int totalItemsCount = items.Sum(i => Math.Max(0, i.Quantity));

            DateTime? historyReturnedAt = o.StatusHistory?
                .Where(h => h.Status == OrderStatus.Returned)
                .Select(h => (DateTime?)h.CreatedAt)
                .Max();
            DateTime? historyPartialReturnedAt = o.StatusHistory?
                .Where(h => h.Status == OrderStatus.PartiallyReturned)
                .Select(h => (DateTime?)h.CreatedAt)
                .Max();
            DateTime? historyReturnInShippingAt = o.StatusHistory?
                .Where(h => h.Status == OrderStatus.ReturnInShipping)
                .Select(h => (DateTime?)h.CreatedAt)
                .Max();

            var orderReturnReqs = o.Id > 0 && returnReqsByOrderId.TryGetValue(o.Id, out var reqs)
                ? reqs
                : new List<ReturnExchangeRequest>();

            DateTime ResolveRequestDate(ReturnExchangeRequest req)
            {
                if (req.Status == ReturnExchangeStatus.Approved)
                    return historyReturnInShippingAt ?? req.UpdatedAt ?? req.CreatedAt;

                return req.ReceivedAtWarehouseAt ??
                       (o.Status == OrderStatus.Returned ? historyReturnedAt : historyPartialReturnedAt) ??
                       req.UpdatedAt ??
                       req.CreatedAt;
            }

            decimal remainingNetSales = netProductsPaid;
            int remainingItemsCount = totalItemsCount;
            var returnEvents = new List<StoreReturnEvent>();
            var allocatedReqQtyByItemId = new Dictionary<int, int>();

            // 1. Attribute explicit ReturnExchangeRequests (supports multi-month partial returns and approved ReturnInShipping)
            var itemsById = items.Where(i => i.Id > 0).ToDictionary(i => i.Id);
            foreach (var req in orderReturnReqs.OrderBy(ResolveRequestDate))
            {
                var reqItems = req.Items?.ToList() ?? new List<ReturnExchangeRequestItem>();
                if (reqItems.Count == 0)
                    continue;

                decimal rawReqReturned = 0m;
                int reqUnits = 0;

                foreach (var ri in reqItems)
                {
                    if (!itemsById.TryGetValue(ri.OrderItemId, out var oi) || oi.Quantity <= 0 || ri.Quantity <= 0)
                        continue;

                    allocatedReqQtyByItemId.TryGetValue(oi.Id, out int alreadyAllocated);
                    int availableUnits = Math.Max(0, oi.Quantity - alreadyAllocated);
                    int unitsForReq = Math.Min(availableUnits, ri.Quantity);
                    if (unitsForReq <= 0)
                        continue;

                    allocatedReqQtyByItemId[oi.Id] = alreadyAllocated + unitsForReq;
                    rawReqReturned += (oi.TotalPrice / oi.Quantity) * unitsForReq;
                    reqUnits += unitsForReq;
                }

                decimal scaledReqReturned = ScaleReturnAmount(rawReqReturned, itemsSum, netProductsPaid);
                decimal deductedSales = Math.Min(remainingNetSales, scaledReqReturned);
                int deductedUnits = Math.Min(remainingItemsCount, reqUnits);

                if (deductedSales > 0m || deductedUnits > 0)
                {
                    remainingNetSales -= deductedSales;
                    remainingItemsCount -= deductedUnits;
                    bool usedReqFallback = req.Status == ReturnExchangeStatus.Approved
                        ? !historyReturnInShippingAt.HasValue
                        : (!req.ReceivedAtWarehouseAt.HasValue && !(o.Status == OrderStatus.Returned ? historyReturnedAt.HasValue : historyPartialReturnedAt.HasValue));
                    string reqSrc = req.Status == ReturnExchangeStatus.Approved
                        ? (historyReturnInShippingAt.HasValue ? "StatusHistory(ReturnInShipping)" : "ReturnRequest(Approved)")
                        : (req.ReceivedAtWarehouseAt.HasValue
                            ? "ReturnRequest(Warehouse)"
                            : ((o.Status == OrderStatus.Returned ? historyReturnedAt.HasValue : historyPartialReturnedAt.HasValue)
                                ? "StatusHistory(Return)"
                                : "ReturnRequest(Fallback)"));
                    returnEvents.Add(new StoreReturnEvent(
                        ResolveRequestDate(req),
                        deductedSales,
                        deductedUnits,
                        reqSrc,
                        usedReqFallback,
                        "مرتجع جزئي/طلب استرجاع"));
                }
            }

            // 2. Handle partial return quantities recorded directly on OrderItems without ReturnExchangeRequests
            if (o.Status != OrderStatus.Returned)
            {
                decimal rawUnrequestedPartial = 0m;
                int unrequestedUnits = 0;

                foreach (var oi in items)
                {
                    if (oi.Quantity <= 0 || oi.ReturnedQuantity <= 0)
                        continue;

                    allocatedReqQtyByItemId.TryGetValue(oi.Id, out int allocated);
                    int returnedUnits = Math.Min(oi.Quantity, oi.ReturnedQuantity);
                    int extraUnits = Math.Max(0, returnedUnits - allocated);
                    if (extraUnits <= 0)
                        continue;

                    rawUnrequestedPartial += (oi.TotalPrice / oi.Quantity) * extraUnits;
                    unrequestedUnits += extraUnits;
                }

                decimal scaledPartial = ScaleReturnAmount(rawUnrequestedPartial, itemsSum, netProductsPaid);
                decimal deductedSales = Math.Min(remainingNetSales, scaledPartial);
                int deductedUnits = Math.Min(remainingItemsCount, unrequestedUnits);

                if (deductedSales > 0m || deductedUnits > 0)
                {
                    remainingNetSales -= deductedSales;
                    remainingItemsCount -= deductedUnits;

                    DateTime partialDate =
                        historyPartialReturnedAt ??
                        historyReturnInShippingAt ??
                        o.UpdatedAt ??
                        effectiveDeliveryDate;

                    bool usedPartialFallback = !historyPartialReturnedAt.HasValue && !historyReturnInShippingAt.HasValue;
                    string partialSrc = historyPartialReturnedAt.HasValue
                        ? "StatusHistory(PartiallyReturned)"
                        : historyReturnInShippingAt.HasValue
                            ? "StatusHistory(ReturnInShipping)"
                            : (o.UpdatedAt.HasValue ? "UpdatedAt (Fallback)" : "DeliveryDate (Fallback)");

                    returnEvents.Add(new StoreReturnEvent(
                        partialDate,
                        deductedSales,
                        deductedUnits,
                        partialSrc,
                        usedPartialFallback,
                        "مرتجع جزئي بدون طلب استرجاع"));
                }
            }

            // 3. Final full return (OrderStatus.Returned, full ReturnInShipping without partial item requests, or AS/zero-COD -RTN)
            bool hasItemLevelReturnRequests = orderReturnReqs.Any(r => r.Items != null && r.Items.Count > 0);
            bool isFullReturnInShipping = o.Status == OrderStatus.ReturnInShipping && !hasItemLevelReturnRequests;
            bool isCourierSettledFullReturn = o.Status == OrderStatus.Delivered && courierFullReturnRtn != null;
            bool isFullReturn =
                o.Status == OrderStatus.Returned ||
                isFullReturnInShipping ||
                isCourierSettledFullReturn;

            if (isFullReturn && (remainingNetSales > 0m || remainingItemsCount > 0))
            {
                DateTime fullReturnDate;
                string fullReturnSrc;
                bool usedFullFallback = false;
                if (isCourierSettledFullReturn)
                {
                    fullReturnDate = courierFullReturnRtn!.CreatedAt;
                    fullReturnSrc = $"CourierRtnOrder ({courierFullReturnRtn.OrderNumber})";
                }
                else if (o.Status == OrderStatus.ReturnInShipping)
                {
                    DateTime? reqApprovalDate = orderReturnReqs.Count > 0
                        ? orderReturnReqs.Select(ResolveRequestDate).Max()
                        : null;
                    fullReturnDate = historyReturnInShippingAt ?? reqApprovalDate ?? o.UpdatedAt ?? effectiveDeliveryDate;
                    fullReturnSrc = historyReturnInShippingAt.HasValue
                        ? "StatusHistory(ReturnInShipping)"
                        : reqApprovalDate.HasValue
                            ? "ReturnRequest"
                            : (o.UpdatedAt.HasValue ? "UpdatedAt (Fallback)" : "DeliveryDate (Fallback)");
                    usedFullFallback = !historyReturnInShippingAt.HasValue && !reqApprovalDate.HasValue;
                }
                else
                {
                    DateTime? reqCompletionDate = orderReturnReqs.Count > 0
                        ? orderReturnReqs.Select(ResolveRequestDate).Max()
                        : null;
                    fullReturnDate =
                        historyReturnedAt ??
                        reqCompletionDate ??
                        historyReturnInShippingAt ??
                        courierFullReturnRtn?.CreatedAt ??
                        o.UpdatedAt ??
                        effectiveDeliveryDate;

                    fullReturnSrc = historyReturnedAt.HasValue
                        ? "StatusHistory(Returned)"
                        : reqCompletionDate.HasValue
                            ? "ReturnRequest"
                            : historyReturnInShippingAt.HasValue
                                ? "StatusHistory(ReturnInShipping)"
                                : courierFullReturnRtn != null
                                    ? $"CourierRtnOrder ({courierFullReturnRtn.OrderNumber})"
                                    : (o.UpdatedAt.HasValue ? "UpdatedAt (Fallback)" : "DeliveryDate (Fallback)");

                    usedFullFallback = !historyReturnedAt.HasValue && !reqCompletionDate.HasValue && !historyReturnInShippingAt.HasValue && courierFullReturnRtn == null;
                }

                returnEvents.Add(new StoreReturnEvent(
                    fullReturnDate,
                    remainingNetSales,
                    remainingItemsCount,
                    fullReturnSrc,
                    usedFullFallback,
                    isCourierSettledFullReturn ? "تسوية شحن مرتجع (-RTN)" : null));
            }

            ledgers.Add(new StoreOrderLedger(
                Order: o,
                WasEverDelivered: true,
                EffectiveDeliveryDate: effectiveDeliveryDate,
                NetProductsPaid: netProductsPaid,
                TotalItemsCount: totalItemsCount,
                ReturnEvents: returnEvents,
                DeliveryDateSource: deliveryDateSource,
                ValidHistoryDeliveredAt: validHistoryDeliveredAt,
                ValidActualDeliveryDate: validActualDeliveryDate));
        }

        return ledgers;
    }

    public static StoreWindowMetrics EvaluateStoreSalesForWindow(
        IReadOnlyList<StoreOrderLedger> ledgers,
        DateTime startInclusive,
        DateTime endExclusive)
    {
        decimal grossDelivered = 0m;
        decimal returnedAfterDelivery = 0m;
        int grossItems = 0;
        int returnedItems = 0;
        int deliveredOrdersCount = 0;
        int returnedOrdersCount = 0;

        foreach (var ledger in ledgers)
        {
            if (!ledger.WasEverDelivered)
                continue;

            if (ledger.EffectiveDeliveryDate >= startInclusive && ledger.EffectiveDeliveryDate < endExclusive)
            {
                grossDelivered += ledger.NetProductsPaid;
                grossItems += ledger.TotalItemsCount;
                deliveredOrdersCount++;
            }

            bool hasReturnInWindow = false;
            foreach (var ret in ledger.ReturnEvents)
            {
                if (ret.ReturnDate >= startInclusive && ret.ReturnDate < endExclusive)
                {
                    returnedAfterDelivery += ret.ReturnedSalesAmount;
                    returnedItems += ret.ReturnedItemsCount;
                    hasReturnInWindow = true;
                }
            }

            if (hasReturnInWindow)
                returnedOrdersCount++;
        }

        return new StoreWindowMetrics(
            GrossDeliveredSales: grossDelivered,
            ReturnedAfterDeliverySales: returnedAfterDelivery,
            NetSales: Math.Max(0m, grossDelivered - returnedAfterDelivery),
            GrossItemsCount: grossItems,
            ReturnedItemsCount: returnedItems,
            NetItemsCount: Math.Max(0, grossItems - returnedItems),
            DeliveredOrdersCount: deliveredOrdersCount,
            ReturnedOrdersCount: returnedOrdersCount);
    }

    public static List<Order> FilterEmployeeOrdersForServiceWindow(
        IEnumerable<Order> orders,
        Employee emp,
        DateTime periodStart,
        DateTime periodEndExclusive,
        bool isStoreComm)
    {
        var window = ResolveServiceWindow(emp, periodStart, periodEndExclusive);
        if (!window.HasValue)
            return new List<Order>();

        var (effStart, effEndExclusive) = window.Value;
        if (isStoreComm)
            return FilterStoreOrdersForWindow(orders, effStart, effEndExclusive);

        return orders.Where(o =>
            !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
            (o.SalesPersonId == emp.AppUserId || o.SalesPersonId == emp.Id.ToString()) &&
            o.CreatedAt >= effStart && o.CreatedAt < effEndExclusive
        ).ToList();
    }

    public static List<Order> FilterStoreOrdersForWindow(IEnumerable<Order> orders, DateTime startInclusive, DateTime endExclusive)
    {
        return orders.Where(o =>
            IsStoreOrderCandidate(o) &&
            (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned) &&
            ((o.ActualDeliveryDate ?? o.CreatedAt) >= startInclusive && (o.ActualDeliveryDate ?? o.CreatedAt) < endExclusive)
        ).ToList();
    }

    public static decimal CalculateStoreNetSales(IEnumerable<Order> orders)
    {
        return BuildStoreOrderLedgers(orders)
            .Sum(l => Math.Max(0m, l.NetProductsPaid - l.ReturnEvents.Sum(r => r.ReturnedSalesAmount)));
    }

    public static int CalculateStoreDeliveredItemsCount(IEnumerable<Order> orders)
    {
        return BuildStoreOrderLedgers(orders)
            .Sum(l => Math.Max(0, l.TotalItemsCount - l.ReturnEvents.Sum(r => r.ReturnedItemsCount)));
    }

    public static decimal CalculateSingleNonStoreOrderContribution(Order o, CommissionBasis basis)
    {
        if (o.Status == OrderStatus.Cancelled || o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
            return 0m;

        decimal baseAmount = basis == CommissionBasis.NetSales ? o.TotalAmount : o.SubTotal;
        if (o.Status == OrderStatus.Returned)
            return 0m;

        decimal rawReturned = o.Items.Sum(i => i.Quantity > 0 ? (i.TotalPrice / i.Quantity) * i.ReturnedQuantity : 0m);
        if (rawReturned <= 0m)
            return Math.Max(0m, baseAmount);

        decimal itemsSum = o.Items.Sum(i => i.TotalPrice);
        decimal effectiveReturned = (itemsSum > 0m && baseAmount < itemsSum)
            ? rawReturned * (baseAmount / itemsSum)
            : rawReturned;
        return Math.Max(0m, baseAmount - effectiveReturned);
    }

    public static decimal CalculateNonStoreSales(IReadOnlyList<Order> filteredOrders, CommissionBasis basis)
    {
        decimal total = 0m;
        foreach (var o in filteredOrders)
        {
            total += CalculateSingleNonStoreOrderContribution(o, basis);
        }
        return total;
    }

    public static (decimal EarnedCommission, decimal AppliedRate, int ItemsCount) EvaluateCommission(
        IReadOnlyList<Order> relevantOrders,
        decimal relevantSales,
        CommissionType type,
        decimal defaultRate,
        decimal targetAmount,
        IReadOnlyList<TierRule> tiers,
        bool isStoreComm,
        int? storeItemsCountOverride = null)
    {
        if (type != CommissionType.TargetAchievementTiers && relevantSales < targetAmount)
            return (0m, defaultRate, 0);

        decimal earned = 0m;
        decimal appliedRate = defaultRate;
        int itemsCount = 0;

        if (type == CommissionType.PercentageOfSales)
        {
            earned = relevantSales * (defaultRate / 100m);
        }
        else if (type == CommissionType.FixedAmountPerItem)
        {
            itemsCount = isStoreComm
                ? (storeItemsCountOverride ?? CalculateStoreDeliveredItemsCount(relevantOrders))
                : relevantOrders.Sum(o => o.Items.Sum(i => Math.Max(0, i.Quantity - i.ReturnedQuantity)));
            earned = itemsCount * defaultRate;
        }
        else if (type == CommissionType.TieredPercentage)
        {
            appliedRate = ResolveTierRate(tiers, relevantSales, defaultRate);
            earned = relevantSales * (appliedRate / 100m);
        }
        else if (type == CommissionType.TargetAchievementTiers)
        {
            decimal achievementPct = targetAmount > 0 ? (relevantSales / targetAmount) * 100m : 0m;
            appliedRate = ResolveTierRate(tiers, achievementPct, defaultRate);
            earned = relevantSales * (appliedRate / 100m);
        }

        return (earned, appliedRate, itemsCount);
    }

    private static decimal ResolveTierRate(IReadOnlyList<TierRule> tiers, decimal metric, decimal defaultRate)
    {
        if (tiers.Count == 0) return defaultRate;
        var sorted = tiers.OrderBy(t => t.MinAmount).ToList();
        var applicable = sorted.Cast<TierRule?>().LastOrDefault(t => metric >= t!.Value.MinAmount && metric <= t!.Value.MaxAmount);
        if (applicable.HasValue)
            return applicable.Value.Rate;

        var last = sorted[^1];
        return metric > last.MaxAmount ? last.Rate : defaultRate;
    }

    public static Dictionary<int, GroupCommissionShare> BuildGroupCommissionMap(
        IEnumerable<CommissionGroup> groups,
        IReadOnlyList<Order> orders,
        IReadOnlyDictionary<int, CommissionScheme> schemesById,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
        => BuildGroupCommissionMap(
            groups,
            orders,
            BuildStoreOrderLedgers(orders),
            schemesById,
            startOfPeriod,
            endOfPeriodExclusive);

    public static Dictionary<int, GroupCommissionShare> BuildGroupCommissionMap(
        IEnumerable<CommissionGroup> groups,
        IReadOnlyList<Order> orders,
        IReadOnlyList<StoreOrderLedger> storeLedgers,
        IReadOnlyDictionary<int, CommissionScheme> schemesById,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        var map = new Dictionary<int, GroupCommissionShare>();
        var endInclusive = endOfPeriodExclusive.AddDays(-1);

        foreach (var g in groups)
        {
            var activeMembers = g.Members
                .Where(m => IsEmployeeEligibleForPayrollPeriod(m, startOfPeriod, endInclusive))
                .ToList();
            if (activeMembers.Count == 0) continue;

            var scheme = g.CommissionSchemeId.HasValue && schemesById.TryGetValue(g.CommissionSchemeId.Value, out var sc)
                ? sc
                : g.CommissionScheme;

            var basis = scheme != null ? scheme.Basis : g.Basis;
            var type = scheme != null ? scheme.Type : g.Type;
            var defaultRate = scheme != null ? scheme.DefaultRate : g.DefaultRate;
            var targetAmount = scheme != null ? scheme.TargetAmount : g.TargetAmount;
            var tiers = scheme != null
                ? scheme.Tiers.Select(t => new TierRule(t.MinAmount, t.MaxAmount, t.Rate)).ToList()
                : g.Tiers.Select(t => new TierRule(t.MinAmount, t.MaxAmount, t.Rate)).ToList();

            bool isStoreGrpComm = IsStoreGroup(g) || basis == CommissionBasis.OnlineStoreDeliveredNetSales;

            decimal relevantSales;
            decimal grossSales = 0m;
            decimal returnedSales = 0m;
            int ordersCount;
            int returnedOrdersCount = 0;
            decimal earnedGroupCommission;
            decimal appliedRate;

            if (isStoreGrpComm)
            {
                var storeMetrics = EvaluateStoreSalesForWindow(storeLedgers, startOfPeriod, endOfPeriodExclusive);
                relevantSales = storeMetrics.NetSales;
                grossSales = storeMetrics.GrossDeliveredSales;
                returnedSales = storeMetrics.ReturnedAfterDeliverySales;
                ordersCount = storeMetrics.DeliveredOrdersCount;
                returnedOrdersCount = storeMetrics.ReturnedOrdersCount;

                (earnedGroupCommission, appliedRate, _) = EvaluateCommission(
                    Array.Empty<Order>(),
                    relevantSales,
                    type,
                    defaultRate,
                    targetAmount,
                    tiers,
                    isStoreComm: true,
                    storeItemsCountOverride: storeMetrics.NetItemsCount);
            }
            else
            {
                var memberUserIds = g.Members.Select(m => m.AppUserId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet();
                var memberIds = g.Members.Select(m => m.Id.ToString()).ToHashSet();
                var groupOrders = orders.Where(o =>
                    !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                    o.CreatedAt >= startOfPeriod && o.CreatedAt < endOfPeriodExclusive &&
                    ((o.SalesPersonId != null && memberUserIds.Contains(o.SalesPersonId)) ||
                     (o.SalesPersonId != null && memberIds.Contains(o.SalesPersonId)))
                ).ToList();

                relevantSales = CalculateNonStoreSales(groupOrders, basis);
                ordersCount = groupOrders.Count;

                (earnedGroupCommission, appliedRate, _) = EvaluateCommission(
                    groupOrders, relevantSales, type, defaultRate, targetAmount, tiers, isStoreComm: false);
            }

            var shareAmount = Math.Round(earnedGroupCommission / activeMembers.Count, 2);
            var share = new GroupCommissionShare(
                EarnedCommission: shareAmount,
                RelevantSales: Math.Round(relevantSales, 2),
                AppliedRate: appliedRate,
                GroupName: g.Name,
                Type: type,
                Basis: basis,
                IsStoreBasis: isStoreGrpComm,
                ActiveMembersCount: activeMembers.Count,
                OrdersCount: ordersCount,
                GrossSales: Math.Round(grossSales, 2),
                ReturnedSales: Math.Round(returnedSales, 2),
                ReturnedOrdersCount: returnedOrdersCount);

            foreach (var m in activeMembers)
            {
                map[m.Id] = share;
            }
        }

        return map;
    }

    public static EmployeeCommissionResult CalculateForEmployee(
        Employee emp,
        IReadOnlyList<Order> orders,
        IReadOnlyDictionary<int, GroupCommissionShare> groupCommissions,
        IReadOnlyDictionary<int, CommissionScheme> schemesById,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive,
        IReadOnlyList<ReturnExchangeRequest>? returnRequests = null)
        => CalculateForEmployee(
            emp,
            orders,
            BuildStoreOrderLedgers(orders, returnRequests),
            groupCommissions,
            schemesById,
            startOfPeriod,
            endOfPeriodExclusive);

    public static EmployeeCommissionResult CalculateForEmployee(
        Employee emp,
        IReadOnlyList<Order> orders,
        IReadOnlyList<StoreOrderLedger> storeLedgers,
        IReadOnlyDictionary<int, GroupCommissionShare> groupCommissions,
        IReadOnlyDictionary<int, CommissionScheme> schemesById,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        if (groupCommissions.TryGetValue(emp.Id, out var gShare))
        {
            string groupNote = string.Empty;
            if (gShare.EarnedCommission > 0 || (gShare.IsStoreBasis && (gShare.RelevantSales > 0 || gShare.ReturnedSales > 0)))
            {
                groupNote = gShare.IsStoreBasis && gShare.ReturnedSales > 0
                    ? $"عمولة مجموعة ({gShare.GroupName}): {gShare.EarnedCommission:N2} ج.م (مبيعات مسلّمة: {gShare.GrossSales:N2} ج.م - مرتجعات بعد التسليم: {gShare.ReturnedSales:N2} ج.م = الصافي: {gShare.RelevantSales:N2} ج.م · {gShare.OrdersCount} تسليم / {gShare.ReturnedOrdersCount} مرتجع · ÷ {gShare.ActiveMembersCount})"
                    : $"عمولة مجموعة ({gShare.GroupName}): {gShare.EarnedCommission:N2} ج.م (صافي المبيعات: {gShare.RelevantSales:N2} ج.م · {gShare.OrdersCount} طلب · ÷ {gShare.ActiveMembersCount})";
            }

            return new EmployeeCommissionResult(
                EarnedCommission: gShare.EarnedCommission,
                RelevantSales: gShare.RelevantSales,
                AppliedRate: gShare.AppliedRate,
                DefaultRate: gShare.AppliedRate,
                TargetAmount: 0m,
                Type: gShare.Type,
                Basis: gShare.Basis,
                IsStoreBasis: gShare.IsStoreBasis,
                IsGroup: true,
                GroupName: gShare.GroupName,
                OrdersCount: gShare.OrdersCount,
                AuditNote: string.IsNullOrEmpty(groupNote) ? null : groupNote);
        }

        if (emp.CommissionSetting == null)
        {
            return new EmployeeCommissionResult(0m, 0m, 0m, 0m, 0m, CommissionType.PercentageOfSales, CommissionBasis.NetSales, false, false, null, 0, null);
        }

        var scheme = emp.CommissionSetting.CommissionSchemeId.HasValue && schemesById.TryGetValue(emp.CommissionSetting.CommissionSchemeId.Value, out var sc)
            ? sc
            : emp.CommissionSetting.CommissionScheme;

        var basis = scheme != null ? scheme.Basis : emp.CommissionSetting.Basis;
        var type = scheme != null ? scheme.Type : emp.CommissionSetting.Type;
        var defaultRate = scheme != null ? scheme.DefaultRate : emp.CommissionSetting.DefaultRate;
        var targetAmount = scheme != null ? scheme.TargetAmount : emp.CommissionSetting.TargetAmount;
        var tiers = scheme != null
            ? scheme.Tiers.Select(t => new TierRule(t.MinAmount, t.MaxAmount, t.Rate)).ToList()
            : emp.CommissionSetting.Tiers.Select(t => new TierRule(t.MinAmount, t.MaxAmount, t.Rate)).ToList();

        bool isStoreComm = IsStoreEmployee(emp) || basis == CommissionBasis.OnlineStoreDeliveredNetSales;

        decimal relevantSales;
        int ordersCount;
        decimal earnedRaw;
        decimal appliedRate;
        int itemsCount;
        StoreWindowMetrics storeMetrics = default;

        if (isStoreComm)
        {
            var window = ResolveServiceWindow(emp, startOfPeriod, endOfPeriodExclusive);
            storeMetrics = window.HasValue
                ? EvaluateStoreSalesForWindow(storeLedgers, window.Value.StartInclusive, window.Value.EndExclusive)
                : default;

            relevantSales = storeMetrics.NetSales;
            ordersCount = storeMetrics.DeliveredOrdersCount;

            (earnedRaw, appliedRate, itemsCount) = EvaluateCommission(
                Array.Empty<Order>(),
                relevantSales,
                type,
                defaultRate,
                targetAmount,
                tiers,
                isStoreComm: true,
                storeItemsCountOverride: storeMetrics.NetItemsCount);
        }
        else
        {
            var empOrders = FilterEmployeeOrdersForServiceWindow(orders, emp, startOfPeriod, endOfPeriodExclusive, isStoreComm: false);
            relevantSales = CalculateNonStoreSales(empOrders, basis);
            ordersCount = empOrders.Count;

            (earnedRaw, appliedRate, itemsCount) = EvaluateCommission(
                empOrders, relevantSales, type, defaultRate, targetAmount, tiers, isStoreComm: false);
        }

        decimal earnedCommission = Math.Round(earnedRaw, 2);
        decimal roundedSales = Math.Round(relevantSales, 2);

        string? auditNote = null;
        if (earnedCommission > 0 || (isStoreComm && (roundedSales > 0 || storeMetrics.ReturnedAfterDeliverySales > 0m)))
        {
            string basisTitle = isStoreComm ? "صافي مبيعات المتجر" : (basis == CommissionBasis.GrossSales ? "إجمالي المبيعات" : "صافي المبيعات");
            if (isStoreComm && storeMetrics.ReturnedAfterDeliverySales > 0m)
            {
                decimal grossRounded = Math.Round(storeMetrics.GrossDeliveredSales, 2);
                decimal returnedRounded = Math.Round(storeMetrics.ReturnedAfterDeliverySales, 2);
                auditNote = type == CommissionType.FixedAmountPerItem
                    ? $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م ({itemsCount} قطعة صافي [{storeMetrics.GrossItemsCount} مسلّمة - {storeMetrics.ReturnedItemsCount} مرتجع] × {appliedRate:0.##} ج.م · مسلّمة: {grossRounded:N2} ج.م - مرتجعات بعد التسليم: {returnedRounded:N2} ج.م = الصافي: {roundedSales:N2} ج.م · {storeMetrics.DeliveredOrdersCount} تسليم / {storeMetrics.ReturnedOrdersCount} مرتجع)"
                    : $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م (مبيعات مسلّمة: {grossRounded:N2} ج.م - مرتجعات بعد التسليم: {returnedRounded:N2} ج.م = الصافي: {roundedSales:N2} ج.م × {appliedRate:0.##}% · {storeMetrics.DeliveredOrdersCount} تسليم / {storeMetrics.ReturnedOrdersCount} مرتجع)";
            }
            else
            {
                auditNote = type == CommissionType.FixedAmountPerItem
                    ? $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م ({itemsCount} قطعة × {appliedRate:0.##} ج.م · مبيعات: {roundedSales:N2} ج.م · {ordersCount} طلب)"
                    : $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م (مبيعات: {roundedSales:N2} ج.م × {appliedRate:0.##}% · {ordersCount} طلب)";
            }
        }

        return new EmployeeCommissionResult(
            EarnedCommission: earnedCommission,
            RelevantSales: roundedSales,
            AppliedRate: appliedRate,
            DefaultRate: defaultRate,
            TargetAmount: targetAmount,
            Type: type,
            Basis: basis,
            IsStoreBasis: isStoreComm,
            IsGroup: false,
            GroupName: null,
            OrdersCount: ordersCount,
            AuditNote: auditNote);
    }
}
