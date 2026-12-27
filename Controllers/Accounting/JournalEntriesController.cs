using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Interfaces;
using Sportive.API.Services;
using Sportive.API.DTOs;
using Sportive.API.Utils;
using Sportive.API.Extensions;

namespace Sportive.API.Controllers;

[ApiController, Route("api/[controller]")]
[RequirePermission(ModuleKeys.AccountingMain + "," + ModuleKeys.Pos + "," + ModuleKeys.PurchasesMain + "," + ModuleKeys.ReturnsFull)]
public class JournalEntriesController : ControllerBase
{
    private readonly IAccountingService _accounting;
    private readonly AppDbContext _db;
    private readonly IPdfService _pdf;
    private readonly ITranslator _t;
    private readonly SequenceService _seq;
    private readonly AccountingCoreService _core;
    private readonly IAuditService _audit;
    private readonly ICustomerService _customerService;
    public JournalEntriesController(IAccountingService accounting, AppDbContext db, IPdfService pdf, ITranslator t, SequenceService seq, AccountingCoreService core, IAuditService audit, ICustomerService customerService)
    {
        _accounting = accounting;
        _db = db;
        _pdf = pdf;
        _t = t;
        _seq = seq;
        _core = core;
        _audit = audit;
        _customerService = customerService;
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> GetPdf(int id)
    {
        var entry = await _db.JournalEntries
            .Include(x => x.Lines).ThenInclude(l => l.Account)
            .Include(x => x.Lines).ThenInclude(l => l.Supplier)
            .Include(x => x.Lines).ThenInclude(l => l.Customer)
            .Include(x => x.Lines).ThenInclude(l => l.Employee)
            .FirstOrDefaultAsync(x => x.Id == id);
            
        if (entry == null) return NotFound();

        var pdfBytes = await _pdf.GenerateJournalEntryPdfAsync(entry);
        return File(pdfBytes, "application/pdf", $"JV-{entry.EntryNumber}.pdf");
    }


    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int page = 1, 
        [FromQuery] int pageSize = 20, 
        [FromQuery] string? search = null, 
        [FromQuery] DateTime? fromDate = null, 
        [FromQuery] DateTime? toDate = null, 
        [FromQuery] bool includeLines = false,
        [FromQuery] OrderSource? source = null,
        [FromQuery] JournalEntryStatus? status = null,
        [FromQuery] string? entryNumber = null,
        [FromQuery] string? description = null,
        [FromQuery] string? types = null,
        [FromQuery] string? excludeTypes = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string sortDir = "desc",
        [FromQuery] int? branchId = null,
        [FromQuery] string? mode = null)
    {
        var q = _db.JournalEntries.AsNoTracking();
        if (includeLines) q = q.Include(e => e.Lines).ThenInclude(l => l.Account);

        if (!string.IsNullOrEmpty(search))
        {
            var trimmedSearch = search.Trim();
            var cleanSearch = trimmedSearch.TrimStart('#').Trim();
            var isNumeric = int.TryParse(cleanSearch, out var searchId);
            var isDecimal = decimal.TryParse(cleanSearch, out var searchAmt);
            var matchingCustIds = await _customerService.SearchCustomerIdsAsync(trimmedSearch);

            var matchingOrderIds = _db.Orders
                .Where(o => o.OrderNumber.Contains(cleanSearch) || o.OrderNumber.Contains(trimmedSearch))
                .Select(o => o.Id);

            q = q.Where(r => r.EntryNumber.Contains(trimmedSearch) 
                           || r.EntryNumber.Contains(cleanSearch)
                           || (r.Description != null && (r.Description.Contains(trimmedSearch) || r.Description.Contains(cleanSearch))) 
                           || (r.Reference != null && (r.Reference.Contains(trimmedSearch) || r.Reference.Contains(cleanSearch)))
                           || (r.OrderId.HasValue && matchingOrderIds.Contains(r.OrderId.Value))
                           || (r.Order != null && (r.Order.OrderNumber.Contains(cleanSearch) || r.Order.OrderNumber.Contains(trimmedSearch)))
                           || (matchingCustIds.Count > 0 && r.Lines.Any(l => l.CustomerId.HasValue && matchingCustIds.Contains(l.CustomerId.Value)))
                           || (r.PurchaseInvoice != null && r.PurchaseInvoice.Supplier != null && (r.PurchaseInvoice.Supplier.Name.Contains(trimmedSearch) || (r.PurchaseInvoice.Supplier.Phone != null && r.PurchaseInvoice.Supplier.Phone.Contains(trimmedSearch))))
                           || r.Lines.Any(l => (l.Description != null && (l.Description.Contains(trimmedSearch) || l.Description.Contains(cleanSearch)))
                                            || (l.OrderId.HasValue && matchingOrderIds.Contains(l.OrderId.Value))
                                            || (l.Customer != null && l.Customer.FullName.Contains(trimmedSearch))
                                            || (l.Supplier != null && (l.Supplier.Name.Contains(trimmedSearch) || (l.Supplier.Phone != null && l.Supplier.Phone.Contains(trimmedSearch))))
                                            || (l.Employee != null && l.Employee.Name.Contains(trimmedSearch))
                                            || (l.Account != null && (l.Account.NameAr.Contains(trimmedSearch) || l.Account.Code.Contains(trimmedSearch))))
                           || (isNumeric && r.Id == searchId)
                           || (isDecimal && r.Lines.Any(l => l.Debit == searchAmt || l.Credit == searchAmt)));
        }
        
        if (fromDate.HasValue) q = q.Where(e => e.EntryDate >= fromDate.Value.Date.AddHours(TimeHelper.GetBusinessDayEndHour()));
        if (toDate.HasValue) q = q.Where(e => e.EntryDate <= toDate.Value.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1));
        if (source.HasValue) q = q.Where(e => e.CostCenter == source.Value);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedBranchId = User.GetBranchId();
            if (isolatedBranchId.HasValue)
            {
                q = q.Where(e => e.Lines.Any(l => l.BranchId == isolatedBranchId.Value));
            }
        }
        else if (branchId.HasValue) 
        {
            var targetBranchName = await _db.Branches.Where(b => b.Id == branchId.Value).Select(b => b.Name).FirstOrDefaultAsync();
            bool isWebBranch = targetBranchName != null && (targetBranchName.Contains("موقع") || targetBranchName.ToLower().Contains("web") || targetBranchName.Contains("الكتروني"));

            q = q.Where(e => e.Lines.Any(l => l.BranchId == branchId.Value) 
                         || (isWebBranch && e.CostCenter == OrderSource.Website)
                         || (e.Order != null && e.Order.BranchId == branchId.Value));
        }

        if (status.HasValue) q = q.Where(e => e.Status == status.Value);
        if (!string.IsNullOrEmpty(types))
        {
            var typeList = types.Split(',').Where(x => int.TryParse(x, out _)).Select(int.Parse).Cast<JournalEntryType>().ToList();
            if (typeList.Any()) q = q.Where(e => typeList.Contains(e.Type));
        }
        if (!string.IsNullOrEmpty(excludeTypes))
        {
            var excludeList = excludeTypes.Split(',').Where(x => int.TryParse(x, out _)).Select(int.Parse).Cast<JournalEntryType>().ToList();
            if (excludeList.Any()) q = q.Where(e => !excludeList.Contains(e.Type));
        }

        if (!string.IsNullOrEmpty(mode))
        {
            var normalizedMode = mode.Trim().ToLowerInvariant();
            if (normalizedMode == "sales" || normalizedMode == "sale")
            {
                q = q.Where(e => e.Type == JournalEntryType.SalesInvoice || e.Type == JournalEntryType.SalesReturn);
            }
            else if (normalizedMode == "purchases" || normalizedMode == "purchase")
            {
                q = q.Where(e => e.Type == JournalEntryType.PurchaseInvoice 
                              || e.Type == JournalEntryType.PurchaseReturn 
                              || e.PurchaseInvoiceId.HasValue
                              || e.Lines.Any(l => l.SupplierId != null 
                                               || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))));
            }
            else if (normalizedMode == "manual")
            {
                q = q.Where(e => 
                    e.Type != JournalEntryType.SalesInvoice &&
                    e.Type != JournalEntryType.SalesReturn &&
                    e.Type != JournalEntryType.PurchaseInvoice &&
                    e.Type != JournalEntryType.PurchaseReturn &&
                    !e.PurchaseInvoiceId.HasValue &&
                    !e.Lines.Any(l => l.SupplierId != null || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))) &&
                    (
                        (e.Type == JournalEntryType.Manual
                         && !e.OrderId.HasValue
                         && (e.Reference == null || (
                             !e.Reference.StartsWith("SHIFT-CLOSE-") &&
                             !e.Reference.StartsWith("DELV-CUST-") &&
                             !e.Reference.Contains("-WH-RTN-") &&
                             !e.Reference.StartsWith("SETTLE-") &&
                             !e.Reference.StartsWith("SETT-") &&
                             !e.Reference.StartsWith("ADJ-") &&
                             !e.Reference.StartsWith("AUDIT-") &&
                             !e.Reference.StartsWith("POS-") &&
                             !e.Reference.StartsWith("SPT-") &&
                             !e.Reference.StartsWith("REV-")
                         )))
                        ||
                        (e.Type == JournalEntryType.PaymentVoucher && e.CostCenter == OrderSource.POS)
                    )
                );
            }
            else if (normalizedMode == "auto")
            {
                q = q.Where(e => 
                    e.Type != JournalEntryType.SalesInvoice &&
                    e.Type != JournalEntryType.SalesReturn &&
                    e.Type != JournalEntryType.PurchaseInvoice &&
                    e.Type != JournalEntryType.PurchaseReturn &&
                    !e.PurchaseInvoiceId.HasValue &&
                    !e.Lines.Any(l => l.SupplierId != null || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))) &&
                    !(
                        (e.Type == JournalEntryType.Manual
                         && !e.OrderId.HasValue
                         && (e.Reference == null || (
                             !e.Reference.StartsWith("SHIFT-CLOSE-") &&
                             !e.Reference.StartsWith("DELV-CUST-") &&
                             !e.Reference.Contains("-WH-RTN-") &&
                             !e.Reference.StartsWith("SETTLE-") &&
                             !e.Reference.StartsWith("SETT-") &&
                             !e.Reference.StartsWith("ADJ-") &&
                             !e.Reference.StartsWith("AUDIT-") &&
                             !e.Reference.StartsWith("POS-") &&
                             !e.Reference.StartsWith("SPT-") &&
                             !e.Reference.StartsWith("REV-")
                         )))
                        ||
                        (e.Type == JournalEntryType.PaymentVoucher && e.CostCenter == OrderSource.POS)
                    )
                );
            }
        }
        if (!string.IsNullOrEmpty(entryNumber)) q = q.Where(e => e.EntryNumber.Contains(entryNumber));
        if (!string.IsNullOrEmpty(description)) q = q.Where(e => (e.Description != null && e.Description.Contains(description)) || (e.Reference != null && e.Reference.Contains(description)));

        var total = await q.CountAsync();
        List<object> entries;

        var desc = sortDir.Equals("desc", StringComparison.OrdinalIgnoreCase);
        IOrderedQueryable<JournalEntry> ordered;

        if (sortBy?.ToLower() == "createdat")
        {
            ordered = desc ? q.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                           : q.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id);
        }
        else if (sortBy?.ToLower() == "date")
        {
            ordered = desc ? q.OrderByDescending(e => e.EntryDate).ThenByDescending(e => e.Id)
                           : q.OrderBy(e => e.EntryDate).ThenBy(e => e.Id);
        }
        else
        {
            ordered = desc ? q.OrderByDescending(e => e.EntryDate).ThenByDescending(e => e.Id)
                           : q.OrderBy(e => e.EntryDate).ThenBy(e => e.Id);
        }

        if (includeLines)
        {
            var rawEntries = await ordered
                .Skip((page-1)*pageSize).Take(pageSize)
                .Select(e => new {
                    e.Id,
                    e.EntryNumber,
                    e.EntryDate,
                    e.Description,
                    e.Reference,
                    e.CreatedAt,
                    e.Status,
                    e.Type,
                    e.CostCenter,
                    BranchId = e.Lines.Select(l => l.BranchId).FirstOrDefault(),
                    LineCount = e.Lines.Count,
                    TotalAmount = e.Lines.Where(l => l.Debit > 0).Sum(l => (decimal?)l.Debit) ?? 0,
                    InvoiceSupplierName = e.PurchaseInvoice != null && e.PurchaseInvoice.Supplier != null ? e.PurchaseInvoice.Supplier.Name : null,
                    OrderCustomerName = e.Order != null && e.Order.Customer != null ? e.Order.Customer.FullName : null,
                    OrderSalesPersonId = e.Order != null ? e.Order.SalesPersonId : null,
                    Lines = e.Lines.Select(l => new {
                        l.AccountId,
                        AccountCode = l.Account != null ? l.Account.Code : null,
                        l.Credit,
                        l.Debit,
                        AccountName = l.Account != null ? l.Account.NameAr : null,
                        l.CustomerId,
                        l.SupplierId,
                        l.EmployeeId,
                        EntityName = l.Supplier != null ? l.Supplier.Name : (l.Customer != null ? l.Customer.FullName : (l.Employee != null ? l.Employee.Name : null)),
                        l.CostCenter,
                        l.BranchId
                    }).ToList()
                })
                .ToListAsync();

            var partnerLookup = await LoadEntryPartnerNamesAsync(
                rawEntries.ToDictionary(x => x.Id, x => (x.InvoiceSupplierName, x.OrderCustomerName, x.OrderSalesPersonId)));

            entries = rawEntries.Select(e => BuildEntryListItem(
                e.Id, e.EntryNumber, e.EntryDate, e.Description, e.Reference, e.CreatedAt,
                e.Status, e.Type, e.CostCenter, e.BranchId, e.LineCount, e.TotalAmount,
                partnerLookup.GetValueOrDefault(e.Id),
                e.Lines.Select(l => new {
                    l.AccountId,
                    l.AccountCode,
                    l.Credit,
                    l.Debit,
                    l.AccountName,
                    l.CustomerId,
                    l.SupplierId,
                    l.EmployeeId,
                    l.EntityName,
                    CostCenter = (int?)l.CostCenter,
                    l.BranchId
                }).ToList()
            )).ToList();
        }
        else
        {
            var rawEntries = await ordered
                .Skip((page-1)*pageSize).Take(pageSize)
                .Select(e => new {
                    e.Id,
                    e.EntryNumber,
                    e.EntryDate,
                    e.Description,
                    e.Reference,
                    e.CreatedAt,
                    e.Status,
                    e.Type,
                    e.CostCenter,
                    BranchId = e.Lines.Select(l => l.BranchId).FirstOrDefault(),
                    LineCount = e.Lines.Count,
                    TotalAmount = e.Lines.Where(l => l.Debit > 0).Sum(l => (decimal?)l.Debit) ?? 0,
                    InvoiceSupplierName = e.PurchaseInvoice != null && e.PurchaseInvoice.Supplier != null ? e.PurchaseInvoice.Supplier.Name : null,
                    OrderCustomerName = e.Order != null && e.Order.Customer != null ? e.Order.Customer.FullName : null,
                    OrderSalesPersonId = e.Order != null ? e.Order.SalesPersonId : null
                })
                .ToListAsync();

            var partnerLookup = await LoadEntryPartnerNamesAsync(
                rawEntries.ToDictionary(x => x.Id, x => (x.InvoiceSupplierName, x.OrderCustomerName, x.OrderSalesPersonId)));

            entries = rawEntries.Select(e => BuildEntryListItem(
                e.Id, e.EntryNumber, e.EntryDate, e.Description, e.Reference, e.CreatedAt,
                e.Status, e.Type, e.CostCenter, e.BranchId, e.LineCount, e.TotalAmount,
                partnerLookup.GetValueOrDefault(e.Id),
                null
            )).ToList();
        }

        return Ok(new { items = entries, total, page, pageSize, totalPages = (int)Math.Ceiling(total/(double)pageSize) });
    }

    private sealed record EntryPartnerSummary(string? SupplierName, string? CustomerName, string? EmployeeName);
    private sealed record LinePartnerRow(int JournalEntryId, string? SupplierName, string? CustomerName, string? EmployeeName);

    private object BuildEntryListItem(
        int id,
        string entryNumber,
        DateTime entryDate,
        string? description,
        string? reference,
        DateTime createdAt,
        JournalEntryStatus status,
        JournalEntryType type,
        OrderSource? costCenter,
        int? branchId,
        int lineCount,
        decimal totalAmount,
        EntryPartnerSummary? partners,
        object? lines)
    {
        return new
        {
            Id = id,
            EntryNumber = entryNumber,
            EntryDate = entryDate,
            Description = description,
            Reference = reference,
            CreatedAt = createdAt,
            Status = status.ToString(),
            Type = type.ToString(),
            CostCenter = (int?)costCenter,
            BranchId = branchId,
            CostCenterLabel = costCenter == OrderSource.Website
                ? _t.Get("Accounting.CostCenter.Website")
                : (costCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
            LineCount = lineCount,
            TotalAmount = totalAmount,
            SupplierName = partners?.SupplierName,
            CustomerName = partners?.CustomerName,
            EmployeeName = partners?.EmployeeName,
            Lines = lines
        };
    }

    private async Task<Dictionary<int, EntryPartnerSummary>> LoadEntryPartnerNamesAsync(
        IReadOnlyDictionary<int, (string? InvoiceSupplierName, string? OrderCustomerName, string? OrderSalesPersonId)> fallbacks)
    {
        if (fallbacks.Count == 0)
            return new Dictionary<int, EntryPartnerSummary>();

        var entryIds = fallbacks.Keys.ToList();
        var linePartners = await _db.JournalLines
            .AsNoTracking()
            .Where(l => entryIds.Contains(l.JournalEntryId)
                     && (l.SupplierId != null || l.CustomerId != null || l.EmployeeId != null || l.PurchaseInvoiceId != null))
            .Select(l => new LinePartnerRow(
                l.JournalEntryId,
                l.Supplier != null
                    ? l.Supplier.Name
                    : (l.PurchaseInvoice != null && l.PurchaseInvoice.Supplier != null ? l.PurchaseInvoice.Supplier.Name : null),
                l.Customer != null ? l.Customer.FullName : null,
                l.Employee != null ? l.Employee.Name : null
            ))
            .ToListAsync();

        var grouped = linePartners
            .GroupBy(x => x.JournalEntryId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var salesPersonIds = fallbacks.Values
            .Where(x => !string.IsNullOrWhiteSpace(x.OrderSalesPersonId))
            .Select(x => x.OrderSalesPersonId!.Trim())
            .Distinct()
            .ToList();

        var empNameBySalesPersonKey = new Dictionary<string, string>();
        if (salesPersonIds.Count > 0)
        {
            var numericEmpIds = salesPersonIds
                .Select(s => int.TryParse(s, out var id) ? (int?)id : null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var appUserIds = salesPersonIds
                .Where(s => !int.TryParse(s, out _))
                .Distinct()
                .ToList();

            var matchedEmployees = await _db.Employees
                .AsNoTracking()
                .Where(e => numericEmpIds.Contains(e.Id) || (e.AppUserId != null && appUserIds.Contains(e.AppUserId)))
                .Select(e => new { e.Id, e.Name, e.AppUserId })
                .ToListAsync();

            foreach (var emp in matchedEmployees)
            {
                if (!string.IsNullOrWhiteSpace(emp.Name))
                {
                    empNameBySalesPersonKey[emp.Id.ToString()] = emp.Name;
                    if (!string.IsNullOrEmpty(emp.AppUserId))
                        empNameBySalesPersonKey[emp.AppUserId] = emp.Name;
                }
            }

            var unresolvedAppUserIds = appUserIds.Where(id => !empNameBySalesPersonKey.ContainsKey(id)).ToList();
            if (unresolvedAppUserIds.Count > 0)
            {
                var users = await _db.Users
                    .AsNoTracking()
                    .Where(u => unresolvedAppUserIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.Email, u.FullName, u.UserName })
                    .ToListAsync();

                var emails = users.Where(u => !string.IsNullOrEmpty(u.Email)).Select(u => u.Email!).Distinct().ToList();
                var empsByEmail = emails.Count > 0
                    ? await _db.Employees.AsNoTracking()
                        .Where(e => e.Email != null && emails.Contains(e.Email))
                        .Select(e => new { e.Name, e.Email })
                        .ToListAsync()
                    : new();

                foreach (var u in users)
                {
                    var emp = !string.IsNullOrEmpty(u.Email)
                        ? empsByEmail.FirstOrDefault(e => string.Equals(e.Email, u.Email, StringComparison.OrdinalIgnoreCase))
                        : null;
                    if (emp != null && !string.IsNullOrWhiteSpace(emp.Name))
                        empNameBySalesPersonKey[u.Id] = emp.Name;
                    else if (!string.IsNullOrWhiteSpace(u.FullName ?? u.UserName))
                        empNameBySalesPersonKey[u.Id] = (u.FullName ?? u.UserName)!;
                }
            }
        }

        var result = new Dictionary<int, EntryPartnerSummary>(entryIds.Count);
        foreach (var id in entryIds)
        {
            grouped.TryGetValue(id, out var rows);
            fallbacks.TryGetValue(id, out var fb);

            var suppliers = (rows ?? Enumerable.Empty<LinePartnerRow>())
                .Select(r => r.SupplierName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .Distinct()
                .ToList();
            if (suppliers.Count == 0 && !string.IsNullOrWhiteSpace(fb.InvoiceSupplierName))
                suppliers.Add(fb.InvoiceSupplierName);

            var customers = (rows ?? Enumerable.Empty<LinePartnerRow>())
                .Select(r => r.CustomerName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .Distinct()
                .ToList();
            if (customers.Count == 0 && !string.IsNullOrWhiteSpace(fb.OrderCustomerName))
                customers.Add(fb.OrderCustomerName);

            var employees = (rows ?? Enumerable.Empty<LinePartnerRow>())
                .Select(r => r.EmployeeName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .Distinct()
                .ToList();
            if (employees.Count == 0 && !string.IsNullOrWhiteSpace(fb.OrderSalesPersonId) &&
                empNameBySalesPersonKey.TryGetValue(fb.OrderSalesPersonId.Trim(), out var spEmpName))
            {
                employees.Add(spEmpName);
            }

            result[id] = new EntryPartnerSummary(
                suppliers.Count > 0 ? string.Join(" ، ", suppliers) : null,
                customers.Count > 0 ? string.Join(" ، ", customers) : null,
                employees.Count > 0 ? string.Join(" ، ", employees) : null
            );
        }

        return result;
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        var e = await _db.JournalEntries
            .Include(x => x.Lines).ThenInclude(l => l.Account)
            .Include(x => x.Lines).ThenInclude(l => l.Supplier)
            .Include(x => x.Lines).ThenInclude(l => l.Customer)
            .Include(x => x.Lines).ThenInclude(l => l.Employee)
            .FirstOrDefaultAsync(x => x.Id == id);
            
        if (e == null) return NotFound();

        return Ok(new JournalEntryDto(
            e.Id, e.EntryNumber, e.EntryDate, e.Type.ToString(), e.Status.ToString(),
            e.Reference, e.Description, e.TotalDebit, e.TotalCredit, e.IsBalanced, e.CreatedAt,
            e.Lines.Select(l => new JournalLineDto(
                l.Id, l.AccountId, l.Account?.Code ?? "", l.Account?.NameAr ?? "",
                l.Debit, l.Credit, l.Description, l.CustomerId, l.SupplierId, l.EmployeeId,
                l.Supplier?.Name ?? l.Customer?.FullName ?? l.Employee?.Name ?? null,
                (int?)l.CostCenter,
                l.CostCenter == OrderSource.Website ? _t.Get("Accounting.CostCenter.Website") : (l.CostCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
                l.BranchId
            )).ToList(),
            e.AttachmentUrl, e.AttachmentPublicId, null, null, (int?)e.CostCenter,
            e.CostCenter == OrderSource.Website ? _t.Get("Accounting.CostCenter.Website") : (e.CostCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
            e.Lines.FirstOrDefault()?.BranchId
        ));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateJournalEntryDto dto)
    {
        try {
            var advancesAccountIds = await _db.Accounts
                .Where(a => a.Code == "1105" || (a.Code != null && a.Code.StartsWith("1105")))
                .Select(a => a.Id)
                .ToListAsync();

            if (advancesAccountIds.Any())
            {
                foreach (var line in dto.Lines)
                {
                    if (advancesAccountIds.Contains(line.AccountId) && line.Debit > 0 && !line.EmployeeId.HasValue)
                    {
                        return BadRequest("يجب اختيار الموظف عند استخدام حساب سلف الموظفين (1105)");
                    }
                }
            }

            var entry = await _accounting.PostManualEntryAsync(dto, User);
            try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollForVoucherAsync(entry.Id)); } catch { /* non-critical: don't fail the request if Hangfire is unavailable */ }
            try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

            // Log Audit
            var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var userName = User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
            try { await _audit.LogChangeAsync<object>("CreateJournalEntry", "JournalEntry", entry.Id.ToString(), null, BuildAuditSnapshot(entry), userId, userName); } catch { /* non-critical */ }

            return CreatedAtAction(nameof(GetById), new { id = entry.Id }, new { id = entry.Id, message = "تم إنشاء القيد بنجاح." });
        } catch (InvalidOperationException ex) {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateJournalEntryDto dto)
    {
        try {
            var advancesAccountIds = await _db.Accounts
                .Where(a => a.Code == "1105" || (a.Code != null && a.Code.StartsWith("1105")))
                .Select(a => a.Id)
                .ToListAsync();

            if (advancesAccountIds.Any())
            {
                foreach (var line in dto.Lines)
                {
                    if (advancesAccountIds.Contains(line.AccountId) && line.Debit > 0 && !line.EmployeeId.HasValue)
                    {
                        return BadRequest("يجب اختيار الموظف عند استخدام حساب سلف الموظفين (1105)");
                    }
                }
            }

            var oldEntry = await _db.JournalEntries.AsNoTracking().Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == id);
            var entry = await _accounting.UpdateManualEntryAsync(id, dto, User);
            try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollForVoucherAsync(entry.Id)); } catch { /* non-critical */ }
            try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

            // Log Audit
            var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var userName = User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
            try { await _audit.LogChangeAsync<object>("UpdateJournalEntry", "JournalEntry", entry.Id.ToString(), BuildAuditSnapshot(oldEntry), BuildAuditSnapshot(entry), userId, userName); } catch { /* non-critical */ }
            try
            {
                var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
                if (notifySvc != null)
                {
                    var actor = string.IsNullOrWhiteSpace(userName) ? "موظف" : userName;
                    var oldTotal = oldEntry?.Lines?.Sum(l => l.Debit) ?? 0m;
                    var newTotal = entry.Lines?.Sum(l => l.Debit) ?? 0m;
                    var oldCount = oldEntry?.Lines?.Count ?? 0;
                    var newCount = entry.Lines?.Count ?? 0;
                    var detailAr = oldTotal != newTotal
                        ? $"الإجمالي: {oldTotal:N2} ← {newTotal:N2} ج.م | السطور: {oldCount} ← {newCount}"
                        : $"الإجمالي: {newTotal:N2} ج.م | السطور: {oldCount} ← {newCount}";
                    var detailEn = oldTotal != newTotal
                        ? $"Total: {oldTotal:N2} -> {newTotal:N2} | Lines: {oldCount} -> {newCount}"
                        : $"Total: {newTotal:N2} | Lines: {oldCount} -> {newCount}";
                    await notifySvc.SendAsync(
                        null,
                        $"تعديل قيد محاسبي #{entry.EntryNumber}",
                        $"Journal Entry Edited #{entry.EntryNumber}",
                        $"قام {actor} بتعديل القيد #{entry.EntryNumber} ({detailAr}).",
                        $"{actor} edited journal entry #{entry.EntryNumber} ({detailEn}).",
                        type: "Edit",
                        link: $"/admin/accounting?tab=journal&entryId={entry.Id}",
                        excludeUserId: userId
                    );
                }
            }
            catch { /* non-critical */ }

            return Ok(new { id = entry.Id, message = "تم تحديث القيد بنجاح." });
        } catch (InvalidOperationException ex) {
            return BadRequest(new { message = ex.Message });
        } catch (KeyNotFoundException) {
            return NotFound();
        }
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id, [FromQuery] string reason = "Manual Deletion")
    {
        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == id);
        if (entry == null) return NotFound();

        bool isAdmin = User.IsInRole("SuperAdmin") || User.IsInRole("Admin");

        if (entry.Status == JournalEntryStatus.Reversed && !isAdmin)
        {
            return BadRequest(new { message = "لا يمكن حذف قيد تم عكسه بالفعل حفاظاً على سلامة الدورة المحاسبية." });
        }

        var isReversalParent = await _db.JournalEntries.AnyAsync(e => e.ReversalOfId == id);
        if (isReversalParent && !isAdmin)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه تم عكسه بالفعل ويوجد قيد عكسي مرتبط به." });
        }

        var isLinkedToPaymentVoucher = await _db.PaymentVouchers.AnyAsync(v => v.JournalEntryId == id);
        if (isLinkedToPaymentVoucher)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بسند صرف. يرجى حذف سند الصرف نفسه أولاً." });
        }

        var isLinkedToReceiptVoucher = await _db.ReceiptVouchers.AnyAsync(v => v.JournalEntryId == id);
        if (isLinkedToReceiptVoucher)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بسند قبض. يرجى حذف سند القبض نفسه أولاً." });
        }

        var isLinkedToEmployeeAdvance = await _db.EmployeeAdvances.AnyAsync(a => a.JournalEntryId == id);
        if (isLinkedToEmployeeAdvance)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بسلفة موظف. يرجى حذف السلفة أولاً." });
        }

        var isLinkedToDepreciation = await _db.AssetDepreciations.AnyAsync(d => d.JournalEntryId == id);
        if (isLinkedToDepreciation)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بإهلاك أصل ثابت. يرجى حذف الإهلاك أولاً." });
        }

        var isLinkedToDisposal = await _db.AssetDisposals.AnyAsync(d => d.JournalEntryId == id);
        if (isLinkedToDisposal)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط باستبعاد أصل ثابت. يرجى حذف عملية الاستبعاد أولاً." });
        }

        var isLinkedToInventoryAudit = await _db.InventoryAudits.AnyAsync(a => a.JournalEntryId == id);
        if (isLinkedToInventoryAudit)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بجلسة جرد مخزني." });
        }

        var isLinkedToPayrollRun = await _db.PayrollRuns.AnyAsync(r => r.JournalEntryId == id);
        if (isLinkedToPayrollRun)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا القيد لأنه مرتبط بمسير رواتب." });
        }

        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var userName = User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;

        if (entry.Status == JournalEntryStatus.Posted && !isAdmin)
        {
            var oldEntry = await _db.JournalEntries.AsNoTracking().Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == id);
        
            try {
                await _accounting.ReverseEntryAsync(id, reason);
                var reversedEntry = await _db.JournalEntries.AsNoTracking().Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == id);

                // Log Audit Reversal
                await _audit.LogChangeAsync<object>("ReverseJournalEntry", "JournalEntry", id.ToString(), BuildAuditSnapshot(oldEntry), BuildAuditSnapshot(reversedEntry), userId, userName);
                var revTotal = oldEntry?.Lines?.Sum(l => l.Debit) ?? 0m;
                await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"عكس قيد محاسبي #{oldEntry?.EntryNumber ?? id.ToString()}", $"Journal Entry Reversed #{oldEntry?.EntryNumber ?? id.ToString()}", $"عكس القيد المحاسبي #{oldEntry?.EntryNumber ?? id.ToString()} (الإجمالي: {revTotal:N2} ج.م)", $"reversed journal entry #{oldEntry?.EntryNumber ?? id.ToString()} (Total: {revTotal:N2})", null, "/admin/accounting?tab=journal");

                return Ok(new { message = _t.Get("Accounting.ReverseSuccessMessage") });
            } catch (Exception ex) {
                return BadRequest(new { message = ex.Message });
            }
        }

        if (isAdmin)
        {
            var childReversals = await _db.JournalEntries
                .Include(j => j.Lines)
                .Where(j => j.ReversalOfId == id)
                .ToListAsync();
            if (childReversals.Any())
            {
                foreach (var child in childReversals)
                {
                    _db.JournalLines.RemoveRange(child.Lines);
                }
                _db.JournalEntries.RemoveRange(childReversals);
            }

            if (entry.ReversalOfId.HasValue)
            {
                var parent = await _db.JournalEntries.FindAsync(entry.ReversalOfId.Value);
                if (parent != null && parent.Status == JournalEntryStatus.Reversed)
                {
                    parent.Status = JournalEntryStatus.Posted;
                    parent.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }
        }

        // Extract runs to sync before the entry is deleted
        var textToSearch = $"{entry.Reference} {entry.Description} {string.Join(" ", entry.Lines.Select(l => l.Description))}".ToLower();
        var payrollRuns = await _db.PayrollRuns.Where(r => r.Status != PayrollStatus.Draft).ToListAsync();
        var runsToSync = payrollRuns.Where(r => textToSearch.Contains(r.PayrollNumber.ToLower())).ToList();

        // If deleting a shipping settlement entry, revert order settlement status so orders need settlement again
        if (!string.IsNullOrEmpty(entry.Reference) && entry.Reference.StartsWith("SETTLE-"))
        {
            var matchRef = entry.Reference;
            var parts = matchRef.Split('-');
            var timestampPart = parts.Length >= 4 ? parts[3] : "";

            var settledOrders = await _db.Orders
                .Where(o => (o.IsSettledWithCourier && 
                             (o.CourierSettlementReference == matchRef || 
                              (!string.IsNullOrEmpty(timestampPart) && o.CourierSettlementReference != null && o.CourierSettlementReference.Contains(timestampPart)))) ||
                            (o.IsReturnSettledWithCourier &&
                             (o.ReturnCourierSettlementReference == matchRef ||
                              (!string.IsNullOrEmpty(timestampPart) && o.ReturnCourierSettlementReference != null && o.ReturnCourierSettlementReference.Contains(timestampPart)))))
                .ToListAsync();

            foreach (var o in settledOrders)
            {
                bool matchesDelivery = o.CourierSettlementReference == matchRef ||
                    (!string.IsNullOrEmpty(timestampPart) && o.CourierSettlementReference != null && o.CourierSettlementReference.Contains(timestampPart));
                bool matchesReturn = o.ReturnCourierSettlementReference == matchRef ||
                    (!string.IsNullOrEmpty(timestampPart) && o.ReturnCourierSettlementReference != null && o.ReturnCourierSettlementReference.Contains(timestampPart));

                if (matchesDelivery)
                {
                    o.IsSettledWithCourier = false;
                    o.CourierSettlementDate = null;
                    o.CourierSettlementReference = null;
                }
                if (matchesReturn)
                {
                    o.IsReturnSettledWithCourier = false;
                    o.ReturnCourierSettlementDate = null;
                    o.ReturnCourierSettlementReference = null;
                }
            }
        }

        // Log Audit Deletion
        await _audit.LogChangeAsync<object>("DeleteJournalEntry", "JournalEntry", id.ToString(), BuildAuditSnapshot(entry), null, userId, userName);
        var delTotal = entry.Lines?.Sum(l => l.Debit) ?? 0m;
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"حذف قيد محاسبي #{entry.EntryNumber}", $"Journal Entry Deleted #{entry.EntryNumber}", $"حذف القيد المحاسبي #{entry.EntryNumber} (الإجمالي: {delTotal:N2} ج.م)", $"deleted journal entry #{entry.EntryNumber} (Total: {delTotal:N2})", null, "/admin/accounting?tab=journal");

        _db.JournalLines.RemoveRange(entry.Lines);
        _db.JournalEntries.Remove(entry);
        await _db.SaveChangesAsync();
        try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

        foreach (var run in runsToSync)
        {
            try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollRunPaymentsAsync(run.Id)); } catch { /* non-critical */ }
        }

        return NoContent();
    }

    private static object? BuildAuditSnapshot(JournalEntry? entry)
    {
        if (entry == null) return null;
        return new
        {
            entry.Id,
            entry.EntryNumber,
            entry.EntryDate,
            entry.Description,
            entry.Reference,
            entry.Status,
            entry.CostCenter,
            entry.Type,
            entry.AttachmentUrl,
            entry.OrderId,
            entry.PurchaseInvoiceId,
            Lines = entry.Lines?.Select(l => new
            {
                l.Id,
                l.AccountId,
                AccountName = l.Account?.NameAr,
                l.BranchId,
                l.CostCenter,
                l.Debit,
                l.Credit,
                l.Description,
                l.CustomerId,
                l.SupplierId,
                l.EmployeeId
            }).ToList()
        };
    }
}
