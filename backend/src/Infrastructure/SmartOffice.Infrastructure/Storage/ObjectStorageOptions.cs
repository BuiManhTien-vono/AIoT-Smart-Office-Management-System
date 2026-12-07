namespace SmartOffice.Infrastructure.Storage;

/// <summary>
/// Cấu hình kết nối kho lưu trữ đối tượng tương thích chuẩn S3 (Cloudflare R2 / MinIO).
/// Giá trị thực tế được nạp từ biến môi trường (deploy/.env trên VPS) hoặc appsettings.json.
/// </summary>
public sealed class ObjectStorageOptions
{
    /// <summary>Tên mục cấu hình chính trong appsettings / biến môi trường (ObjectStorage__*).</summary>
    public const string SectionName = "ObjectStorage";
    /// <summary>Tên mục cấu hình dự phòng cũ để tương thích ngược.</summary>
    public const string LegacySectionName = "Storage";

    /// <summary>Nhà cung cấp lưu trữ: "MinIO" (local) hoặc "CloudflareR2" (production).</summary>
    public string Provider { get; set; } = "MinIO";
    /// <summary>Địa chỉ máy chủ S3 API (VD: http://minio:9000 hoặc https://&lt;account&gt;.r2.cloudflarestorage.com).</summary>
    public string Endpoint { get; set; } = "http://localhost:9000";
    /// <summary>Tên bucket riêng tư dùng chung cho toàn bộ ảnh/video hệ thống.</summary>
    public string BucketName { get; set; } = "smartoffice-media";
    /// <summary>Access Key dùng để ký yêu cầu AWS Signature Version 4.</summary>
    public string AccessKey { get; set; } = "minioadmin";
    /// <summary>Secret Key bí mật dùng để băm chữ ký HMAC-SHA256 (không đưa lên Git).</summary>
    public string SecretKey { get; set; } = "minioadmin";
    /// <summary>Mã vùng S3 (Cloudflare R2 yêu cầu dùng "auto").</summary>
    public string Region { get; set; } = "auto";
    /// <summary>Dung lượng tệp tối đa cho phép tải lên (mặc định 25 MB, đủ cho clip bằng chứng 10s).</summary>
    public long MaxFileSizeBytes { get; set; } = 25 * 1024 * 1024; // 25 MB
    /// <summary>Thời hạn sống mặc định của Presigned URL (phút).</summary>
    public int DefaultPresignedExpiryMinutes { get; set; } = 15;
    /// <summary>Bật true để bắn HTTP PUT thật lên R2/MinIO; tắt false khi chạy unit test nội bộ không cần mạng.</summary>
    public bool UseRemoteS3Put { get; set; } = false;
}
