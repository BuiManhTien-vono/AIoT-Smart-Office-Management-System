namespace SmartOffice.SharedKernel.Storage;

/// <summary>
/// Ngoại lệ phát sinh khi đẩy tệp lên kho lưu trữ đối tượng từ xa (Cloudflare R2 / MinIO) thất bại.
/// </summary>
public sealed class ObjectStorageUploadException : InvalidOperationException
{
    public int? RemoteStatusCode { get; }

    public ObjectStorageUploadException(string message, int? remoteStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RemoteStatusCode = remoteStatusCode;
    }
}

/// <summary>
/// Hợp đồng dịch vụ lưu trữ đối tượng chuẩn S3 / MinIO / Cloudflare R2.
/// Phục vụ tải tệp lên qua Stream và sinh đường dẫn bảo mật có thời hạn (Presigned GET / PUT URL).
/// </summary>
public interface IObjectStorageService
{
    Task<string> UploadFileAsync(
        string objectKey,
        Stream fileStream,
        string contentType,
        CancellationToken cancellationToken = default);

    Task<string> GetPresignedUrlAsync(
        string objectKey,
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default);

    Task<string> GetPresignedUploadUrlAsync(
        string objectKey,
        string contentType = "image/jpeg",
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default);
}
