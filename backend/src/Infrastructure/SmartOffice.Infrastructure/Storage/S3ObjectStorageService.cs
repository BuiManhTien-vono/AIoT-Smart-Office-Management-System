using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.Infrastructure.Storage;

/// <summary>
/// Dịch vụ lưu trữ đối tượng chuẩn S3-compatible (Cloudflare R2 / MinIO).
/// - Chuẩn hóa và bảo vệ đường dẫn khóa đối tượng (chống Path Traversal).
/// - Tải tệp lên qua Stream, kiểm soát dung lượng tối đa, băm SHA-256 và đẩy HTTP PUT ký AWSv4 lên MinIO/R2.
/// - Sinh đường dẫn bảo mật có thời hạn (Presigned GET URL & Presigned PUT URL) ký bằng chữ ký AWS4-HMAC-SHA256.
/// </summary>
public sealed class S3ObjectStorageService(
    ObjectStorageOptions options,
    HttpClient? httpClient = null) : IObjectStorageService
{
    // Dùng chung 1 HttpClient với timeout 10s để tái sử dụng kết nối TCP và tránh cạn socket
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly HttpClient _httpClient = httpClient ?? SharedHttpClient;
    // Bảng lưu metadata trong RAM của các tệp đã tải lên (phục vụ tra cứu nhanh & unit test)
    private readonly ConcurrentDictionary<string, StoredObjectMetadata> _objectRegistry = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Thông tin mô tả của một đối tượng đã được đẩy qua dịch vụ lưu trữ.</summary>
    public sealed record StoredObjectMetadata(
        string ObjectKey,
        string ContentType,
        long SizeBytes,
        string Sha256Hex,
        DateTimeOffset UploadedAtUtc,
        bool SyncedToRemoteBucket = false);

    /// <summary>
    /// Đọc dữ liệu từ Stream, kiểm tra dung lượng, tính mã băm SHA-256 và đẩy HTTP PUT lên R2/MinIO (nếu bật UseRemoteS3Put).
    /// </summary>
    public async Task<string> UploadFileAsync(
        string objectKey,
        Stream fileStream,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        // Bước 1: Chuẩn hóa đường dẫn khóa đối tượng và chặn ký tự nguy hiểm (.., //)
        var normalizedKey = NormalizeAndValidateKey(objectKey);

        if (fileStream is null || !fileStream.CanRead)
        {
            throw new ArgumentException("Stream dữ liệu tải lên không hợp lệ hoặc không thể đọc.", nameof(fileStream));
        }

        var normalizedContentType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType.Trim();

        // Bước 2: Đọc toàn bộ luồng vào bộ đệm RAM để đo chính xác dung lượng và tính SHA-256
        using var memoryBuffer = new MemoryStream();
        await fileStream.CopyToAsync(memoryBuffer, cancellationToken);
        var sizeBytes = memoryBuffer.Length;

        if (sizeBytes == 0)
        {
            throw new ArgumentException("Không cho phép tải lên tệp rỗng (0 byte).", nameof(fileStream));
        }

        if (sizeBytes > options.MaxFileSizeBytes)
        {
            throw new InvalidOperationException(
                $"Kích thước tệp ({sizeBytes} bytes) vượt quá giới hạn cho phép ({options.MaxFileSizeBytes} bytes).");
        }

        // Bước 3: Băm SHA-256 toàn bộ nội dung tệp (bắt buộc cho header x-amz-content-sha256 của chuẩn AWSv4)
        var payloadBytes = memoryBuffer.ToArray();
        var hashBytes = SHA256.HashData(payloadBytes);
        var sha256Hex = Convert.ToHexStringLower(hashBytes);
        var nowUtc = DateTimeOffset.UtcNow;

        // Bước 4: Nếu bật chế độ ghi thật, ký AWSv4 và bắn HTTP PUT sang Cloudflare R2 / MinIO
        bool syncedRemote = false;
        if (options.UseRemoteS3Put)
        {
            await PutObjectToS3ServerOrThrowAsync(
                normalizedKey,
                payloadBytes,
                normalizedContentType,
                sha256Hex,
                nowUtc,
                cancellationToken);
            syncedRemote = true;
        }

        // Bước 5: Lưu lại metadata vào bộ nhớ cục bộ và trả về khóa chuẩn hóa để lưu xuống PostgreSQL
        _objectRegistry[normalizedKey] = new StoredObjectMetadata(
            normalizedKey,
            normalizedContentType,
            sizeBytes,
            sha256Hex,
            nowUtc,
            syncedRemote);

        return normalizedKey;
    }

    /// <summary>Sinh đường dẫn tạm thời (HTTP GET) cho phép trình duyệt xem ảnh/video từ bucket riêng tư.</summary>
    public Task<string> GetPresignedUrlAsync(
        string objectKey,
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default)
    {
        return BuildPresignedUrlAsync(
            httpMethod: "GET",
            objectKey: objectKey,
            contentType: null,
            expiryMinutes: expiryMinutes,
            cancellationToken: cancellationToken);
    }

    /// <summary>Sinh đường dẫn tạm thời (HTTP PUT) cho phép client tải tệp thẳng lên R2/MinIO.</summary>
    public Task<string> GetPresignedUploadUrlAsync(
        string objectKey,
        string contentType = "image/jpeg",
        int expiryMinutes = 15,
        CancellationToken cancellationToken = default)
    {
        var normalizedContentType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType.Trim();

        return BuildPresignedUrlAsync(
            httpMethod: "PUT",
            objectKey: objectKey,
            contentType: normalizedContentType,
            expiryMinutes: expiryMinutes,
            cancellationToken: cancellationToken);
    }

    /// <summary>Tra cứu metadata của tệp đã tải lên trong phiên chạy hiện tại.</summary>
    public StoredObjectMetadata? GetObjectMetadata(string objectKey)
    {
        var normalizedKey = NormalizeAndValidateKey(objectKey);
        return _objectRegistry.TryGetValue(normalizedKey, out var meta) ? meta : null;
    }

    /// <summary>
    /// Chuẩn hóa khóa đối tượng về dạng đường dẫn POSIX (dùng dấu '/', không có '/' ở đầu)
    /// và ngăn chặn tấn công leo thang thư mục (Path Traversal như '..' hoặc '//').
    /// </summary>
    public static string NormalizeAndValidateKey(string objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            throw new ArgumentException("Khóa định danh đối tượng (objectKey) không được để trống.", nameof(objectKey));
        }

        var replaced = objectKey.Trim().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(replaced) ||
            replaced.Contains("..", StringComparison.Ordinal) ||
            replaced.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Khóa đối tượng '{objectKey}' chứa ký tự đường dẫn không an toàn.", nameof(objectKey));
        }

        return replaced;
    }

    /// <summary>
    /// Tạo Presigned URL chuẩn AWS Signature V4 (chữ ký gắn trên query string thay vì header)
    /// giúp trình duyệt/thẻ &lt;img&gt; truy cập trực tiếp bucket riêng tư trong giới hạn thời gian quy định.
    /// </summary>
    private Task<string> BuildPresignedUrlAsync(
        string httpMethod,
        string objectKey,
        string? contentType,
        int expiryMinutes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedKey = NormalizeAndValidateKey(objectKey);
        // S3/R2 giới hạn thời hạn tối đa của một Presigned URL là 7 ngày (10080 phút)
        if (expiryMinutes <= 0 || expiryMinutes > 7 * 24 * 60)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiryMinutes),
                "Thời hạn hiệu lực của Presigned URL phải nằm trong khoảng từ 1 phút đến 10080 phút (7 ngày).");
        }

        // Bước 1: Chuẩn bị mốc thời gian UTC theo đúng định dạng ISO8601 rút gọn của AWSv4
        var nowUtc = DateTimeOffset.UtcNow;
        var amzDate = nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'");
        var dateStamp = nowUtc.ToString("yyyyMMdd");
        var expiresSeconds = expiryMinutes * 60;

        var endpoint = options.Endpoint.TrimEnd('/');
        var bucket = options.BucketName.Trim('/');
        var region = string.IsNullOrWhiteSpace(options.Region) ? "auto" : options.Region.Trim();
        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var credential = Uri.EscapeDataString($"{options.AccessKey}/{credentialScope}");
        var hostAuthority = new Uri(endpoint).Authority;

        // Bước 2: Ký header bắt buộc (GET chỉ cần 'host'; PUT kèm thêm 'content-type')
        var signedHeaders = string.IsNullOrWhiteSpace(contentType) ? "host" : "content-type;host";
        var canonicalHeaders = string.IsNullOrWhiteSpace(contentType)
            ? $"host:{hostAuthority}\n"
            : $"content-type:{contentType}\nhost:{hostAuthority}\n";

        // Bước 3: Ghép query string theo đúng thứ tự chữ cái (yêu cầu bắt buộc của AWSv4)
        var queryParameters =
            $"X-Amz-Algorithm=AWS4-HMAC-SHA256" +
            $"&X-Amz-Credential={credential}" +
            $"&X-Amz-Date={amzDate}" +
            $"&X-Amz-Expires={expiresSeconds}" +
            $"&X-Amz-SignedHeaders={ Uri.EscapeDataString(signedHeaders) }";

        // Bước 4: Dựng Canonical Request (Presigned URL dùng UNSIGNED-PAYLOAD vì nội dung chưa gửi kèm lúc ký)
        var canonicalRequest =
            $"{httpMethod}\n" +
            $"/{bucket}/{normalizedKey}\n" +
            $"{queryParameters}\n" +
            $"{canonicalHeaders}\n" +
            $"{signedHeaders}\n" +
            $"UNSIGNED-PAYLOAD";

        // Bước 5: Ký HMAC-SHA256 và nối chữ ký vào cuối đường dẫn
        var signature = ComputeAwsV4Signature(options.SecretKey, dateStamp, amzDate, region, "s3", canonicalRequest);

        var presignedUrl =
            $"{endpoint}/{bucket}/{normalizedKey}" +
            $"?{queryParameters}" +
            $"&X-Amz-Signature={signature}";

        return Task.FromResult(presignedUrl);
    }

    /// <summary>
    /// Thực thi HTTP PUT đẩy thẳng mảng byte tệp lên Cloudflare R2 / MinIO kèm header Authorization AWSv4.
    /// Ném <see cref="ObjectStorageUploadException"/> nếu máy chủ trả lỗi HTTP hoặc đứt kết nối.
    /// </summary>
    private async Task PutObjectToS3ServerOrThrowAsync(
        string normalizedKey,
        byte[] payloadBytes,
        string contentType,
        string payloadSha256Hex,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var endpoint = options.Endpoint.TrimEnd('/');
        var bucket = options.BucketName.Trim('/');
        var region = string.IsNullOrWhiteSpace(options.Region) ? "auto" : options.Region.Trim();
        var amzDate = nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'");
        var dateStamp = nowUtc.ToString("yyyyMMdd");
        var hostAuthority = new Uri(endpoint).Authority;

        // Bước 1: Tạo danh sách header chuẩn hóa theo đúng thứ tự bảng chữ cái
        const string signedHeaders = "content-type;host;x-amz-content-sha256;x-amz-date";
        var canonicalHeaders =
            $"content-type:{contentType}\n" +
            $"host:{hostAuthority}\n" +
            $"x-amz-content-sha256:{payloadSha256Hex}\n" +
            $"x-amz-date:{amzDate}\n";

        // Bước 2: Dựng Canonical Request cho lệnh PUT kèm mã băm SHA-256 của chính file ảnh/video
        var canonicalRequest =
            $"PUT\n" +
            $"/{bucket}/{normalizedKey}\n" +
            $"\n" +
            $"{canonicalHeaders}\n" +
            $"{signedHeaders}\n" +
            $"{payloadSha256Hex}";

        // Bước 3: Tính chữ ký AWSv4 và đóng gói vào header Authorization
        var signature = ComputeAwsV4Signature(options.SecretKey, dateStamp, amzDate, region, "s3", canonicalRequest);
        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var authorizationHeader =
            $"AWS4-HMAC-SHA256 Credential={options.AccessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

        // Bước 4: Khởi tạo HttpRequestMessage PUT kèm payload nhị phân và các header xác thực
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{endpoint}/{bucket}/{normalizedKey}");
        request.Content = new ByteArrayContent(payloadBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadSha256Hex);
        request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);

        // Bước 5: Gửi request sang Cloudflare R2 / MinIO và kiểm tra mã trạng thái trả về
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                string responseBody = string.Empty;
                try
                {
                    responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                }
                catch
                {
                    // Bỏ qua nếu không đọc được nội dung lỗi chi tiết từ phản hồi
                }

                var errorDetail = $"Đẩy tệp '{normalizedKey}' lên Object Storage ({options.Provider}) thất bại: HTTP {statusCode} {response.ReasonPhrase}. Body: {responseBody}";
                Console.Error.WriteLine($"[S3ObjectStorageService] {errorDetail}");
                throw new ObjectStorageUploadException(errorDetail, statusCode);
            }
        }
        catch (ObjectStorageUploadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errorDetail = $"Lỗi kết nối khi đẩy tệp '{normalizedKey}' lên Object Storage ({options.Provider}): {ex.Message}";
            Console.Error.WriteLine($"[S3ObjectStorageService] {errorDetail}");
            throw new ObjectStorageUploadException(errorDetail, null, ex);
        }
    }

    /// <summary>
    /// Tính chữ ký xác thực chuẩn AWS Signature Version 4 (HMAC-SHA256 4 tầng):
    /// SecretKey -> kDate -> kRegion -> kService -> kSigning, sau đó ký lên chuỗi StringToSign.
    /// </summary>
    private static string ComputeAwsV4Signature(
        string secretKey,
        string dateStamp,
        string amzDate,
        string region,
        string service,
        string canonicalRequest)
    {
        // Dẫn xuất khóa ký theo chuỗi 4 bước: ngày -> vùng -> dịch vụ (s3) -> aws4_request
        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secretKey);
        var kDate = HMACSHA256.HashData(kSecret, Encoding.UTF8.GetBytes(dateStamp));
        var kRegion = HMACSHA256.HashData(kDate, Encoding.UTF8.GetBytes(region));
        var kService = HMACSHA256.HashData(kRegion, Encoding.UTF8.GetBytes(service));
        var kSigning = HMACSHA256.HashData(kService, Encoding.UTF8.GetBytes("aws4_request"));

        // Băm Canonical Request bằng SHA-256 rồi ghép StringToSign (lưu ý dùng đủ amzDate chuẩn ISO8601 cho R2)
        var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{dateStamp}/{region}/{service}/aws4_request\n{requestHash}";
        var signatureBytes = HMACSHA256.HashData(kSigning, Encoding.UTF8.GetBytes(stringToSign));

        return Convert.ToHexStringLower(signatureBytes);
    }
}
