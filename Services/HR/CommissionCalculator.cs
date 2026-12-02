using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Services.HR;

public static class CommissionCalculator
{
    public sealed class PeriodContext
    {
        private readonly IReadOnlyList<Order> _orders;
        private readonly IReadOnlyDictionary<int, GroupCommissionShare> _groupCommissions;
        private readonly IReadOnlyDictionary<int, CommissionScheme> _schemesById;
        private readonly DateTime _startOfPeriod;
        private readonly DateTime _endOfPeriodExclusive;

        internal PeriodContext(
            IReadOnlyList<Order> orders,
            IReadOnlyDictionary<int, GroupCommissionShare> groupCommissions,
            IReadOnlyDictionary<int, CommissionScheme> schemesById,
            DateTime startOfPeriod,
            DateTime endOfPeriodExclusive)
        {
            _orders = orders;
            _groupCommissions = groupCommissions;
            _schemesById = schemesById;
            _startOfPeriod = startOfPeriod;
            _endOfPeriodExclusive = endOfPeriodExclusive;
        }

        public bool HasGroupShare(int employeeId) => _groupCommissions.ContainsKey(employeeId);

        public EmployeeCommissionResult CalculateForEmployee(Employee emp)
            => CommissionCalculator.CalculateForEmployee(
                emp, _orders, _groupCommissions, _schemesById, _startOfPeriod, _endOfPeriodExclusive);
    }

    public static async Task<PeriodContext> LoadPeriodContextAsync(
        AppDbContext db,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        var orders = await FetchPeriodOrdersAsync(db, startOfPeriod, endOfPeriodExclusive);
        var groups = await db.CommissionGroups
            .AsNoTracking()
            .Include(g => g.Members)
            .Include(g => g.Tiers)
            .ToListAsync();
        var schemesById = await db.CommissionSchemes
            .AsNoTracking()
            .Include(s => s.Tiers)
            .ToDictionaryAsync(s => s.Id);

        var groupCommissions = BuildGroupCommissionMap(
            groups, orders, schemesById, startOfPeriod, endOfPeriodExclusive);

        return new PeriodContext(orders, groupCommissions, schemesById, startOfPeriod, endOfPeriodExclusive);
    }

    public readonly record struct TierRule(decimal MinAmount, decimal MaxAmount, decimal Rate);

