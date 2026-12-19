using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Configuration;

namespace Sportive.API.Services;

public interface IImageService
{
    Task<ImageUploadDto> UploadProductImageAsync(IFormFile file, int productId);
    Task<ImageUploadDto> UploadCategoryImageAsync(IFormFile file, int categoryId);
    Task<ImageUploadDto> UploadAttachmentAsync(IFormFile file, string subFolder);
    Task<ImageUploadDto> UploadMediaBytesAsync(byte[] bytes, string fileName, string? contentType, string subFolder);
    Task<bool> DeleteImageAsync(string publicId);
}

public record ImageUploadDto(bool Success, string? Url, string? PublicId, string? Error);

public class CloudinaryImageService : IImageService
{
    private readonly ILogger<CloudinaryImageService> _logger;
    private readonly Cloudinary _cloudinary;
    private readonly IWebHostEnvironment _env;
    private readonly Sportive.API.Interfaces.ITenantContext _tenantContext;

    private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".pdf", ".docx", ".xlsx", ".txt", ".heic", ".heif", ".jfif", ".avif", ".svg", ".ogg", ".opus", ".mp3", ".wav", ".m4a", ".webm", ".aac", ".mp4" };
    private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".jfif", ".avif", ".svg" };
    private static readonly string[] MediaExtensions = { ".ogg", ".opus", ".mp3", ".wav", ".m4a", ".webm", ".aac", ".mp4" };
    private const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10MB for attachments

    public CloudinaryImageService(
        ILogger<CloudinaryImageService> logger,
        IConfiguration config,
        IWebHostEnvironment env,
        Sportive.API.Interfaces.ITenantContext tenantContext)
    {
        _logger = logger;
        _env = env;
        _tenantContext = tenantContext;

        var acc = new Account(
            config["Cloudinary:CloudName"],
            config["Cloudinary:ApiKey"],
            config["Cloudinary:ApiSecret"]
        );
        _cloudinary = new Cloudinary(acc);
    }

    public async Task<ImageUploadDto> UploadProductImageAsync(IFormFile file, int productId)
        => await UploadToCloudinaryAsync(file, $"{GetTenantSlug()}/products/{productId}");

    public async Task<ImageUploadDto> UploadCategoryImageAsync(IFormFile file, int categoryId)
        => await UploadToCloudinaryAsync(file, $"{GetTenantSlug()}/categories/{categoryId}");

    public async Task<ImageUploadDto> UploadAttachmentAsync(IFormFile file, string subFolder)
        => await UploadToCloudinaryAsync(file, $"{GetTenantSlug()}/attachments/{subFolder}");

    public async Task<ImageUploadDto> UploadMediaBytesAsync(byte[] bytes, string fileName, string? contentType, string subFolder)
    {
        if (bytes == null || bytes.Length == 0)
            return new ImageUploadDto(false, null, null, "لم يتم إرسال أي ملف");

        await using var ms = new MemoryStream(bytes);
        return await UploadStreamToCloudinaryAsync(ms, bytes.LongLength, fileName, contentType, $"{GetTenantSlug()}/attachments/{subFolder}");
    }

    private string GetTenantSlug() => _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "sportive";

    public async Task<bool> DeleteImageAsync(string publicId)
    {
        if (string.IsNullOrEmpty(publicId)) return true;

        if (publicId.Contains("/"))
        {
            var deleteParams = new DeletionParams(publicId) { ResourceType = ResourceType.Image };
            var result = await _cloudinary.DestroyAsync(deleteParams);
            if (result.Result != "ok")
            {
                deleteParams.ResourceType = ResourceType.Video;
                result = await _cloudinary.DestroyAsync(deleteParams);
            }
            if (result.Result != "ok")
            {
                deleteParams.ResourceType = ResourceType.Raw;
                result = await _cloudinary.DestroyAsync(deleteParams);
            }
            return result.Result == "ok";
        }

        try
        {
            var localPath = Path.Combine(_env.ContentRootPath, "uploads", publicId.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(localPath)) File.Delete(localPath);
            return true;
        }
        catch { return false; }
    }

    private async Task<ImageUploadDto> UploadToCloudinaryAsync(IFormFile file, string folder)
    {
        if (file == null || file.Length == 0)
            return new ImageUploadDto(false, null, null, "لم يتم إرسال أي ملف");

        await using var stream = file.OpenReadStream();
        return await UploadStreamToCloudinaryAsync(stream, file.Length, file.FileName, file.ContentType, folder);
    }

    private async Task<ImageUploadDto> UploadStreamToCloudinaryAsync(
        Stream stream,
        long length,
        string? fileName,
        string? contentType,
        string folder)
    {
        var safeFileName = string.IsNullOrWhiteSpace(fileName) ? "upload" : fileName.Trim();
        var mime = contentType?.Trim() ?? string.Empty;
        var ext = Path.GetExtension(safeFileName)?.ToLowerInvariant() ?? "";
        if (string.IsNullOrEmpty(ext))
        {
            if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) ext = ".jpg";
            else if (mime.StartsWith("audio/ogg", StringComparison.OrdinalIgnoreCase)) ext = ".ogg";
            else if (mime.StartsWith("audio/webm", StringComparison.OrdinalIgnoreCase) || mime.StartsWith("video/webm", StringComparison.OrdinalIgnoreCase)) ext = ".webm";
            else if (mime.StartsWith("audio/mpeg", StringComparison.OrdinalIgnoreCase) || mime.StartsWith("audio/mp3", StringComparison.OrdinalIgnoreCase)) ext = ".mp3";
            else if (mime.StartsWith("audio/mp4", StringComparison.OrdinalIgnoreCase) || mime.StartsWith("audio/m4a", StringComparison.OrdinalIgnoreCase) || mime.StartsWith("audio/x-m4a", StringComparison.OrdinalIgnoreCase)) ext = ".m4a";
            else if (mime.StartsWith("audio/wav", StringComparison.OrdinalIgnoreCase) || mime.StartsWith("audio/x-wav", StringComparison.OrdinalIgnoreCase)) ext = ".wav";
            else if (mime.StartsWith("audio/aac", StringComparison.OrdinalIgnoreCase)) ext = ".aac";
            else if (mime.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase)) ext = ".mp4";

            if (!string.IsNullOrEmpty(ext))
                safeFileName += ext;
        }

        if (!AllowedExtensions.Contains(ext))
            return new ImageUploadDto(false, null, null, $"نوع الملف غير مدعوم ({ext})");

        if (length > MaxFileSizeBytes)
            return new ImageUploadDto(false, null, null, "حجم الملف يتجاوز 10 ميجابايت");

        // 🛡️ MIME type guard: extension alone can be spoofed (e.g. malware.jpg)
        var isImage = ImageExtensions.Contains(ext);
        var isMedia = MediaExtensions.Contains(ext);
        if (isImage && !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return new ImageUploadDto(false, null, null, "نوع MIME غير مطابق للامتداد");

        try
        {
            CloudinaryDotNet.Actions.RawUploadResult uploadResult;
            if (isImage)
            {
                var uploadParams = new ImageUploadParams
                {
                    File = new FileDescription(safeFileName, stream),
                    Folder = folder,
                    PublicId = Guid.NewGuid().ToString(),
                    Overwrite = true,
                };
                uploadResult = await _cloudinary.UploadAsync(uploadParams);
            }
            else if (isMedia)
            {
                // Cloudinary handles audio/video under ResourceType.Video with proper audio MIME & HTTP Range seeking
                var videoParams = new VideoUploadParams
                {
                    File = new FileDescription(safeFileName, stream),
                    Folder = folder,
                    PublicId = Guid.NewGuid().ToString(),
                    Overwrite = true,
                };
                uploadResult = await _cloudinary.UploadAsync(videoParams);

                if (uploadResult.Error != null && stream.CanSeek)
                {
                    _logger.LogWarning("Cloudinary VideoUpload failed for {FileName} ({Error}); retrying as raw", safeFileName, uploadResult.Error.Message);
                    stream.Position = 0;
                    var rawFallback = new RawUploadParams
                    {
                        File = new FileDescription(safeFileName, stream),
                        Folder = folder,
                        PublicId = Guid.NewGuid().ToString(),
                        Overwrite = true,
                    };
                    uploadResult = await _cloudinary.UploadAsync(rawFallback);
                }
            }
            else
            {
                var uploadParams = new RawUploadParams
                {
                    File = new FileDescription(safeFileName, stream),
                    Folder = folder,
                    PublicId = Guid.NewGuid().ToString(),
                    Overwrite = true,
                };
                uploadResult = await _cloudinary.UploadAsync(uploadParams);
            }

            if (uploadResult.Error != null)
            {
                _logger.LogError("Cloudinary upload error: {Error}", uploadResult.Error.Message);
                return new ImageUploadDto(false, null, null, uploadResult.Error.Message);
            }

            return new ImageUploadDto(true, uploadResult.SecureUrl.ToString(), uploadResult.PublicId, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to upload to Cloudinary");
            return new ImageUploadDto(false, null, null, ex.Message);
        }
    }
}