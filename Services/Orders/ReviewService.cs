using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Interfaces;

namespace Sportive.API.Services;

public interface IReviewService
{
    Task<List<ReviewDto>> GetApprovedReviewsAsync(int productId);
    Task<Review> AddReviewAsync(int customerId, int productId, int rating, string? comment);
    Task<bool> ApproveReviewAsync(int reviewId);
    Task<List<ReviewDto>> GetPendingReviewsAsync();
    Task<bool> DeleteReviewAsync(int reviewId);
    Task<bool> CanCustomerReviewAsync(int customerId, int productId);
    Task<bool> UpdateProductRatingAsync(int productId);
    Task<bool> ReplyToReviewAsync(int reviewId, string reply, string adminName);
    Task<List<ReviewDto>> GetAllApprovedReviewsAsync();
    Task<Review> AddAdminReviewAsync(string customerName, string? customerPhone, int productId, int rating, string? comment, string addedBy);
}

public record ReviewDto(
    int Id, 
    string CustomerName, 
    int Rating, 
    string? Comment, 
    DateTime CreatedAt, 
    bool IsApproved,
    string? ProductName = null,
    string? AdminReply = null,
    DateTime? RepliedAt = null,
    string? RepliedBy = null,
    bool IsManual = false,
    string? AddedBy = null
);

public class ReviewService : IReviewService
{
    private readonly AppDbContext _db;
    private readonly INotificationService _notifications;
    private readonly ITranslator _t;

    public ReviewService(AppDbContext db, INotificationService notifications, ITranslator t)
    {
        _db = db;
        _notifications = notifications;
        _t = t;
    }