    public sealed record GroupCommissionShare(
        decimal EarnedCommission,
        decimal RelevantSales,
        decimal AppliedRate,
        string GroupName,
        CommissionType Type,
        CommissionBasis Basis,
        bool IsStoreBasis,
        int ActiveMembersCount,
        int OrdersCount);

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
            .Include(o => o.Items)
            .Where(o => o.Status != OrderStatus.Cancelled &&
                !o.OrderNumber.EndsWith("-RTN") &&
                (
                    (o.CreatedAt >= startOfPeriod && o.CreatedAt < endOfPeriodExclusive)
                    ||
                    ((o.Source == OrderSource.Website || o.BranchId == 5) &&
                     (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned) &&
                     (o.ActualDeliveryDate ?? o.CreatedAt) >= startOfPeriod &&
                     (o.ActualDeliveryDate ?? o.CreatedAt) < endOfPeriodExclusive)
                )
            )
            .ToListAsync();
    }

    public static List<Order> FilterEmployeeOrdersForServiceWindow(
        IEnumerable<Order> orders,
        Employee emp,
        DateTime periodStart,
        DateTime periodEndExclusive,
        bool isStoreComm)
    {
        var pStart = periodStart.Date;
        var pEnd = periodEndExclusive.AddDays(-1).Date;
        if (!IsEmployeeEligibleForPayrollPeriod(emp, pStart, pEnd))
            return new List<Order>();

        var effStart = emp.HireDate != default && emp.HireDate.Date > pStart ? emp.HireDate.Date : pStart;
        var effEnd = emp.Status != EmployeeStatus.Active && emp.TerminationDate.HasValue && emp.TerminationDate.Value.Date < pEnd
            ? emp.TerminationDate.Value.Date
            : pEnd;
        var effEndExclusive = effEnd.AddDays(1);
        if (effStart >= effEndExclusive)
            return new List<Order>();

        if (isStoreComm)
        {
            return FilterStoreOrdersForWindow(orders, effStart, effEndExclusive);
        }

        return orders.Where(o =>
            !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
            (o.SalesPersonId == emp.AppUserId || o.SalesPersonId == emp.Id.ToString()) &&
            o.CreatedAt >= effStart && o.CreatedAt < effEndExclusive
        ).ToList();
    }

    public static List<Order> FilterStoreOrdersForWindow(IEnumerable<Order> orders, DateTime startInclusive, DateTime endExclusive)
    {
        return orders.Where(o =>
            (o.Source == OrderSource.Website || o.BranchId == 5) &&
            !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
            (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned) &&
            ((o.ActualDeliveryDate ?? o.CreatedAt) >= startInclusive && (o.ActualDeliveryDate ?? o.CreatedAt) < endExclusive)
        ).ToList();
    }

    public static decimal CalculateStoreNetSales(IEnumerable<Order> orders)
    {
        return orders
            .Where(o => (o.Source == OrderSource.Website || o.BranchId == 5) &&
                        !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                        (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned))
            .Sum(o =>
            {
                decimal netProductsPaid = Math.Max(0m, o.TotalAmount - o.DeliveryFee);
                decimal rawReturned = o.Items.Sum(i => i.Quantity > 0 ? (i.TotalPrice / i.Quantity) * i.ReturnedQuantity : 0m);
                if (rawReturned <= 0m) return netProductsPaid;

                // Scale partial item returns by effective order-level discount ratio so coupon discounts aren't double-counted.
                decimal itemsSum = o.Items.Sum(i => i.TotalPrice);
                decimal effectiveReturned = (itemsSum > 0m && netProductsPaid < itemsSum)
                    ? rawReturned * (netProductsPaid / itemsSum)
                    : rawReturned;
                return Math.Max(0m, netProductsPaid - effectiveReturned);
            });
    }

    public static int CalculateStoreDeliveredItemsCount(IEnumerable<Order> orders)
    {
        return orders
            .Where(o => (o.Source == OrderSource.Website || o.BranchId == 5) &&
                        !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                        (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned))
            .Sum(o => o.Items.Sum(i => Math.Max(0, i.Quantity - i.ReturnedQuantity)));
    }

    public static decimal CalculateNonStoreSales(IReadOnlyList<Order> filteredOrders, CommissionBasis basis)
    {
        decimal total = 0m;
        foreach (var o in filteredOrders)
        {
            if (o.Status == OrderStatus.Cancelled || o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
                continue;

            decimal baseAmount = basis == CommissionBasis.NetSales ? o.TotalAmount : o.SubTotal;
            if (o.Status == OrderStatus.Returned)
                continue;

            decimal rawReturned = o.Items.Sum(i => i.Quantity > 0 ? (i.TotalPrice / i.Quantity) * i.ReturnedQuantity : 0m);
            if (rawReturned <= 0m)
            {
                total += Math.Max(0m, baseAmount);
                continue;
            }

            decimal itemsSum = o.Items.Sum(i => i.TotalPrice);
            decimal effectiveReturned = (itemsSum > 0m && baseAmount < itemsSum)
                ? rawReturned * (baseAmount / itemsSum)
                : rawReturned;
            total += Math.Max(0m, baseAmount - effectiveReturned);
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
        bool isStoreComm)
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
                ? CalculateStoreDeliveredItemsCount(relevantOrders)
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

            List<Order> groupOrders;
            if (isStoreGrpComm)
            {
                groupOrders = FilterStoreOrdersForWindow(orders, startOfPeriod, endOfPeriodExclusive);
            }
            else
            {
                var memberUserIds = g.Members.Select(m => m.AppUserId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet();
                var memberIds = g.Members.Select(m => m.Id.ToString()).ToHashSet();
                groupOrders = orders.Where(o =>
                    !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                    o.CreatedAt >= startOfPeriod && o.CreatedAt < endOfPeriodExclusive &&
                    ((o.SalesPersonId != null && memberUserIds.Contains(o.SalesPersonId)) ||
                     (o.SalesPersonId != null && memberIds.Contains(o.SalesPersonId)))
                ).ToList();
            }

            decimal relevantSales = isStoreGrpComm
                ? CalculateStoreNetSales(groupOrders)
                : CalculateNonStoreSales(groupOrders, basis);

            var (earnedGroupCommission, appliedRate, _) = EvaluateCommission(
                groupOrders, relevantSales, type, defaultRate, targetAmount, tiers, isStoreGrpComm);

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
                OrdersCount: groupOrders.Count);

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
        DateTime endOfPeriodExclusive)
    {
        if (groupCommissions.TryGetValue(emp.Id, out var gShare))
        {
            string groupNote = gShare.EarnedCommission > 0
                ? $"عمولة مجموعة ({gShare.GroupName}): {gShare.EarnedCommission:N2} ج.م (صافي المبيعات: {gShare.RelevantSales:N2} ج.م | {gShare.OrdersCount} طلب | ÷ {gShare.ActiveMembersCount})"
                : string.Empty;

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
        var empOrders = FilterEmployeeOrdersForServiceWindow(orders, emp, startOfPeriod, endOfPeriodExclusive, isStoreComm);

        decimal relevantSales = isStoreComm
            ? CalculateStoreNetSales(empOrders)
            : CalculateNonStoreSales(empOrders, basis);

        var (earnedRaw, appliedRate, itemsCount) = EvaluateCommission(
            empOrders, relevantSales, type, defaultRate, targetAmount, tiers, isStoreComm);

        decimal earnedCommission = Math.Round(earnedRaw, 2);
        decimal roundedSales = Math.Round(relevantSales, 2);

        string? auditNote = null;
        if (earnedCommission > 0 || (isStoreComm && roundedSales > 0))
        {
            string basisTitle = isStoreComm ? "صافي مبيعات المتجر" : (basis == CommissionBasis.GrossSales ? "إجمالي المبيعات" : "صافي المبيعات");
            auditNote = type == CommissionType.FixedAmountPerItem
                ? $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م ({itemsCount} قطعة × {appliedRate:0.##} ج.م | مبيعات: {roundedSales:N2} ج.م | {empOrders.Count} طلب)"
                : $"عمولة ({basisTitle}): {earnedCommission:N2} ج.م (مبيعات: {roundedSales:N2} ج.م × {appliedRate:0.##}% | {empOrders.Count} طلب)";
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
            OrdersCount: empOrders.Count,
            AuditNote: auditNote);
    }
}
