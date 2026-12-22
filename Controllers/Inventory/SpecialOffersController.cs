using Sportive.API.Interfaces;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.Promotions, requireEdit: true)]
public class SpecialOffersController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ITranslator _t;

    public SpecialOffersController(AppDbContext db, ITranslator t)
    {
        _db = db;
        _t = t;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetAll([FromQuery] bool activeOnly = false)
    {
        var now = TimeHelper.GetEgyptTime();
        var q = _db.SpecialOffers.AsNoTracking().AsQueryable();

        if (activeOnly)
        {
            q = q.Where(o => o.IsActive && o.ValidFrom <= now && o.ValidTo >= now);
        }

        var items = await q
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();
        return Ok(items);
    }

    [HttpGet("{id}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetById(int id)
    {
        var offer = await _db.SpecialOffers.FindAsync(id);
        if (offer == null) return NotFound();
        return Ok(offer);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SpecialOfferDto dto)
    {
        if (dto.ValidFrom >= dto.ValidTo)
            return BadRequest(new { message = _t.Get("Discounts.StartDateBeforeEndDate") });

        var offer = new SpecialOffer
        {
            Name = dto.Name,
            Description = dto.Description,
            ThresholdQuantity = dto.ThresholdQuantity,
            FreeQuantity = dto.FreeQuantity,
            DiscountPercentage = dto.DiscountPercentage,
            IsFullDiscount = dto.IsFullDiscount,
            ValidFrom = dto.ValidFrom,
            ValidTo = dto.ValidTo,
            IsActive = dto.IsActive,
            ApplyTo = dto.ApplyTo,
            EligibleCategoryIds = dto.EligibleCategoryIds,
            EligibleBrandIds = dto.EligibleBrandIds
        };

        _db.SpecialOffers.Add(offer);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(GetById), new { id = offer.Id }, offer);
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] SpecialOfferDto dto)
    {
        var offer = await _db.SpecialOffers.FindAsync(id);
        if (offer == null) return NotFound();

        offer.Name = dto.Name;
        offer.Description = dto.Description;
        offer.ThresholdQuantity = dto.ThresholdQuantity;
        offer.FreeQuantity = dto.FreeQuantity;
        offer.DiscountPercentage = dto.DiscountPercentage;
        offer.IsFullDiscount = dto.IsFullDiscount;
        offer.ValidFrom = dto.ValidFrom;
        offer.ValidTo = dto.ValidTo;
        offer.IsActive = dto.IsActive;
        offer.ApplyTo = dto.ApplyTo;
        offer.EligibleCategoryIds = dto.EligibleCategoryIds;
        offer.EligibleBrandIds = dto.EligibleBrandIds;
        offer.UpdatedAt = TimeHelper.GetEgyptTime();

        await _db.SaveChangesAsync();
        return Ok(offer);
    }

    public record ToggleSpecialOfferDatesDto(DateTime? ValidFrom = null, DateTime? ValidTo = null);

    [HttpPatch("{id}/toggle")]
    [RequirePermission(ModuleKeys.Promotions, requireEdit: true)]
    public async Task<IActionResult> ToggleActive(int id, [FromBody] ToggleSpecialOfferDatesDto? body = null)
    {
        var offer = await _db.SpecialOffers.FindAsync(id);
        if (offer == null) return NotFound();

        var now = TimeHelper.GetEgyptTime();

        if (body?.ValidTo != null)
        {
            var validFrom = (body.ValidFrom ?? now).ToStoreTime();
            var validTo = body.ValidTo.Value.ToStoreTime();
            if (validFrom >= validTo)
                return BadRequest(new { message = "تاريخ البداية يجب أن يكون قبل تاريخ النهاية." });
            if (validTo <= now)
                return BadRequest(new { message = "تاريخ الانتهاء يجب أن يكون في المستقبل." });

            offer.ValidFrom = validFrom;
            offer.ValidTo = validTo;
            offer.IsActive = true;
            offer.UpdatedAt = now;

            await _db.SaveChangesAsync();
            return Ok(new { id = offer.Id, isActive = offer.IsActive, validFrom = offer.ValidFrom, validTo = offer.ValidTo });
        }

        if (!offer.IsActive && offer.ValidTo != default && offer.ValidTo < now)
        {
            return BadRequest(new { 
                message = "لا يمكن تفعيل هذا العرض لأن تاريخ انتهائه قد انقضى. يرجى تمديد تاريخ الانتهاء أولاً." 
            });
        }

        offer.IsActive = !offer.IsActive;
        offer.UpdatedAt = now;

        await _db.SaveChangesAsync();
        return Ok(new { id = offer.Id, isActive = offer.IsActive });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var offer = await _db.SpecialOffers.FindAsync(id);
        if (offer == null) return NotFound();
        _db.SpecialOffers.Remove(offer);
        await _db.SaveChangesAsync();
        return NoContent();
    }
}

public record SpecialOfferDto(
    string Name,
    string? Description,
    int ThresholdQuantity,
    int? FreeQuantity,
    decimal DiscountPercentage,
    bool IsFullDiscount,
    DateTime ValidFrom,
    DateTime ValidTo,
    bool IsActive,
    DiscountApplyTo ApplyTo,
    string? EligibleCategoryIds,
    string? EligibleBrandIds
);
