using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Utils;
using System.Text;
using System.Text.Json;

namespace Sportive.API.Services;

public class CustomerService : ICustomerService
{
    private readonly AppDbContext _db;
    private readonly EncryptionHelper _encryptionHelper;
    private readonly IMemoryCache _cache;

    public CustomerService(AppDbContext db, EncryptionHelper encryptionHelper, IMemoryCache cache)
    {
        _db = db;
        _encryptionHelper = encryptionHelper;
        _cache = cache;
    }

    public async Task<PaginatedResult<CustomerDetailDto>> GetCustomersAsync(
        int page, int pageSize, string? search = null, 
        decimal? minSpent = null, int? minOrders = null, 
        DateTime? joinStartDate = null, DateTime? joinEndDate = null,
        int? categoryId = null, bool? hasDebt = null,
        string? orderBy = null, bool isDescending = true,
        string? source = null,
        bool? hasLedgerActivity = null,
        bool? isActive = null,
        int? inactiveDays = null,
        bool? hasCredit = null)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        if (pageSize != 9999)
        {
            pageSize = AppConstants.ClampPrecacheSize(pageSize);
        }
        else
        {
            pageSize = 100000;
        }

        var query = _db.Customers
            .AsNoTracking()
            .Include(c => c.MainAccount)
            .Include(c => c.Category)
            .Include(c => c.AppUser)
            .Include(c => c.Supplier)
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId))
            .AsQueryable();

        // 1. Basic Filters
        if (!string.IsNullOrEmpty(source))
        {
            if (source.Equals("Website", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(c => c.AppUserId != null || c.Orders.Any(o => o.Source == OrderSource.Website));
            }
            else if (source.Equals("POS", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(c => c.AppUserId == null && !c.Orders.Any(o => o.Source == OrderSource.Website));
            }
        }

        if (categoryId.HasValue)
            query = query.Where(c => c.CategoryId == categoryId.Value);

        if (hasLedgerActivity.HasValue && hasLedgerActivity.Value)
        {
            query = query.Where(c => 
                (c.MainAccount != null && c.MainAccount.OpeningBalance != 0) ||
                _db.JournalLines.Any(l => l.CustomerId == c.Id)
            );
        }

        if (minSpent.HasValue) 
            query = query.Where(c => c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) >= minSpent.Value);
        
        if (minOrders.HasValue)
            query = query.Where(c => c.Orders.Count >= minOrders.Value);

        if (joinStartDate.HasValue)
            query = query.Where(c => c.CreatedAt >= joinStartDate.Value);

        if (joinEndDate.HasValue)
            query = query.Where(c => c.CreatedAt <= joinEndDate.Value);

        if (isActive.HasValue)
            query = query.Where(c => c.IsActive == isActive.Value);

        if (inactiveDays.HasValue && inactiveDays.Value > 0)
        {
            var cutoff = TimeHelper.GetEgyptTime().AddDays(-inactiveDays.Value);
            query = query.Where(c =>
                !c.Orders.Any(o => o.Status != OrderStatus.Cancelled && o.CreatedAt >= cutoff)
                && (c.Orders.Any(o => o.Status != OrderStatus.Cancelled) || c.CreatedAt <= cutoff));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = PhoneNumberHelper.NormalizeDigits(search).ToLowerInvariant();
            var tenantCountry = await PhoneNumberHelper.ResolveTenantCountryAsync(_db);
            var hashes = PhoneNumberHelper.ComputeLookupHashes(_encryptionHelper, search, tenantCountry);
            var searchHash = _encryptionHelper.ComputeSearchHash(s);
            var partialPhoneMatchIds = await PhoneNumberHelper.FindMatchingCustomerIdsByPartialPhoneAsync(
                _db.Customers.AsNoTracking(), _encryptionHelper, search, tenantCountry);

            query = query.Where(c =>
                c.FullName.ToLower().Contains(s) ||
                c.EmailHash == searchHash ||
                (c.PhoneHash != null && hashes.Contains(c.PhoneHash)) ||
                (c.SecondaryPhone != null && c.SecondaryPhone.Contains(s)) ||
                partialPhoneMatchIds.Contains(c.Id));
        }

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
        var custAccIds = accountSets.CustomerAccountIds.ToList();
        var cashAccIds = accountSets.CashAndWalletAccountIds.ToList();

        // 2. Map to a rich projection for filtering and sorting
        // We include Balance calculation directly in SQL projection
        var projectedQuery = query.Select(c => new
        {
            c.Id, c.FullName, c.Email, c.Phone, c.SecondaryPhone, c.AppUserId,
            c.MainAccountId, c.CategoryId, 
            CategoryNameAr = c.Category != null ? c.Category.NameAr : null,
            CategoryNameEn = c.Category != null ? c.Category.NameEn : null,
            c.FixedDiscount, c.CreatedAt, c.Tags,
            c.SupplierId,
            SupplierName = c.Supplier != null ? c.Supplier.Name : null,
            c.LoyaltyPointsBalance, c.LifetimePointsEarned, c.CurrentTier,
            OpeningBalance = (c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0,
            OrderCount = c.Orders.Count,
            OrderTotal = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) ?? 0,
            HasWebsiteOrders = c.Orders.Any(o => o.Source == OrderSource.Website),
            // Calculate Net Balance in SQL - ONLY on Customer receivable accounts (matches 1107 Detailed Statement)
            JournalNet = _db.JournalLines
                .Where(l => l.CustomerId == c.Id
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null)
                .Where(l => custAccIds.Contains(l.AccountId) || (c.MainAccountId.HasValue && !cashAccIds.Contains(c.MainAccountId.Value) && l.AccountId == c.MainAccountId.Value))
                .Sum(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0
        }).Select(x => new {
            x.Id, x.FullName, x.Email, x.Phone, x.SecondaryPhone, x.AppUserId,
            x.MainAccountId, x.CategoryId, x.CategoryNameAr, x.CategoryNameEn,
            x.FixedDiscount, x.CreatedAt, x.Tags, x.OrderCount, x.OrderTotal,
            x.SupplierId, x.SupplierName,
            x.HasWebsiteOrders,
            x.LoyaltyPointsBalance, x.LifetimePointsEarned, x.CurrentTier,
            Balance = x.OpeningBalance + x.JournalNet
        });

        // 3. Conditional Debt / Credit Filter
        if (hasDebt.HasValue && hasDebt.Value)
            projectedQuery = projectedQuery.Where(x => x.Balance > 0);
        if (hasCredit.HasValue && hasCredit.Value)
            projectedQuery = projectedQuery.Where(x => x.Balance < 0);

        // 4. Dynamic Sorting
        projectedQuery = orderBy?.ToLower() switch
        {
            "balance"    => isDescending ? projectedQuery.OrderByDescending(x => x.Balance) : projectedQuery.OrderBy(x => x.Balance),
            "spent"      => isDescending ? projectedQuery.OrderByDescending(x => x.OrderTotal) : projectedQuery.OrderBy(x => x.OrderTotal),
            "orders"     => isDescending ? projectedQuery.OrderByDescending(x => x.OrderCount) : projectedQuery.OrderBy(x => x.OrderCount),
            "name"       => isDescending ? projectedQuery.OrderByDescending(x => x.FullName) : projectedQuery.OrderBy(x => x.FullName),
            _            => isDescending ? projectedQuery.OrderByDescending(x => x.CreatedAt) : projectedQuery.OrderBy(x => x.CreatedAt)
        };

        var total = await projectedQuery.CountAsync();

        var rawCustomers = await projectedQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // 5. Hydrate DTOs
        // We only load addresses for reasonable page sizes to prevent massive packet bloat
        var pageIds = rawCustomers.Select(c => c.Id).ToList();
        var addressMap = pageSize <= 100 
            ? await _db.Addresses.Where(a => pageIds.Contains(a.CustomerId)).ToListAsync()
            : new List<Address>();

        var items = rawCustomers.Select(c => new CustomerDetailDto(
            Id: c.Id, 
            FullName: c.FullName, 
            Email: c.Email, 
            Phone: c.Phone,
            TotalOrders: c.OrderCount, 
            TotalSpent: (decimal)c.OrderTotal, 
            CreatedAt: c.CreatedAt,
            Addresses: addressMap.Where(a => a.CustomerId == c.Id).Select(a => new AddressDto(
                    a.Id, a.TitleAr, a.TitleEn, a.Street, a.City,
                    a.District, a.BuildingNo, a.Floor, a.ApartmentNo, a.IsDefault, a.Latitude, a.Longitude
                )).ToList(), 
            AppUserId: c.AppUserId,
            Balance: c.Balance,
            MainAccountId: c.MainAccountId, 
            CategoryId: c.CategoryId, 
            CategoryName: c.CategoryNameAr,
            FixedDiscount: c.FixedDiscount,
            Tags: string.IsNullOrEmpty(c.Tags) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(c.Tags)!,
            SupplierId: c.SupplierId,
            SupplierName: c.SupplierName,
            IsAlsoSupplier: c.SupplierId.HasValue,
            LoyaltyPoints: c.LoyaltyPointsBalance,
            LifetimePoints: c.LifetimePointsEarned,
            LoyaltyTier: (int)c.CurrentTier,
            LoyaltyTierName: c.CurrentTier.ToString(),
            Source: (c.AppUserId != null || c.HasWebsiteOrders) ? "Website" : "POS",
            SecondaryPhone: c.SecondaryPhone
        )).ToList();

        return new PaginatedResult<CustomerDetailDto>(
            items, total, page, pageSize,
            (int)Math.Ceiling((double)total / pageSize));
    }

    public async Task<List<CustomerLookupDto>> GetCustomerLookupAsync(string? search = null, bool? hasLedgerActivity = null)
    {
        var cacheKey = string.IsNullOrWhiteSpace(search)
            ? $"CustomerLookup_{_db.Database.GetDbConnection().Database}_{hasLedgerActivity}"
            : null;
        if (cacheKey != null && _cache.TryGetValue(cacheKey, out List<CustomerLookupDto>? cached) && cached != null)
        {
            return cached;
        }

        await _db.Database.OpenConnectionAsync();
        try
        {
        var staffRoleIds = await _db.Roles
            .AsNoTracking()
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .AsNoTracking()
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var query = _db.Customers
            .AsNoTracking()
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId))
            .AsQueryable();

        if (hasLedgerActivity.HasValue && hasLedgerActivity.Value)
        {
            query = query.Where(c => 
                (c.MainAccount != null && c.MainAccount.OpeningBalance != 0) ||
                _db.JournalLines.Any(l => l.CustomerId == c.Id)
            );
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = PhoneNumberHelper.NormalizeDigits(search).ToLowerInvariant();
            var tenantCountry = await PhoneNumberHelper.ResolveTenantCountryAsync(_db);
            var hashes = PhoneNumberHelper.ComputeLookupHashes(_encryptionHelper, search, tenantCountry);
            var searchHash = _encryptionHelper.ComputeSearchHash(s);
            var partialPhoneMatchIds = await PhoneNumberHelper.FindMatchingCustomerIdsByPartialPhoneAsync(
                _db.Customers.AsNoTracking(), _encryptionHelper, search, tenantCountry);

            query = query.Where(c =>
                c.FullName.ToLower().Contains(s) ||
                c.EmailHash == searchHash ||
                (c.PhoneHash != null && hashes.Contains(c.PhoneHash)) ||
                (c.SecondaryPhone != null && c.SecondaryPhone.Contains(s)) ||
                partialPhoneMatchIds.Contains(c.Id));
        }

        var raw = await query
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new
            {
                c.Id,
                c.FullName,
                c.PhoneEncrypted,
                c.SecondaryPhone,
                c.MainAccountId,
                c.SupplierId,
                SupplierName = c.Supplier != null ? c.Supplier.Name : null
            })
            .ToListAsync();

        var result = raw.Select(c => new CustomerLookupDto(
            c.Id,
            c.FullName,
            c.PhoneEncrypted != null ? _encryptionHelper.Decrypt(c.PhoneEncrypted) : null,
            c.MainAccountId,
            c.SupplierId,
            c.SupplierName,
            c.SecondaryPhone
        )).ToList();

        if (cacheKey != null)
        {
            _cache.Set(cacheKey, result, TimeSpan.FromSeconds(60));
        }

        return result;
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    public async Task<List<CustomerRfmDto>> GetRfmDataAsync(
        int? branchId = null,
        int? categoryId = null,
        OrderSource? source = null,
        DateTime? fromDate = null,
        DateTime? toDate = null)
    {
        var tenantKey = _db.Database.GetDbConnection().Database ?? "";
        var cacheKey = $"RfmData_{tenantKey}_{branchId}_{categoryId}_{source}_{fromDate?.Ticks}_{toDate?.Ticks}";
        if (_cache.TryGetValue(cacheKey, out List<CustomerRfmDto>? cachedRfm) && cachedRfm != null)
        {
            return cachedRfm;
        }

        await _db.Database.OpenConnectionAsync();
        try
        {
        var staffRoleIds = await _db.Roles
            .AsNoTracking()
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .AsNoTracking()
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var custQuery = _db.Customers
            .AsNoTracking()
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId));

        if (categoryId.HasValue)
        {
            custQuery = custQuery.Where(c => c.CategoryId == categoryId.Value);
        }

        if (branchId.HasValue)
        {
            custQuery = custQuery.Where(c => c.Orders.Any(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.BranchId == branchId.Value));
        }

        if (source.HasValue)
        {
            custQuery = custQuery.Where(c => c.Orders.Any(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Source == source.Value));
        }

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
        var custAccSet = accountSets.CustomerAccountIds.ToHashSet();
        var cashAccSet = accountSets.CashAndWalletAccountIds.ToHashSet();

        // 1. Lightweight customer base query (zero correlated Order / JournalLine subqueries)
        var customers = await custQuery
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new
            {
                c.Id,
                c.FullName,
                c.PhoneEncrypted,
                c.SecondaryPhone,
                c.CreatedAt,
                c.CategoryId,
                CategoryName = c.Category != null ? c.Category.NameAr : null,
                c.LoyaltyPointsBalance,
                c.MainAccountId,
                OpeningBalance = (c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0
            })
            .ToListAsync();

        // 2. Single lightweight flat Order projection sorted DESC to derive count, total, last date, last amount
        var ordersQ = _db.Orders
            .AsNoTracking()
            .Where(o => o.CustomerId > 0
                     && o.Status != OrderStatus.Cancelled
                     && o.Status != OrderStatus.Returned);

        if (branchId.HasValue) ordersQ = ordersQ.Where(o => o.BranchId == branchId.Value);
        if (source.HasValue) ordersQ = ordersQ.Where(o => o.Source == source.Value);
        if (fromDate.HasValue) ordersQ = ordersQ.Where(o => o.CreatedAt >= fromDate.Value);
        if (toDate.HasValue) ordersQ = ordersQ.Where(o => o.CreatedAt <= toDate.Value);

        var ordersList = await ordersQ
            .OrderByDescending(o => o.CreatedAt)
            .Select(o => new
            {
                o.CustomerId,
                o.CreatedAt,
                NetAmount = o.Status == OrderStatus.PartiallyReturned
                    ? Math.Max(0m, o.TotalAmount - o.Items.Sum(i => i.Quantity > 0 ? i.TotalPrice * ((decimal)i.ReturnedQuantity / i.Quantity) : 0m))
                    : o.TotalAmount
            })
            .ToListAsync();

        var orderStats = new Dictionary<int, (int Count, decimal TotalSpent, DateTime? LastDate, decimal LastAmount)>(customers.Count);
        foreach (var o in ordersList)
        {
            if (orderStats.TryGetValue(o.CustomerId, out var st))
            {
                orderStats[o.CustomerId] = (st.Count + 1, st.TotalSpent + o.NetAmount, st.LastDate, st.LastAmount);
            }
            else
            {
                orderStats[o.CustomerId] = (1, o.NetAmount, o.CreatedAt, o.NetAmount);
            }
        }

        // 3. Single SQL GroupBy on JournalLines by (CustomerId, AccountId)
        var jlAggs = await _db.JournalLines
            .AsNoTracking()
            .Where(l => l.CustomerId.HasValue
                     && l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null)
            .GroupBy(l => new { CustomerId = l.CustomerId!.Value, l.AccountId })
            .Select(g => new { g.Key.CustomerId, g.Key.AccountId, Net = g.Sum(l => l.Debit - l.Credit) })
            .ToListAsync();

        var jlLookup = jlAggs.ToLookup(x => x.CustomerId);

        var rfmResult = customers.Select(c =>
        {
            string? phone = null;
            if (!string.IsNullOrEmpty(c.PhoneEncrypted))
            {
                phone = _encryptionHelper != null ? _encryptionHelper.Decrypt(c.PhoneEncrypted) : c.PhoneEncrypted;
            }

            orderStats.TryGetValue(c.Id, out var st);

            decimal journalNet = 0m;
            foreach (var jl in jlLookup[c.Id])
            {
                if (custAccSet.Contains(jl.AccountId) || (c.MainAccountId.HasValue && !cashAccSet.Contains(c.MainAccountId.Value) && jl.AccountId == c.MainAccountId.Value))
                {
                    journalNet += jl.Net;
                }
            }

            return new CustomerRfmDto(
                c.Id,
                c.FullName,
                phone,
                st.Count,
                st.TotalSpent,
                c.CreatedAt,
                st.LastDate,
                st.LastAmount,
                c.OpeningBalance + journalNet,
                false,
                null,
                c.CategoryName,
                c.LoyaltyPointsBalance,
                c.CategoryId,
                c.SecondaryPhone
            );
        }).ToList();

        _cache.Set(cacheKey, rfmResult, TimeSpan.FromSeconds(60));
        return rfmResult;
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    public async Task<CustomerDetailDto?> GetCustomerByIdAsync(int id)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);

        var rawResult = await _db.Customers
            .Include(c => c.Addresses)
            .Include(c => c.Orders)
            .Include(c => c.MainAccount)
            .Include(c => c.AppUser)
            .Include(c => c.Supplier)
            .Where(c => c.Id == id && (c.AppUserId == null || !staffUserIds.Contains(c.AppUserId)))
            .Select(c => new
            {
                c.Id, c.FullName, c.Email, c.Phone, c.SecondaryPhone, c.AppUserId, c.CreatedAt,
                c.MainAccountId, c.CategoryId,
                CategoryNameAr = c.Category != null ? c.Category.NameAr : null,
                c.FixedDiscount, c.Tags,
                c.SupplierId,
                SupplierName = c.Supplier != null ? c.Supplier.Name : null,
                c.LoyaltyPointsBalance, c.LifetimePointsEarned, c.CurrentTier,
                OpeningBalance = (c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0,
                OrderCount = c.Orders.Count,
                OrderTotal = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => o.TotalAmount),
                Addresses = c.Addresses.Select(a => new AddressDto(
                    a.Id, a.TitleAr, a.TitleEn, a.Street, a.City,
                    a.District, a.BuildingNo, a.Floor, a.ApartmentNo, a.IsDefault, a.Latitude, a.Longitude
                )).ToList()
            })
            .FirstOrDefaultAsync();

        if (rawResult == null) return null;

        var custAccIds = PartnerLedgerHelper.GetCustomerAccountIdList(accountSets, rawResult.MainAccountId);

        var balance = rawResult.OpeningBalance + await _db.JournalLines
            .Where(l => (l.CustomerId == rawResult.Id || (l.OrderId != null && _db.Orders.Any(o => o.Id == l.OrderId && o.CustomerId == rawResult.Id))) && l.JournalEntry.Status == JournalEntryStatus.Posted && l.JournalEntry.ReversalOfId == null)
            .Where(l => custAccIds.Contains(l.AccountId))
            .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0;

        return new CustomerDetailDto(
            Id: rawResult.Id, 
            FullName: rawResult.FullName, 
            Email: rawResult.Email, 
            Phone: rawResult.Phone,
            TotalOrders: rawResult.OrderCount, 
            TotalSpent: rawResult.OrderTotal, 
            CreatedAt: rawResult.CreatedAt,
            Addresses: rawResult.Addresses, 
            AppUserId: rawResult.AppUserId,
            Balance: balance,
            MainAccountId: rawResult.MainAccountId, 
            CategoryId: rawResult.CategoryId, 
            CategoryName: rawResult.CategoryNameAr,
            FixedDiscount: rawResult.FixedDiscount,
            Tags: string.IsNullOrEmpty(rawResult.Tags) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(rawResult.Tags)!,
            SupplierId: rawResult.SupplierId,
            SupplierName: rawResult.SupplierName,
            IsAlsoSupplier: rawResult.SupplierId.HasValue,
            LoyaltyPoints: rawResult.LoyaltyPointsBalance,
            LifetimePoints: rawResult.LifetimePointsEarned,
            LoyaltyTier: (int)rawResult.CurrentTier,
            LoyaltyTierName: rawResult.CurrentTier.ToString(),
            SecondaryPhone: rawResult.SecondaryPhone
        );
    }

    public async Task<CustomerDetailDto?> GetCustomerByEmailAsync(string email)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
        var emailHash = _encryptionHelper.ComputeSearchHash(email);
        var rawResult = await _db.Customers
            .Include(c => c.Addresses)
            .Include(c => c.Orders)
            .Include(c => c.AppUser)
            .Where(c => c.EmailHash == emailHash && (c.AppUserId == null || !staffUserIds.Contains(c.AppUserId)))
            .Select(c => new
            {
                c.Id, c.FullName, c.Email, c.Phone, c.SecondaryPhone, c.AppUserId, c.CreatedAt,
                c.MainAccountId, c.CategoryId,
                CategoryNameAr = c.Category != null ? c.Category.NameAr : null,
                c.FixedDiscount, c.Tags,
                c.LoyaltyPointsBalance, c.LifetimePointsEarned, c.CurrentTier,
                OpeningBalance = (c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0,
                OrderCount = c.Orders.Count,
                OrderTotal = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => o.TotalAmount),
                Addresses = c.Addresses.Select(a => new AddressDto(
                    a.Id, a.TitleAr, a.TitleEn, a.Street, a.City,
                    a.District, a.BuildingNo, a.Floor, a.ApartmentNo, a.IsDefault, a.Latitude, a.Longitude
                )).ToList()
            })
            .FirstOrDefaultAsync();

        if (rawResult == null) return null;

        var custAccIds = PartnerLedgerHelper.GetCustomerAccountIdList(accountSets, rawResult.MainAccountId);

        var balance = rawResult.OpeningBalance + await _db.JournalLines
            .Where(l => (l.CustomerId == rawResult.Id || (l.OrderId != null && _db.Orders.Any(o => o.Id == l.OrderId && o.CustomerId == rawResult.Id))) && l.JournalEntry.Status == JournalEntryStatus.Posted && l.JournalEntry.ReversalOfId == null)
            .Where(l => custAccIds.Contains(l.AccountId))
            .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0;

        return new CustomerDetailDto(
            Id: rawResult.Id, 
            FullName: rawResult.FullName, 
            Email: rawResult.Email, 
            Phone: rawResult.Phone,
            TotalOrders: rawResult.OrderCount, 
            TotalSpent: rawResult.OrderTotal, 
            CreatedAt: rawResult.CreatedAt,
            Addresses: rawResult.Addresses, 
            AppUserId: rawResult.AppUserId,
            Balance: balance,
            MainAccountId: rawResult.MainAccountId, 
            CategoryId: rawResult.CategoryId, 
            CategoryName: rawResult.CategoryNameAr,
            FixedDiscount: rawResult.FixedDiscount,
            Tags: string.IsNullOrEmpty(rawResult.Tags) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(rawResult.Tags)!,
            LoyaltyPoints: rawResult.LoyaltyPointsBalance,
            LifetimePoints: rawResult.LifetimePointsEarned,
            LoyaltyTier: (int)rawResult.CurrentTier,
            LoyaltyTierName: rawResult.CurrentTier.ToString(),
            SecondaryPhone: rawResult.SecondaryPhone
        );
    }

    public async Task<CustomerDetailDto?> GetCustomerByUserIdAsync(string userId)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);

        var rawResult = await _db.Customers
            .Include(c => c.Addresses)
            .Include(c => c.Orders)
            .Include(c => c.AppUser)
            .Where(c => c.AppUserId == userId && (c.AppUserId == null || !staffUserIds.Contains(c.AppUserId)))
            .Select(c => new
            {
                c.Id, c.FullName, c.Email, c.Phone, c.SecondaryPhone, c.AppUserId, c.CreatedAt,
                c.MainAccountId, c.CategoryId,
                CategoryNameAr = c.Category != null ? c.Category.NameAr : null,
                c.FixedDiscount, c.Tags,
                c.LoyaltyPointsBalance, c.LifetimePointsEarned, c.CurrentTier,
                OpeningBalance = (c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0,
                OrderCount = c.Orders.Count,
                OrderTotal = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => o.TotalAmount),
                Addresses = c.Addresses.Select(a => new AddressDto(
                    a.Id, a.TitleAr, a.TitleEn, a.Street, a.City,
                    a.District, a.BuildingNo, a.Floor, a.ApartmentNo, a.IsDefault, a.Latitude, a.Longitude
                )).ToList()
            })
            .FirstOrDefaultAsync();

        if (rawResult == null) return null;

        var custAccIds = PartnerLedgerHelper.GetCustomerAccountIdList(accountSets, rawResult.MainAccountId);

        var balance = rawResult.OpeningBalance + await _db.JournalLines
            .Where(l => (l.CustomerId == rawResult.Id || (l.OrderId != null && _db.Orders.Any(o => o.Id == l.OrderId && o.CustomerId == rawResult.Id))) && l.JournalEntry.Status == JournalEntryStatus.Posted && l.JournalEntry.ReversalOfId == null)
            .Where(l => custAccIds.Contains(l.AccountId))
            .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0;

        return new CustomerDetailDto(
            Id: rawResult.Id, 
            FullName: rawResult.FullName, 
            Email: rawResult.Email, 
            Phone: rawResult.Phone,
            TotalOrders: rawResult.OrderCount, 
            TotalSpent: rawResult.OrderTotal, 
            CreatedAt: rawResult.CreatedAt,
            Addresses: rawResult.Addresses, 
            AppUserId: rawResult.AppUserId,
            Balance: balance,
            MainAccountId: rawResult.MainAccountId, 
            CategoryId: rawResult.CategoryId, 
            CategoryName: rawResult.CategoryNameAr,
            FixedDiscount: rawResult.FixedDiscount,
            Tags: string.IsNullOrEmpty(rawResult.Tags) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(rawResult.Tags)!,
            LoyaltyPoints: rawResult.LoyaltyPointsBalance,
            LifetimePoints: rawResult.LifetimePointsEarned,
            LoyaltyTier: (int)rawResult.CurrentTier,
            LoyaltyTierName: rawResult.CurrentTier.ToString(),
            SecondaryPhone: rawResult.SecondaryPhone
        );
    }

    public async Task<CustomerDetailDto> CreateCustomerAsync(CreateCustomerDto dto)
    {
        var cleanPhone = !string.IsNullOrWhiteSpace(dto.Phone) ? PhoneNumberHelper.NormalizeForStorage(dto.Phone) : null;
        if (string.IsNullOrWhiteSpace(cleanPhone)) cleanPhone = null;
        var cleanSecondaryPhone = !string.IsNullOrWhiteSpace(dto.SecondaryPhone) ? PhoneNumberHelper.NormalizeForStorage(dto.SecondaryPhone) : null;
        if (string.IsNullOrWhiteSpace(cleanSecondaryPhone)) cleanSecondaryPhone = null;
        var cleanEmail = !string.IsNullOrWhiteSpace(dto.Email) ? dto.Email.Trim().ToLowerInvariant() : null;
        var tenantCountry = await PhoneNumberHelper.ResolveTenantCountryAsync(_db);

        // 1. Validate & check duplicate phone
        if (!string.IsNullOrEmpty(cleanPhone))
        {
            var phoneValidation = PhoneNumberHelper.ValidatePhoneNumber(cleanPhone, tenantCountry);
            if (!phoneValidation.IsValid)
                throw new InvalidOperationException(phoneValidation.Message);

            var phoneHashes = PhoneNumberHelper.ComputeLookupHashes(_encryptionHelper, cleanPhone, tenantCountry, forDuplicateCheck: true);
            var phoneExists = phoneHashes.Count > 0 && await _db.Customers.AnyAsync(c => c.PhoneHash != null && phoneHashes.Contains(c.PhoneHash));
            if (phoneExists)
                throw new InvalidOperationException("رقم الهاتف هذا مسجل بالفعل لعميل آخر.");
        }

        if (!string.IsNullOrEmpty(cleanSecondaryPhone))
        {
            var secondaryValidation = PhoneNumberHelper.ValidatePhoneNumber(cleanSecondaryPhone, tenantCountry);
            if (!secondaryValidation.IsValid)
                throw new InvalidOperationException(secondaryValidation.Message);
        }

        if (!string.IsNullOrEmpty(cleanEmail))
        {
            var emailHash = _encryptionHelper.ComputeSearchHash(cleanEmail);
            var emailExists = await _db.Customers.AnyAsync(c => c.EmailHash == emailHash);
            if (emailExists)
                throw new InvalidOperationException("البريد الإلكتروني هذا مسجل بالفعل لعميل آخر.");
        }

        var generatedEmail = cleanEmail;
        if (string.IsNullOrWhiteSpace(generatedEmail) && !string.IsNullOrWhiteSpace(cleanPhone))
            generatedEmail = $"{PhoneNumberHelper.SanitizeEmailLocalPart(cleanPhone)}@sportive.com";

        // 4. Create New
        var customer = new Customer
        {
            FullName = dto.FullName,
            Email = generatedEmail ?? $"{Guid.NewGuid().ToString().Substring(0, 8)}@pos.com",
            Phone = cleanPhone,
            SecondaryPhone = cleanSecondaryPhone,
            CreatedAt = TimeHelper.GetEgyptTime(),
            IsActive = true,
            FixedDiscount = dto.FixedDiscount,
            Tags = dto.Tags != null ? JsonSerializer.Serialize(dto.Tags) : "[]"
        };

        // ── Point to main 1107 (Receivables) Control Account ──
        var parent = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1107");
        if (parent != null)
        {
            customer.MainAccountId = parent.Id;
        }

        _db.Customers.Add(customer);
        await _db.SaveChangesAsync();
        InvalidatePhoneCache();

        return (await GetCustomerByIdAsync(customer.Id))!;
    }

    public async Task<CustomerDetailDto> UpdateCustomerAsync(int id, UpdateCustomerDto dto)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id)
            ?? throw new KeyNotFoundException($"Customer {id} not found");

        var cleanPhone = !string.IsNullOrWhiteSpace(dto.Phone) ? PhoneNumberHelper.NormalizeForStorage(dto.Phone) : null;
        if (string.IsNullOrWhiteSpace(cleanPhone)) cleanPhone = null;
        var cleanEmail = !string.IsNullOrWhiteSpace(dto.Email) ? dto.Email.Trim().ToLowerInvariant() : null;
        var tenantCountry = await PhoneNumberHelper.ResolveTenantCountryAsync(_db);

        if (!string.IsNullOrEmpty(cleanPhone))
        {
            var existingNormalizedPhone = !string.IsNullOrWhiteSpace(customer.Phone)
                ? PhoneNumberHelper.NormalizeForStorage(customer.Phone)
                : null;

            if (!string.Equals(cleanPhone, existingNormalizedPhone, StringComparison.Ordinal))
            {
                var phoneValidation = PhoneNumberHelper.ValidatePhoneNumber(cleanPhone, tenantCountry);
                if (!phoneValidation.IsValid)
                    throw new InvalidOperationException(phoneValidation.Message);
            }

            var phoneHashes = PhoneNumberHelper.ComputeLookupHashes(_encryptionHelper, cleanPhone, tenantCountry, forDuplicateCheck: true);
            var phoneExists = phoneHashes.Count > 0 && await _db.Customers.AnyAsync(c => c.Id != id && c.PhoneHash != null && phoneHashes.Contains(c.PhoneHash));
            if (phoneExists)
                throw new InvalidOperationException("رقم الهاتف هذا مسجل بالفعل لعميل آخر.");
        }

        var cleanSecondaryPhone = !string.IsNullOrWhiteSpace(dto.SecondaryPhone)
            ? PhoneNumberHelper.NormalizeForStorage(dto.SecondaryPhone)
            : null;
        if (string.IsNullOrWhiteSpace(cleanSecondaryPhone)) cleanSecondaryPhone = null;

        if (!string.IsNullOrEmpty(cleanSecondaryPhone))
        {
            var existingSecondary = !string.IsNullOrWhiteSpace(customer.SecondaryPhone)
                ? PhoneNumberHelper.NormalizeForStorage(customer.SecondaryPhone)
                : null;
            if (!string.Equals(cleanSecondaryPhone, existingSecondary, StringComparison.Ordinal))
            {
                var secondaryValidation = PhoneNumberHelper.ValidatePhoneNumber(cleanSecondaryPhone, tenantCountry);
                if (!secondaryValidation.IsValid)
                    throw new InvalidOperationException(secondaryValidation.Message);
            }
        }

        if (!string.IsNullOrEmpty(cleanEmail))
        {
            var emailHash = _encryptionHelper.ComputeSearchHash(cleanEmail);
            var emailExists = await _db.Customers.AnyAsync(c => c.Id != id && c.EmailHash == emailHash);
            if (emailExists)
                throw new InvalidOperationException("البريد الإلكتروني هذا مسجل بالفعل لعميل آخر.");
        }

        customer.FullName = dto.FullName;
        customer.Email = cleanEmail ?? customer.Email;
        customer.Phone = cleanPhone;
        customer.SecondaryPhone = cleanSecondaryPhone;
        customer.IsActive = dto.IsActive;
        customer.MainAccountId = dto.MainAccountId;
        customer.FixedDiscount = dto.FixedDiscount;
        customer.Tags = dto.Tags != null ? JsonSerializer.Serialize(dto.Tags) : customer.Tags;
        customer.UpdatedAt = TimeHelper.GetEgyptTime();

        // 🔗 Sync with AppUser if exists
        if (!string.IsNullOrEmpty(customer.AppUserId))
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == customer.AppUserId);
            if (user != null)
            {
                user.IsActive = customer.IsActive;
                user.FullName = customer.FullName;
                user.PhoneNumber = customer.Phone;
                
                if (!string.IsNullOrEmpty(customer.Email))
                {
                    user.Email = customer.Email;
                    user.NormalizedEmail = customer.Email.ToUpperInvariant();
                }

                // If UserName is tied to Phone or Email, sync it too
                if (!string.IsNullOrEmpty(customer.Phone))
                {
                    user.UserName = customer.Phone;
                    user.NormalizedUserName = customer.Phone.ToUpperInvariant();
                }
                else if (!string.IsNullOrEmpty(customer.Email))
                {
                    user.UserName = customer.Email;
                    user.NormalizedUserName = customer.Email.ToUpperInvariant();
                }
            }
        }

        await _db.SaveChangesAsync();
        InvalidatePhoneCache();
        return (await GetCustomerByIdAsync(customer.Id))!;
    }



    public async Task EnsureCustomerAccountAsync(int customerId, bool isEmployee = false, int? employeeId = null)
    {
        if (isEmployee)
        {
            var emp = await _db.Employees.FindAsync(employeeId);
            if (emp == null) return;

            // 1. Get the control account for employees (from mappings, fallback to 1105)
            var empAdvAccId = await _db.AccountSystemMappings.Where(m => m.Key == MappingKeys.EmployeeAdvances.ToLower()).Select(m => m.AccountId).FirstOrDefaultAsync();
            var employeeRoot = empAdvAccId != null ? await _db.Accounts.FindAsync(empAdvAccId) : await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1105");
            
            if (employeeRoot == null) return;

            if (emp.AccountId != employeeRoot.Id)
            {
                emp.AccountId = employeeRoot.Id;
                await _db.SaveChangesAsync();
            }
        }
        else
        {
            var customer = await _db.Customers.FindAsync(customerId);
            if (customer == null || customer.MainAccountId != null) return;

            var custAccId = await _db.AccountSystemMappings.Where(m => m.Key == MappingKeys.Customer.ToLower()).Select(m => m.AccountId).FirstOrDefaultAsync();
            var parent = custAccId != null ? await _db.Accounts.FindAsync(custAccId) : await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1107");
            
            if (parent != null)
            {
                customer.MainAccountId = parent.Id;
                await _db.SaveChangesAsync();
            }
        }
    }

    public async Task SyncAllMissingAccountsAsync()
    {
        var customers = await _db.Customers.Where(c => c.MainAccountId == null).ToListAsync();
        if (!customers.Any()) return;

        var parent = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1107");
        if (parent == null) return;

        foreach (var c in customers)
        {
            c.MainAccountId = parent.Id;
        }

        await _db.SaveChangesAsync();
    }

    public async Task<AddressDto> AddAddressAsync(int customerId, CreateAddressDto dto)
    {
        // If first address → make it default
        var isFirst = !await _db.Addresses.AnyAsync(a => a.CustomerId == customerId);

        var address = new Address
        {
            CustomerId     = customerId,
            TitleAr        = string.IsNullOrWhiteSpace(dto.TitleAr) ? "عنواني" : dto.TitleAr,
            TitleEn        = string.IsNullOrWhiteSpace(dto.TitleEn) ? "My Address" : dto.TitleEn,
            Street         = dto.Street,
            City           = dto.City,
            District       = dto.District,
            BuildingNo     = dto.BuildingNo,
            Floor          = dto.Floor,
            ApartmentNo    = dto.ApartmentNo,
            AdditionalInfo = dto.AdditionalInfo,
            Latitude       = dto.Latitude,
            Longitude      = dto.Longitude,
            IsDefault      = isFirst
        };

        _db.Addresses.Add(address);
        await _db.SaveChangesAsync();

        return new AddressDto(address.Id, address.TitleAr, address.TitleEn,
            address.Street, address.City, address.District,
            address.BuildingNo, address.Floor, address.ApartmentNo, address.IsDefault, 
            address.Latitude, address.Longitude);
    }

    public async Task<AddressDto> UpdateAddressAsync(int customerId, int addressId, UpdateAddressDto dto)
    {
        var address = await _db.Addresses
            .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId)
            ?? throw new KeyNotFoundException("Address not found");

        address.TitleAr        = string.IsNullOrWhiteSpace(dto.TitleAr) ? address.TitleAr : dto.TitleAr;
        address.TitleEn        = string.IsNullOrWhiteSpace(dto.TitleEn) ? address.TitleEn : dto.TitleEn;
        address.Street         = dto.Street;
        address.City           = dto.City;
        address.District       = dto.District;
        address.BuildingNo     = dto.BuildingNo;
        address.Floor          = dto.Floor;
        address.ApartmentNo    = dto.ApartmentNo;
        address.AdditionalInfo = dto.AdditionalInfo;
        if (dto.Latitude.HasValue)  address.Latitude  = dto.Latitude;
        if (dto.Longitude.HasValue) address.Longitude = dto.Longitude;

        await _db.SaveChangesAsync();

        return new AddressDto(address.Id, address.TitleAr, address.TitleEn,
            address.Street, address.City, address.District,
            address.BuildingNo, address.Floor, address.ApartmentNo, address.IsDefault,
            address.Latitude, address.Longitude);
    }

    public async Task DeleteAddressAsync(int customerId, int addressId)
    {
        var address = await _db.Addresses
            .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId)
            ?? throw new KeyNotFoundException("Address not found");

        _db.Addresses.Remove(address);
        await _db.SaveChangesAsync();
    }

    public async Task<bool> ToggleCustomerAsync(int id)
    {
        var customer = await _db.Customers.FindAsync(id);
        if (customer == null) return false;
        
        customer.IsActive = !customer.IsActive;
        customer.UpdatedAt = TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();
        InvalidatePhoneCache();
        return true;
    }

    public async Task<bool> DeleteCustomerAsync(int id)
    {
        var customer = await _db.Customers.Include(c => c.Orders).FirstOrDefaultAsync(c => c.Id == id);
        if (customer == null) return false;

        if (customer.Orders.Any(o => o.Status != OrderStatus.Cancelled))
            throw new InvalidOperationException("لا يمكن حذف عميل لديه طلبات نشطة بقاعدة البيانات.");
        
        if (!string.IsNullOrEmpty(customer.AppUserId))
        {
            // Only delete the AppUser if they hold no staff-level roles
            var staffRoleNames = new[] { "Admin", "Manager", "Cashier", "Accountant", "Staff" };
            var staffRoleIds = await _db.Roles
                .Where(r => r.Name != null && staffRoleNames.Contains(r.Name))
                .Select(r => r.Id)
                .ToListAsync();
            var isStaff = await _db.UserRoles
                .AnyAsync(ur => ur.UserId == customer.AppUserId && staffRoleIds.Contains(ur.RoleId));
            if (!isStaff)
            {
                var appUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == customer.AppUserId);
                if (appUser != null) _db.Users.Remove(appUser);
            }
        }
        
        _db.Customers.Remove(customer);
        await _db.SaveChangesAsync();
        InvalidatePhoneCache();
        return true;
    }

    public async Task SetDefaultAddressAsync(int customerId, int addressId)
    {
        var addresses = await _db.Addresses
            .Where(a => a.CustomerId == customerId)
            .ToListAsync();

        foreach (var a in addresses)
            a.IsDefault = (a.Id == addressId);

        await _db.SaveChangesAsync();
    }

    public async Task<int> GetOrCreateCustomerIdByUserIdAsync(string userId)
    {
        var user = await _db.Users.FindAsync(userId);
        if (user == null) return 0;

        var userRoles = await _db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();

        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        bool isStaff = userRoles.Any(rid => staffRoleIds.Contains(rid));
        if (isStaff) return 0;

        var customer = await _db.Customers
            .Include(c => c.AppUser)
            .FirstOrDefaultAsync(c => c.AppUserId == userId);

        if (customer != null) 
        {
            return customer.Id;
        }

        var newCustomer = new Customer
        {
            AppUserId = user.Id,
            FullName = user.FullName,
            Email = user.Email ?? "",
            Phone = user.PhoneNumber,
            CreatedAt = TimeHelper.GetEgyptTime(),
            IsActive = true
        };

        var parent = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1107");
        if (parent != null) newCustomer.MainAccountId = parent.Id;

        _db.Customers.Add(newCustomer);
        await _db.SaveChangesAsync();

        return newCustomer.Id;
    }

    public async Task EvaluateCustomerCategoryAsync(int customerId)
    {
        var customer = await _db.Customers
            .Include(c => c.Orders)
            .FirstOrDefaultAsync(c => c.Id == customerId);
        
        if (customer == null) return;

        // 1. Calculate Total Spent (only Completed/Paid orders)
        // Note: You might want to adjust this logic depending on if you count Cancelled/Returned orders.
        var totalSpent = await _db.Orders
            .Where(o => o.CustomerId == customerId && o.Status != OrderStatus.Cancelled)
            .SumAsync(o => (decimal?)o.TotalAmount) ?? 0;

        // 2. Find the qualifying category with the highest threshold
        var bestCategory = await _db.CustomerCategories
            .Where(cat => cat.IsActive && cat.MinimumSpending <= totalSpent)
            .OrderByDescending(cat => cat.MinimumSpending)
            .FirstOrDefaultAsync();

        if (bestCategory != null && customer.CategoryId != bestCategory.Id)
        {
            customer.CategoryId = bestCategory.Id;
            customer.FixedDiscount = bestCategory.DefaultDiscount;
            await _db.SaveChangesAsync();
        }
        else if (bestCategory == null && customer.CategoryId != null)
        {
            // If they no longer qualify for any category (rare, but possible if thresholds change)
            customer.CategoryId = null;
            customer.FixedDiscount = 0;
            await _db.SaveChangesAsync();
        }
    }

    public async Task<CustomerInsightsDto> GetInsightsAsync()
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var customers = await _db.Customers
            .AsNoTracking()
            .Include(c => c.AppUser)
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId))
            .Select(c => new {
                c.Id,
                c.Tags,
                TotalSpent = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) ?? 0
            })
            .ToListAsync();

        var vipCount = customers.Count(c => c.TotalSpent > 1000 || (c.Tags != null && c.Tags.Contains("VIP")));
        var regularCount = customers.Count(c => c.TotalSpent > 0 && c.TotalSpent <= 1000 && (c.Tags == null || !c.Tags.Contains("VIP")));
        var lostCount = customers.Count(c => c.TotalSpent == 0);

        // Growth Trend (Last 6 months)
        var sixMonthsAgo = TimeHelper.GetEgyptTime().AddMonths(-5);
        var growthTrendRaw = await _db.Customers
            .AsNoTracking()
            .Where(c => c.CreatedAt >= new DateTime(sixMonthsAgo.Year, sixMonthsAgo.Month, 1))
            .GroupBy(c => new { c.CreatedAt.Year, c.CreatedAt.Month })
            .Select(g => new { 
                Year = g.Key.Year, 
                Month = g.Key.Month, 
                Count = g.Count() 
            })
            .ToListAsync();

        var trend = new List<GrowthTrendDto>();
        for (int i = 0; i < 6; i++)
        {
            var date = sixMonthsAgo.AddMonths(i);
            var monthData = growthTrendRaw.FirstOrDefault(g => g.Year == date.Year && g.Month == date.Month);
            trend.Add(new GrowthTrendDto(date.ToString("MMM"), monthData?.Count ?? 0));
        }

        return new CustomerInsightsDto(vipCount, regularCount, lostCount, trend);
    }

    public async Task<List<int>> GetCustomerIdsByPhoneAsync(string phoneQuery)
    {
        if (string.IsNullOrWhiteSpace(phoneQuery)) return new List<int>();

        var digits = NormalizePhoneDigits(phoneQuery);
        if (digits.Length < 3) return new List<int>();

        var dbName = _db.Database.GetDbConnection().Database ?? "default";
        var cacheKey = $"CUSTOMER_PHONE_INDEX_{dbName}";

        if (!_cache.TryGetValue(cacheKey, out List<CachedCustomerPhone>? phoneIndex) || phoneIndex == null)
        {
            var raw = await _db.Customers
                .AsNoTracking()
                .Where(c => (c.PhoneEncrypted != null && c.PhoneEncrypted != "") || (c.SecondaryPhone != null && c.SecondaryPhone != ""))
                .Select(c => new { c.Id, c.PhoneEncrypted, c.SecondaryPhone })
                .ToListAsync();

            phoneIndex = new List<CachedCustomerPhone>(raw.Count);
            foreach (var c in raw)
            {
                if (!string.IsNullOrEmpty(c.PhoneEncrypted))
                {
                    var decrypted = _encryptionHelper.Decrypt(c.PhoneEncrypted);
                    if (!string.IsNullOrEmpty(decrypted))
                    {
                        var clean = NormalizePhoneDigits(decrypted);
                        if (!string.IsNullOrEmpty(clean))
                        {
                            phoneIndex.Add(new CachedCustomerPhone(c.Id, clean));
                        }
                    }
                }
                if (!string.IsNullOrEmpty(c.SecondaryPhone))
                {
                    var cleanSec = NormalizePhoneDigits(c.SecondaryPhone);
                    if (!string.IsNullOrEmpty(cleanSec))
                    {
                        phoneIndex.Add(new CachedCustomerPhone(c.Id, cleanSec));
                    }
                }
            }

            var cacheOptions = new MemoryCacheEntryOptions
            {
                SlidingExpiration = TimeSpan.FromMinutes(30),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2)
            };
            _cache.Set(cacheKey, phoneIndex, cacheOptions);
        }

        var searchDigitsNoZero = digits.TrimStart('0');

        var matchedIds = phoneIndex
            .Where(p => p.CleanPhone.Contains(digits) || 
                       (searchDigitsNoZero.Length >= 3 && p.CleanPhone.Contains(searchDigitsNoZero)))
            .Select(p => p.CustomerId)
            .Distinct()
            .Take(200)
            .ToList();

        return matchedIds;
    }

    public async Task<List<int>> SearchCustomerIdsAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<int>();

        var s = query.Trim();
        var results = new HashSet<int>();

        // 1. Phone index lookup (partial/full/formatted)
        var phoneIds = await GetCustomerIdsByPhoneAsync(s);
        foreach (var id in phoneIds) results.Add(id);

        // 2. Name and exact hash lookup in database
        var hash = _encryptionHelper.ComputeSearchHash(s);
        var cleanPhone = s.Replace(" ", "").Replace("-", "");
        var hashClean = _encryptionHelper.ComputeSearchHash(cleanPhone);

        var matchingCusts = await _db.Customers
            .AsNoTracking()
            .Where(c => c.FullName.Contains(s) ||
                        c.EmailHash == hash ||
                        c.PhoneHash == hash ||
                        c.PhoneHash == hashClean)
            .Select(c => c.Id)
            .Take(100)
            .ToListAsync();

        foreach (var id in matchingCusts) results.Add(id);

        return results.Take(200).ToList();
    }

    private void InvalidatePhoneCache()
    {
        try
        {
            var dbName = _db.Database.GetDbConnection().Database ?? "default";
            _cache.Remove($"CUSTOMER_PHONE_INDEX_{dbName}");
        }
        catch { }
    }

    private static string NormalizePhoneDigits(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch >= '0' && ch <= '9')
            {
                sb.Append(ch);
            }
            else if (ch >= '٠' && ch <= '٩')
            {
                sb.Append((char)('0' + (ch - '٠')));
            }
        }
        var result = sb.ToString();
        if (result.StartsWith("201") && result.Length >= 12)
        {
            result = "0" + result.Substring(2);
        }
        else if (result.StartsWith("201") && result.Length >= 7)
        {
            result = "0" + result.Substring(2);
        }
        return result;
    }

    public record CachedCustomerPhone(int CustomerId, string CleanPhone);

    public async Task<CustomerTabCountsDto> GetTabCountsAsync(string? source = null)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var query = _db.Customers
            .AsNoTracking()
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId))
            .AsQueryable();

        if (!string.IsNullOrEmpty(source) && !source.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (source.Equals("Website", StringComparison.OrdinalIgnoreCase))
                query = query.Where(c => c.AppUserId != null || c.Orders.Any(o => o.Source == OrderSource.Website));
            else if (source.Equals("POS", StringComparison.OrdinalIgnoreCase))
                query = query.Where(c => c.AppUserId == null && !c.Orders.Any(o => o.Source == OrderSource.Website));
        }

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
        var custAccIds = accountSets.CustomerAccountIds.ToList();
        var cashAccIds = accountSets.CashAndWalletAccountIds.ToList();

        var projected = query.Select(c => new
        {
            Balance = ((c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0)
                + (_db.JournalLines
                    .Where(l => l.CustomerId == c.Id
                             && l.JournalEntry.Status == JournalEntryStatus.Posted
                             && l.JournalEntry.ReversalOfId == null)
                    .Where(l => custAccIds.Contains(l.AccountId) || (c.MainAccountId.HasValue && !cashAccIds.Contains(c.MainAccountId.Value) && l.AccountId == c.MainAccountId.Value))
                    .Sum(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0),
            OrderTotal = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) ?? 0
        });

        var agg = await projected
            .GroupBy(_ => 1)
            .Select(g => new
            {
                All = g.Count(),
                Debtors = g.Count(x => x.Balance > 0),
                Creditors = g.Count(x => x.Balance < 0),
                Vip = g.Count(x => x.OrderTotal >= 5000m)
            })
            .FirstOrDefaultAsync();

        return agg == null
            ? new CustomerTabCountsDto(0, 0, 0, 0)
            : new CustomerTabCountsDto(agg.All, agg.Debtors, agg.Creditors, agg.Vip);
    }

    public async Task<int> BulkUpdateCategoryAsync(List<int> customerIds, int categoryId)
    {
        if (customerIds == null || customerIds.Count == 0)
            return 0;

        var categoryExists = await _db.CustomerCategories.AnyAsync(c => c.Id == categoryId);
        if (!categoryExists)
            throw new KeyNotFoundException($"Customer category {categoryId} not found");

        var distinctIds = customerIds.Distinct().ToList();
        var now = TimeHelper.GetEgyptTime();

        return await _db.Customers
            .Where(c => distinctIds.Contains(c.Id))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.CategoryId, categoryId)
                .SetProperty(c => c.UpdatedAt, now));
    }
}
