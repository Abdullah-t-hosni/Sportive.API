using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.DTOs;
using Microsoft.AspNetCore.Authorization;
using Sportive.API.Interfaces;

namespace Sportive.API.Controllers.Shipping
{
    [ApiController]
    [Route("api/shipping-companies")]
    [Authorize] // Adjust authorization as per project rules
    public class ShippingCompaniesController : ControllerBase
    {
        private readonly AppDbContext _db;

        public ShippingCompaniesController(AppDbContext db)
        {
            _db = db;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var companies = await _db.ShippingCompanies
                .AsNoTracking()
                .Include(c => c.Account)
                .OrderBy(c => c.NameAr)
                .ToListAsync();

            if (!companies.Any(c => c.AccountId == null || c.Account == null))
            {
                return Ok(companies);
            }

            // Auto-heal/link accounts only when legacy companies are missing account association
            var trackedCompanies = await _db.ShippingCompanies
                .Include(c => c.Account)
                .OrderBy(c => c.NameAr)
                .ToListAsync();

            var parentAccount = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1108");
            if (parentAccount != null && trackedCompanies.Any(c => c.AccountId == null || c.Account == null))
            {
                int nextSeq = 1;
                foreach (var c in trackedCompanies.Where(c => c.AccountId == null || c.Account == null))
                {
                    string candidateCode = $"{parentAccount.Code}{nextSeq:D2}";
                    while (await _db.Accounts.AnyAsync(a => a.Code == candidateCode))
                    {
                        nextSeq++;
                        candidateCode = $"{parentAccount.Code}{nextSeq:D2}";
                    }

                    var newAccount = new Account
                    {
                        NameAr = c.NameAr,
                        NameEn = c.NameEn,
                        ParentId = parentAccount.Id,
                        Code = candidateCode,
                        Type = AccountType.Asset,
                        Nature = AccountNature.Debit,
                        CanReceivePayment = true,
                        Level = parentAccount.Level + 1,
                        IsActive = true
                    };
                    _db.Accounts.Add(newAccount);
                    c.Account = newAccount;
                    nextSeq++;
                }
                await _db.SaveChangesAsync();
            }

            return Ok(trackedCompanies);
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(int id)
        {
            var company = await _db.ShippingCompanies
                .Include(c => c.Account)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (company == null) return NotFound();
            return Ok(company);
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] ShippingCompanyDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.NameAr))
                return BadRequest(new { message = "الاسم باللغة العربية مطلوب" });

            var trimmedAr = dto.NameAr.Trim();
            var trimmedEn = string.IsNullOrWhiteSpace(dto.NameEn) ? null : dto.NameEn.Trim();
            var trimmedKey = string.IsNullOrWhiteSpace(dto.ApiKey) ? null : dto.ApiKey.Trim();

            var duplicateName = await _db.ShippingCompanies.AnyAsync(c =>
                c.NameAr.ToLower() == trimmedAr.ToLower() ||
                (trimmedEn != null && c.NameEn != null && c.NameEn.ToLower() == trimmedEn.ToLower()));
            if (duplicateName)
                return BadRequest(new { message = "يوجد شركة شحن مسجلة بنفس الاسم بالفعل. يرجى اختيار اسم مميز (مثل: بوسطة - حساب 2)." });

            if (trimmedKey != null)
            {
                var duplicateKey = await _db.ShippingCompanies.AnyAsync(c => c.ApiKey != null && c.ApiKey == trimmedKey);
                if (duplicateKey)
                    return BadRequest(new { message = "مفتاح الـ API مستخدم بالفعل في شركة شحن أخرى." });
            }

            var company = new ShippingCompany
            {
                NameAr = trimmedAr,
                NameEn = trimmedEn,
                ContactInfo = dto.ContactInfo,
                IntegrationType = dto.IntegrationType,
                ApiKey = trimmedKey,
                UseSandbox = dto.UseSandbox,
                IsActive = dto.IsActive
            };

