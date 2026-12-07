namespace SmartOffice.SharedKernel.Storage;

/// <summary>
/// Ngoại lệ phát sinh khi đẩy tệp lên kho lưu trữ đối tượng từ xa (Cloudflare R2 / MinIO) thất bại.
/// Giúp tầng Controller tách riêng lỗi mạng/R2 (HTTP 502) khỏi lỗi nghiệp vụ thông thường (HTTP 400).
/// </summary>
public sealed class ObjectStorageUploadException : InvalidOperationException
{
    /// <summary>Mã trạng thái HTTP trả về từ máy chủ R2/MinIO (null nếu lỗi kết nối mạng/timeout).</summary>
    public int? RemoteStatusCode { get; }

    public ObjectStorageUploadException(string message, int? remoteStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RemoteStatusCode = remoteStatusCode;
    }
}

/// <summary>
/// Hợp đồng dịch vụ lưu trữ đối tượng chuẩn S3 / MinIO / Cloudflare R2.
/// Các module nghiệp vụ chỉ phụ thuộc vào interface này (trong SharedKernel), không gọi trực tiếp hạ tầng R2/MinIO.
/// </summary>
public interface IObjectStorageService
{
    /// <summary>
    /// Tải luồng byte ảnh/video lên kho lưu trữ tại khóa <paramref name="objectKey"/> và trả về khóa đã chuẩn hóa.
    /// </summary>
    Task<string> UploadFileAsync(
        string objectKey,
        Stream fileStream,
        string contentType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sinh Presigned GET URL có thời hạn (mặc định 15 phút) để trình duyệt xem trực tiếp ảnh/video từ bucket riêng tư.
    /// </summary>
    Task<string> GetPresignedUrlAsync(
        string objectKey,
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sinh Presigned PUT URL có thời hạn để client (Web/AI) tải tệp trực tiếp lên R2/MinIO mà không đi qua Backend.
    /// </summary>
    Task<string> GetPresignedUploadUrlAsync(
        string objectKey,
        string contentType = "image/jpeg",
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default);
}