    public async Task<List<ReviewDto>> GetApprovedReviewsAsync(int productId)
    {
        return await _db.Reviews
            .Include(r => r.Customer)
            .Where(r => r.ProductId == productId && r.IsApproved)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new ReviewDto(
                r.Id, 
                r.Customer.FullName, 
                r.Rating, 
                r.Comment, 
                r.CreatedAt,                  
                r.IsApproved, 
                null, 
                r.AdminReply, 
                r.RepliedAt, 
                r.RepliedBy,
                r.IsManual,
                r.AddedBy
            ))
            .ToListAsync();
    }

    public async Task<Review> AddReviewAsync(int customerId, int productId, int rating, string? comment)
    {
        // 🛡️ SECURITY: Double check eligibility even if UI hides the form
        if (!await CanCustomerReviewAsync(customerId, productId))
            throw new InvalidOperationException(_t.Get("Reviews.EligibilityError"));

        var existing = await _db.Reviews.FirstOrDefaultAsync(r => r.CustomerId == customerId && r.ProductId == productId);
        if (existing != null)
        {
            // Update existing instead of creating new? Or just throw.
            existing.Rating = rating;
            existing.Comment = comment;
            existing.IsApproved = false; // Reset for moderation
            existing.UpdatedAt = Utils.TimeHelper.GetEgyptTime();
            await _db.SaveChangesAsync();
            return existing;
        }

        var review = new Review {
            CustomerId = customerId,
            ProductId = productId,
            Rating = rating,
            Comment = comment,
            IsApproved = false // Pending moderate
        };
        _db.Reviews.Add(review);
        await _db.SaveChangesAsync();

        // 🔔 ALERT ADMIN
        var p = await _db.Products.FindAsync(productId);
        var c = await _db.Customers.FindAsync(customerId);
        var reviewerName = !string.IsNullOrWhiteSpace(c?.FullName) ? c.FullName : "عميل";
        var prodNameAr = !string.IsNullOrWhiteSpace(p?.NameAr) ? p.NameAr : (p?.NameEn ?? "منتج");
        var prodNameEn = !string.IsNullOrWhiteSpace(p?.NameEn) ? p.NameEn : prodNameAr;
        var cleanComment = string.IsNullOrWhiteSpace(comment) ? "" : comment.Trim();
        if (cleanComment.Length > 90) cleanComment = cleanComment[..90] + "...";
        var commentSuffixAr = !string.IsNullOrEmpty(cleanComment) ? $" • «{cleanComment}»" : "";
        var commentSuffixEn = !string.IsNullOrEmpty(cleanComment) ? $" • \"{cleanComment}\"" : "";
        var isLowRating = rating <= 2;

        await _notifications.SendAsync(
            null, // Admin Group
            isLowRating ? $"⚠️ تنبيه: تقييم سلبي جديد ({rating}/5)" : $"⭐ تقييم جديد ({rating}/5) بانتظار المراجعة",
            isLowRating ? $"⚠️ Low Rating Alert ({rating}/5)" : $"⭐ New Review ({rating}/5) Pending Approval",
            $"العميل ({reviewerName}) قيّم «{prodNameAr}» بـ {rating} من 5{commentSuffixAr}",
            $"Customer ({reviewerName}) rated \"{prodNameEn}\" {rating}/5{commentSuffixEn}",
            "Review"
        );

        return review;
    }

    public async Task<bool> ApproveReviewAsync(int reviewId)
    {
        var r = await _db.Reviews.FindAsync(reviewId);
        if (r == null) return false;
        r.IsApproved = true;
        
        await _db.SaveChangesAsync();
        await UpdateProductRatingAsync(r.ProductId);
        return true;
    }

    public async Task<List<ReviewDto>> GetPendingReviewsAsync()
    {
        return await _db.Reviews
            .Include(r => r.Customer)
            .Include(r => r.Product)
            .Where(r => !r.IsApproved)
            .Select(r => new ReviewDto(
                r.Id, 
                r.Customer.FullName, 
                r.Rating, 
                r.Comment, 
                r.CreatedAt, 
                r.IsApproved, 
                r.Product.NameAr,
                r.AdminReply,
                r.RepliedAt,
                r.RepliedBy,
                r.IsManual,
                r.AddedBy
            ))
            .ToListAsync();
    }

    public async Task<bool> DeleteReviewAsync(int reviewId)
    {
        var r = await _db.Reviews.FindAsync(reviewId);
        if (r == null) return false;
        var productId = r.ProductId;
        _db.Reviews.Remove(r);
        var saved = await _db.SaveChangesAsync() > 0;
        if (saved) await UpdateProductRatingAsync(productId);
        return saved;
    }

    public async Task<bool> CanCustomerReviewAsync(int customerId, int productId)
    {
        // 💡 VERIFIED PURCHASE CHECK:
        // Product must be in an order with status 'Completed' (Delivered)
        return await _db.OrderItems
            .Include(oi => oi.Order)
            .AnyAsync(oi => oi.ProductId == productId && 
                            oi.Order.CustomerId == customerId && 
                            oi.Order.Status == OrderStatus.Delivered);
    }

    public async Task<bool> ReplyToReviewAsync(int reviewId, string reply, string adminName)
    {
        var r = await _db.Reviews.Include(x => x.Product).FirstOrDefaultAsync(x => x.Id == reviewId);
        if (r == null) return false;

        r.AdminReply = reply;
        r.RepliedAt = Utils.TimeHelper.GetEgyptTime();
        r.RepliedBy = adminName;
        
        var saved = await _db.SaveChangesAsync() > 0;
        if (saved)
        {
            // 🔔 NOTIFY CUSTOMER
            var customer = await _db.Customers.Include(c => c.AppUser).FirstOrDefaultAsync(c => c.Id == r.CustomerId);
            if (customer?.AppUser != null)
            {
                await _notifications.SendAsync(
                    customer.AppUser.Id,
                    _t.Get("Reviews.ReplyTitle"),
                    "Reply to your review",
                    _t.Get("Reviews.ReplyDesc", r.Product?.NameAr ?? ""),
                    $"Admin replied to your review for {r.Product?.NameEn}",
                    "ReviewResponse"
                );
            }
        }

        return saved;
    }

    public async Task<List<ReviewDto>> GetAllApprovedReviewsAsync()
    {
        return await _db.Reviews
            .Include(r => r.Customer)
            .Include(r => r.Product)
            .Where(r => r.IsApproved)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new ReviewDto(
                r.Id, 
                r.Customer.FullName, 
                r.Rating, 
                r.Comment, 
                r.CreatedAt, 
                r.IsApproved, 
                r.Product.NameAr,
                r.AdminReply,
                r.RepliedAt,
                r.RepliedBy,
                r.IsManual,
                r.AddedBy
            ))
            .ToListAsync();
    }

    public async Task<bool> UpdateProductRatingAsync(int productId)
    {
        var product = await _db.Products.FindAsync(productId);
        if (product == null) return false;

        var approvedReviews = await _db.Reviews
            .Where(r => r.ProductId == productId && r.IsApproved)
            .ToListAsync();

        if (approvedReviews.Any())
        {
            product.AverageRating = approvedReviews.Average(r => r.Rating);
            product.ReviewCount = approvedReviews.Count;
        }
        else
        {
            product.AverageRating = 0;
            product.ReviewCount = 0;
        }

        return await _db.SaveChangesAsync() > 0;
    }

    public async Task<Review> AddAdminReviewAsync(string customerName, string? customerPhone, int productId, int rating, string? comment, string addedBy)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.FullName == customerName);
        if (customer == null)
        {
            customer = new Customer
            {
                FullName = customerName,
                Phone = string.IsNullOrEmpty(customerPhone) ? $"MOCK_{Guid.NewGuid().ToString().Substring(0, 8)}" : customerPhone,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            _db.Customers.Add(customer);
            await _db.SaveChangesAsync();
        }

        var review = new Review
        {
            CustomerId = customer.Id,
            ProductId = productId,
            Rating = rating,
            Comment = comment,
            IsApproved = true, // Admin added reviews are approved by default
            IsManual = true,
            AddedBy = addedBy
        };
        _db.Reviews.Add(review);
        await _db.SaveChangesAsync();
        await UpdateProductRatingAsync(productId);
        return review;
    }
}