            // إنشاء حساب محاسبي تلقائياً تحت حساب 1108
            var parentAccount = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1108");
            if (parentAccount != null)
            {
                var newAccount = new Account
                {
                    NameAr = dto.NameAr,
                    NameEn = dto.NameEn,
                    ParentId = parentAccount.Id,
                    Type = AccountType.Asset,
                    Nature = AccountNature.Debit,
                    CanReceivePayment = true,
                    Level = parentAccount.Level + 1,
                    IsActive = true
                };

                // Gap-filling code generation starting from 01 onwards
                int nextSeq = 1;
                string candidateCode = $"{parentAccount.Code}{nextSeq:D2}";
                while (await _db.Accounts.AnyAsync(a => a.Code == candidateCode))
                {
                    nextSeq++;
                    candidateCode = $"{parentAccount.Code}{nextSeq:D2}";
                }

                newAccount.Code = candidateCode;
                _db.Accounts.Add(newAccount);
                company.Account = newAccount;
            }

            _db.ShippingCompanies.Add(company);
            await _db.SaveChangesAsync();

            return Ok(company);
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> Update(int id, [FromBody] ShippingCompanyDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.NameAr))
                return BadRequest(new { message = "الاسم باللغة العربية مطلوب" });

            var company = await _db.ShippingCompanies
                .Include(c => c.Account)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (company == null) return NotFound();

            var trimmedAr = dto.NameAr.Trim();
            var trimmedEn = string.IsNullOrWhiteSpace(dto.NameEn) ? null : dto.NameEn.Trim();
            var trimmedKey = string.IsNullOrWhiteSpace(dto.ApiKey) ? null : dto.ApiKey.Trim();

            var duplicateName = await _db.ShippingCompanies.AnyAsync(c =>
                c.Id != id &&
                (c.NameAr.ToLower() == trimmedAr.ToLower() ||
                 (trimmedEn != null && c.NameEn != null && c.NameEn.ToLower() == trimmedEn.ToLower())));
            if (duplicateName)
                return BadRequest(new { message = "يوجد شركة شحن أخرى مسجلة بنفس الاسم." });

            if (trimmedKey != null)
            {
                var duplicateKey = await _db.ShippingCompanies.AnyAsync(c => c.Id != id && c.ApiKey != null && c.ApiKey == trimmedKey);
                if (duplicateKey)
                    return BadRequest(new { message = "مفتاح الـ API مستخدم بالفعل في شركة شحن أخرى." });
            }

            company.NameAr = trimmedAr;
            company.NameEn = trimmedEn;
            company.ContactInfo = dto.ContactInfo;
            company.IntegrationType = dto.IntegrationType;
            company.ApiKey = trimmedKey;
            company.UseSandbox = dto.UseSandbox;
            company.IsActive = dto.IsActive;

            if (company.Account != null)
            {
                company.Account.NameAr = trimmedAr;
                company.Account.NameEn = trimmedEn;
            }

            await _db.SaveChangesAsync();
            return Ok(company);
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            var company = await _db.ShippingCompanies
                .Include(c => c.Account)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (company == null) return NotFound();

            // Cannot delete if they have order history
            var hasOrders = await _db.Orders.AnyAsync(o => o.ShippingCompanyId == id);
            if (hasOrders)
            {
                return BadRequest(new { message = "لا يمكن حذف الشركة لأنها مرتبطة بطلبات. يمكنك إيقاف تفعيلها بدلاً من ذلك." });
            }

            if (company.Account != null)
            {
                // check if account has transactions
                var hasTransactions = await _db.JournalLines.AnyAsync(l => l.AccountId == company.Account.Id);
                if (hasTransactions)
                {
                     return BadRequest(new { message = "لا يمكن حذف الشركة لأن الحساب المحاسبي المرتبط بها يحتوي على حركات مالية." });
                }
                _db.Accounts.Remove(company.Account);
            }

            _db.ShippingCompanies.Remove(company);
            await _db.SaveChangesAsync();

            return Ok();
        }
    }

    public class ShippingCompanyDto
    {
        public string NameAr { get; set; } = string.Empty;
        public string? NameEn { get; set; }
        public string? ContactInfo { get; set; }
        public ShippingIntegrationType IntegrationType { get; set; }
        public string? ApiKey { get; set; }
        public bool UseSandbox { get; set; }
        public bool IsActive { get; set; } = true;
    }
}
