using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Biometrics.Application.DTOs;
using SmartOffice.Modules.Biometrics.Domain;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Events;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.Modules.Biometrics.Application.Services;

/// <summary>
/// Dịch vụ xử lý nghiệp vụ cốt lõi của Module 1 (Biometrics - Quản lý nhân sự & Sinh trắc học):
/// - Quản lý Phòng ban (Department) và Hồ sơ nhân sự (Employee: tạo, sửa, khóa/mở khóa, xóa vĩnh viễn).
/// - Quản lý lưu trữ ảnh đại diện & ảnh mẫu khuôn mặt trên Object Storage (Cloudflare R2 / MinIO) qua Presigned URL.
/// - Đăng ký vector đặc trưng khuôn mặt 512 chiều (kiểm tra chất lượng ảnh và chống trùng khuôn mặt giữa các nhân viên).
/// - Nhận diện khuôn mặt 1:N bằng độ tương đồng Cosine (Cosine Similarity) phục vụ AI Worker.
/// Dependencies được inject:
/// - <paramref name="dbContext"/>: Truy cập schema DB riêng của module Biometrics.
/// - <paramref name="objectStorage"/>: Dịch vụ lưu trữ file ảnh và tạo Presigned URL có thời hạn.
/// - <paramref name="eventBus"/>: Bus sự kiện nội bộ phát Integration Event sang các module khác (như Reporting).
/// </summary>
public sealed class BiometricsService(
    BiometricsDbContext dbContext,
    IObjectStorageService objectStorage,
    IInMemoryEventBus eventBus) : IBiometricsService
{
    /// <summary>Thời hạn sống mặc định (tính bằng phút) cho các Presigned URL xem/tải ảnh lên R2/MinIO.</summary>
    public const int DefaultPresignedExpiryMinutes = 15;

    /// <summary>
    /// Tạo mới một phòng ban sau khi chuẩn hóa và kiểm tra không bị trùng mã phòng ban.
    /// </summary>
    public async Task<Result<DepartmentResponse>> CreateDepartmentAsync(
        CreateDepartmentRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Chuẩn hóa mã phòng ban (xóa khoảng trắng thừa, chuyển chữ hoa) để đồng nhất trong DB
        var code = request.DepartmentCode.Trim().ToUpperInvariant();

        // Bước 2: Kiểm tra trùng lặp mã phòng ban (AnyAsync trả về true nếu đã tồn tại bản ghi trùng)
        var exists = await dbContext.Departments.AnyAsync(d => d.DepartmentCode == code, ct);
        if (exists)
        {
            return Result.Failure<DepartmentResponse>(
                new Error("DEPARTMENT_EXISTS", $"Mã phòng ban '{code}' đã tồn tại trong hệ thống."));
        }

        // Bước 3: Khởi tạo entity Department mới và lưu xuống cơ sở dữ liệu
        var department = new Department
        {
            DepartmentCode = code,
            DepartmentName = request.DepartmentName.Trim(),
            Description = request.Description
        };

        dbContext.Departments.Add(department);
        await dbContext.SaveChangesAsync(ct);

        // Bước 4: Ánh xạ entity vừa lưu sang DTO trả về cho Client
        return Result.Success(new DepartmentResponse(
            department.Id,
            department.DepartmentCode,
            department.DepartmentName,
            department.Description,
            department.CreatedAt));
    }

    /// <summary>
    /// Lấy danh sách toàn bộ phòng ban trong công ty, sắp xếp tăng dần theo mã phòng ban (DepartmentCode).
    /// </summary>
    public async Task<IReadOnlyList<DepartmentResponse>> GetDepartmentsAsync(CancellationToken ct = default)
    {
        // Truy vấn và ánh xạ trực tiếp sang DepartmentResponse ngay trong SQL (projection)
        return await dbContext.Departments
            .OrderBy(d => d.DepartmentCode)
            .Select(d => new DepartmentResponse(
                d.Id,
                d.DepartmentCode,
                d.DepartmentName,
                d.Description,
                d.CreatedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Tạo mới hồ sơ nhân viên: kiểm tra phòng ban hợp lệ, kiểm tra trùng mã nhân viên, lưu DB
    /// và phát sự kiện <see cref="EmployeeRegisteredIntegrationEvent"/> để các module khác (Reporting) đồng bộ dữ liệu.
    /// </summary>
    public async Task<Result<EmployeeResponse>> CreateEmployeeAsync(
        CreateEmployeeRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Chuẩn hóa mã nhân viên về chữ hoa để đảm bảo tính duy nhất
        var empCode = request.EmployeeCode.Trim().ToUpperInvariant();

        // Bước 2: Xác minh phòng ban được chọn có tồn tại trong DB hay không
        var department = await dbContext.Departments
            .FirstOrDefaultAsync(d => d.Id == request.DepartmentId, ct);
        if (department is null)
        {
            return Result.Failure<EmployeeResponse>(
                new Error("DEPARTMENT_NOT_FOUND", "Không tìm thấy phòng ban được chọn."));
        }

        // Bước 3: Chặn tạo trùng mã nhân viên
        var codeExists = await dbContext.Employees
            .AnyAsync(e => e.EmployeeCode == empCode, ct);
        if (codeExists)
        {
            return Result.Failure<EmployeeResponse>(
                new Error("EMPLOYEE_CODE_EXISTS", $"Mã nhân viên '{empCode}' đã tồn tại."));
        }

        // Bước 4: Tạo entity Employee mới (mặc định IsActive = true; TelegramChatId để null nếu chuỗi rỗng)
        var employee = new Employee
        {
            EmployeeCode = empCode,
            FullName = request.FullName.Trim(),
            Email = request.Email?.Trim(),
            PhoneNumber = request.PhoneNumber?.Trim(),
            TelegramChatId = string.IsNullOrWhiteSpace(request.TelegramChatId) ? null : request.TelegramChatId.Trim(),
            DepartmentId = request.DepartmentId,
            DefaultShiftId = request.DefaultShiftId,
            AvatarObjectKey = request.AvatarObjectKey,
            IsActive = true
        };

        dbContext.Employees.Add(employee);
        await dbContext.SaveChangesAsync(ct);

        // Bước 5 (PHƯƠNG THỨC GIAO TIẾP 1 - In-Memory Event Bus):
        // Phát thông báo "Có nhân viên mới" để các Module khác (như Reporting) tự động cập nhật bảng tổng hợp.
        await eventBus.PublishAsync(new EmployeeRegisteredIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            employee.Id,
            employee.EmployeeCode,
            employee.FullName,
            employee.DepartmentId,
            department.DepartmentCode,
            employee.DefaultShiftId), ct);

        // Bước 6: Trả về DTO nhân viên (số lượng vector khuôn mặt ban đầu = 0)
        return Result.Success(await MapEmployeeResponseAsync(employee, department.DepartmentCode, 0, ct));
    }

    /// <summary>
    /// Lấy danh sách toàn bộ nhân viên (có hỗ trợ lọc tùy chọn theo <paramref name="departmentId"/>),
    /// kèm theo số lượng mẫu vector sinh trắc học đã đăng ký và Presigned URL của ảnh đại diện.
    /// </summary>
    public async Task<IReadOnlyList<EmployeeResponse>> GetEmployeesAsync(
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        // Bước 1: Join bảng Employees (kèm nạp danh sách BiometricVectors để đếm số mẫu) với Departments
        var query = from e in dbContext.Employees.Include(x => x.BiometricVectors)
                    join d in dbContext.Departments on e.DepartmentId equals d.Id
                    select new { Employee = e, DepartmentCode = d.DepartmentCode };

        // Bước 2: Nếu người dùng chọn lọc theo phòng ban thì bổ sung điều kiện WHERE
        if (departmentId.HasValue)
        {
            query = query.Where(x => x.Employee.DepartmentId == departmentId.Value);
        }

        // Bước 3: Thực thi truy vấn, sắp xếp theo mã nhân viên tăng dần
        var items = await query.OrderBy(x => x.Employee.EmployeeCode).ToListAsync(ct);

        // Bước 4: Ánh xạ từng nhân viên sang DTO và ký Presigned URL ảnh đại diện (nếu có)
        var results = new List<EmployeeResponse>(items.Count);

        foreach (var item in items)
        {
            results.Add(await MapEmployeeResponseAsync(
                item.Employee,
                item.DepartmentCode,
                item.Employee.BiometricVectors.Count,
                ct));
        }

        return results;
    }

    /// <summary>
    /// Tra cứu thông tin chi tiết của một nhân viên theo khóa chính ID (kèm mã phòng ban, số mẫu khuôn mặt và URL ảnh đại diện).
    /// </summary>
    public async Task<Result<EmployeeResponse>> GetEmployeeByIdAsync(Guid id, CancellationToken ct = default)
    {
        // Bước 1: Tìm nhân viên kèm danh sách vector sinh trắc học liên quan
        var employee = await dbContext.Employees
            .Include(e => e.BiometricVectors)
            .FirstOrDefaultAsync(e => e.Id == id, ct);

        if (employee is null)
        {
            return Result.Failure<EmployeeResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên."));
        }

        // Bước 2: Lấy mã phòng ban tương ứng của nhân viên
        var department = await dbContext.Departments
            .FirstOrDefaultAsync(d => d.Id == employee.DepartmentId, ct);

        // Bước 3: Ánh xạ sang EmployeeResponse (kèm Presigned URL ảnh đại diện)
        return Result.Success(await MapEmployeeResponseAsync(
            employee,
            department?.DepartmentCode ?? string.Empty,
            employee.BiometricVectors.Count,
            ct));
    }

    /// <summary>
    /// Cập nhật thông tin hồ sơ nhân viên (họ tên, email, SĐT, phòng ban, ca mặc định, Telegram Chat ID và trạng thái hoạt động).
    /// </summary>
    public async Task<Result<EmployeeResponse>> UpdateEmployeeAsync(
        Guid id,
        UpdateEmployeeRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm nhân viên cần cập nhật (Include BiometricVectors để trả về đúng số lượng mẫu sau khi sửa)
        var employee = await dbContext.Employees
            .Include(e => e.BiometricVectors)
            .FirstOrDefaultAsync(e => e.Id == id, ct);
        if (employee is null)
        {
            return Result.Failure<EmployeeResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên."));
        }

        // Bước 2: Kiểm tra phòng ban mới có tồn tại hợp lệ hay không
        var department = await dbContext.Departments
            .FirstOrDefaultAsync(d => d.Id == request.DepartmentId, ct);
        if (department is null)
        {
            return Result.Failure<EmployeeResponse>(
                new Error("DEPARTMENT_NOT_FOUND", "Không tìm thấy phòng ban được chọn."));
        }

        // Bước 3: Ghi đè các trường thông tin cơ bản sau khi cắt khoảng trắng thừa
        employee.FullName = request.FullName.Trim();
        employee.Email = request.Email?.Trim();
        employee.PhoneNumber = request.PhoneNumber?.Trim();
        employee.DepartmentId = request.DepartmentId;
        employee.DefaultShiftId = request.DefaultShiftId;

        // Bước 4: Xử lý cập nhật TelegramChatId theo quy ước:
        // - request.TelegramChatId == null: giữ nguyên giá trị cũ (không sửa)
        // - request.TelegramChatId == "" (chuỗi rỗng): chủ động xóa liên kết Telegram (gán null)
        // - Có giá trị hợp lệ: lưu giá trị đã trim
        if (request.TelegramChatId is not null)
        {
            var chatId = request.TelegramChatId.Trim();
            employee.TelegramChatId = chatId.Length == 0 ? null : chatId;
        }

        // Bước 5: Chỉ thay đổi trạng thái hoạt động nếu client có truyền trường IsActive
        if (request.IsActive.HasValue)
        {
            employee.IsActive = request.IsActive.Value;
        }

        // Bước 6: Cập nhật mốc thời gian chỉnh sửa (UTC) và lưu xuống DB
        employee.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct);

        return Result.Success(await MapEmployeeResponseAsync(
            employee,
            department.DepartmentCode,
            employee.BiometricVectors.Count,
            ct));
    }

    /// <summary>
    /// Ngưng hoạt động (xóa mềm - Soft Delete) nhân viên bằng cách đặt <c>IsActive = false</c>.
    /// Nhân viên sẽ không còn được nhận diện chấm công nhưng toàn bộ lịch sử công và báo cáo cũ vẫn được bảo toàn.
    /// </summary>
    public async Task<Result> DeactivateEmployeeAsync(Guid id, CancellationToken ct = default)
    {
        // Tìm nhân viên theo ID; báo lỗi nếu không tồn tại
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (employee is null)
        {
            return Result.Failure(new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên."));
        }

        // Đánh dấu ngưng hoạt động và lưu dấu thời gian cập nhật
        employee.IsActive = false;
        employee.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct);
        return Result.Success();
    }

    /// <summary>
    /// Kích hoạt lại nhân viên đã từng bị ngưng hoạt động (<c>IsActive = true</c>) để tiếp tục nhận diện và chấm công.
    /// </summary>
    public async Task<Result> ReactivateEmployeeAsync(Guid id, CancellationToken ct = default)
    {
        // Tìm nhân viên theo ID; báo lỗi nếu không tồn tại
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (employee is null)
        {
            return Result.Failure(new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên."));
        }

        // Bật lại trạng thái hoạt động và lưu thay đổi
        employee.IsActive = true;
        employee.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct);
        return Result.Success();
    }

    /// <summary>
    /// Xóa vĩnh viễn (Hard Delete) hồ sơ nhân viên cùng toàn bộ vector khuôn mặt liên quan khỏi DB Biometrics.
    /// Thường dùng khi dọn dữ liệu thử nghiệm hoặc xóa hồ sơ nhập nhầm.
    /// </summary>
    public async Task<Result> DeleteEmployeePermanentlyAsync(Guid id, CancellationToken ct = default)
    {
        // Bước 1: Nạp nhân viên kèm toàn bộ các bản ghi vector sinh trắc học con
        var employee = await dbContext.Employees
            .Include(e => e.BiometricVectors)
            .FirstOrDefaultAsync(e => e.Id == id, ct);
        if (employee is null)
        {
            return Result.Failure(new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên."));
        }

        // Bước 2: Xóa toàn bộ vector sinh trắc học thuộc nhân viên này trước để đảm bảo ràng buộc khóa ngoại
        if (employee.BiometricVectors.Count > 0)
        {
            dbContext.BiometricVectors.RemoveRange(employee.BiometricVectors);
        }

        // Bước 3: Xóa bản ghi nhân viên và xác nhận transaction xuống DB
        dbContext.Employees.Remove(employee);
        await dbContext.SaveChangesAsync(ct);
        return Result.Success();
    }

    /// <summary>
    /// Tải ảnh đại diện (avatar) của nhân viên lên Object Storage (Cloudflare R2 / MinIO),
    /// lưu lại khóa đối tượng (AvatarObjectKey) vào DB và trả về bộ Presigned URL (xem & tải lên).
    /// </summary>
    public async Task<Result<BiometricMediaUploadResponse>> UploadEmployeeAvatarAsync(
        Guid employeeId,
        Stream fileStream,
        string contentType,
        CancellationToken ct = default)
    {
        // Bước 1: Xác minh nhân viên tồn tại
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
        {
            return Result.Failure<BiometricMediaUploadResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy nhân viên để cập nhật ảnh đại diện."));
        }

        // Bước 2: Tạo đường dẫn lưu trữ cố định theo mã nhân viên (ghi đè khi đổi avatar) và đẩy stream lên R2/MinIO
        var objectKey = $"biometrics/{employee.EmployeeCode.ToLowerInvariant()}/avatar.jpg";
        var savedKey = await objectStorage.UploadFileAsync(objectKey, fileStream, contentType, ct);

        // Bước 3: Lưu khóa objectKey vào hồ sơ nhân viên trong DB
        employee.AvatarObjectKey = savedKey;
        await dbContext.SaveChangesAsync(ct);

        // Bước 4: Cấp Presigned URL tạm thời (15 phút) để Frontend hiển thị ngay ảnh vừa upload
        var viewUrl = await objectStorage.GetPresignedUrlAsync(savedKey, DefaultPresignedExpiryMinutes, ct);
        var uploadUrl = await objectStorage.GetPresignedUploadUrlAsync(savedKey, contentType, DefaultPresignedExpiryMinutes, ct);

        return Result.Success(new BiometricMediaUploadResponse(
            employee.Id,
            employee.EmployeeCode,
            savedKey,
            viewUrl,
            uploadUrl,
            DefaultPresignedExpiryMinutes));
    }

    /// <summary>
    /// Tải ảnh mẫu khuôn mặt theo góc chụp (ví dụ: FRONTAL, LEFT, RIGHT) lên Object Storage
    /// và trả về khóa lưu trữ cùng Presigned URL để gắn vào bước đăng ký vector sau đó.
    /// </summary>
    public async Task<Result<BiometricMediaUploadResponse>> UploadBiometricSampleImageAsync(
        Guid employeeId,
        string poseLabel,
        Stream fileStream,
        string contentType,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra nhân viên có tồn tại trong DB hay không
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
        {
            return Result.Failure<BiometricMediaUploadResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy nhân viên để tải ảnh mẫu khuôn mặt."));
        }

        // Bước 2: Chuẩn hóa nhãn góc mặt về chữ thường (mặc định "frontal" nếu rỗng)
        var normalizedPose = string.IsNullOrWhiteSpace(poseLabel)
            ? "frontal"
            : poseLabel.Trim().ToLowerInvariant();

        // Bước 3: Đặt tên file kèm timestamp UTC để không ghi đè các ảnh mẫu đã chụp trước đó, sau đó upload lên Storage
        var objectKey = $"biometrics/{employee.EmployeeCode.ToLowerInvariant()}/samples/{normalizedPose}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.jpg";
        var savedKey = await objectStorage.UploadFileAsync(objectKey, fileStream, contentType, ct);

        // Bước 4: Ký Presigned URL (GET để xem và PUT để ghi) có hiệu lực 15 phút
        var viewUrl = await objectStorage.GetPresignedUrlAsync(savedKey, DefaultPresignedExpiryMinutes, ct);
        var uploadUrl = await objectStorage.GetPresignedUploadUrlAsync(savedKey, contentType, DefaultPresignedExpiryMinutes, ct);

        return Result.Success(new BiometricMediaUploadResponse(
            employee.Id,
            employee.EmployeeCode,
            savedKey,
            viewUrl,
            uploadUrl,
            DefaultPresignedExpiryMinutes));
    }

    /// <summary>
    /// Cấp sẵn Presigned PUT/GET URL để client (Web/AI) tải ảnh mẫu khuôn mặt trực tiếp lên Object Storage
    /// mà không cần truyền file nhị phân đi qua Backend (giảm tải băng thông máy chủ API).
    /// </summary>
    public async Task<Result<BiometricMediaUploadResponse>> GetBiometricPresignedUploadUrlAsync(
        Guid employeeId,
        string poseLabel = "FRONTAL",
        string contentType = "image/jpeg",
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra nhân viên tồn tại
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
        {
            return Result.Failure<BiometricMediaUploadResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy nhân viên để cấp Presigned URL."));
        }

        // Bước 2: Chuẩn hóa góc mặt và sinh objectKey duy nhất theo timestamp UTC
        var normalizedPose = string.IsNullOrWhiteSpace(poseLabel)
            ? "frontal"
            : poseLabel.Trim().ToLowerInvariant();

        var objectKey = $"biometrics/{employee.EmployeeCode.ToLowerInvariant()}/samples/{normalizedPose}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.jpg";

        // Bước 3: Sinh cặp URL tạm thời (viewUrl để đọc, uploadUrl để client PUT trực tiếp lên R2/MinIO)
        var viewUrl = await objectStorage.GetPresignedUrlAsync(objectKey, DefaultPresignedExpiryMinutes, ct);
        var uploadUrl = await objectStorage.GetPresignedUploadUrlAsync(objectKey, contentType, DefaultPresignedExpiryMinutes, ct);

        return Result.Success(new BiometricMediaUploadResponse(
            employee.Id,
            employee.EmployeeCode,
            objectKey,
            viewUrl,
            uploadUrl,
            DefaultPresignedExpiryMinutes));
    }

    /// <summary>
    /// Đăng ký một vector đặc trưng khuôn mặt 512 chiều (từ mô hình InsightFace/ArcFace) cho nhân viên.
    /// Kiểm tra chất lượng ảnh (FR-BIO-03), chống đăng ký trùng khuôn mặt với nhân sự khác bằng Cosine Similarity (FR-BIO-05),
    /// sau đó lưu vector vào DB và trả về kèm Presigned URL ảnh mẫu.
    /// </summary>
    public async Task<Result<BiometricVectorResponse>> RegisterBiometricSampleAsync(
        Guid employeeId,
        RegisterBiometricVectorRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Xác minh nhân viên tồn tại trong hệ thống
        var employee = await dbContext.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
        {
            return Result.Failure<BiometricVectorResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy nhân viên để đăng ký mẫu khuôn mặt."));
        }

        // Bước 2: Kiểm tra mảng vector đặc trưng đầu vào không rỗng
        if (request.EmbeddingVector is null || request.EmbeddingVector.Length == 0)
        {
            return Result.Failure<BiometricVectorResponse>(
                new Error("INVALID_VECTOR", "Vector đặc trưng khuôn mặt không được để trống."));
        }

        // Bước 3: Kiểm tra chất lượng độ nét ảnh (FR-BIO-03: QualityScore >= BiometricMath.MinQualityScore = 100)
        if (request.QualityScore < BiometricMath.MinQualityScore)
        {
            return Result.Failure<BiometricVectorResponse>(
                new Error("LOW_QUALITY_IMAGE", $"Ảnh bị mờ nhòe (Điểm chất lượng {request.QualityScore:F1} < {BiometricMath.MinQualityScore}). Vui lòng chụp lại."));
        }

        // Bước 4: Truy vấn toàn bộ vector của các nhân viên KHÁC đang hoạt động để kiểm tra trùng lặp khuôn mặt (FR-BIO-05)
        var otherVectors = await (from v in dbContext.BiometricVectors
                                  join e in dbContext.Employees on v.EmployeeId equals e.Id
                                  where v.EmployeeId != employeeId && e.IsActive
                                  select new { v.EmbeddingVector, e.EmployeeCode, e.FullName })
                                 .ToListAsync(ct);

        // Bước 5: Duyệt từng vector của nhân viên khác; nếu Cosine Similarity > ngưỡng DuplicateThreshold (0.85) thì từ chối
        foreach (var other in otherVectors)
        {
            // Tính độ tương đồng Cosine giữa vector mới đăng ký và từng vector hiện có trong DB
            var similarity = BiometricMath.CosineSimilarity(request.EmbeddingVector, other.EmbeddingVector);
            if (similarity > BiometricMath.DuplicateThreshold)
            {
                return Result.Failure<BiometricVectorResponse>(
                    new Error(
                        "DUPLICATE_BIOMETRIC",
                        $"Khuôn mặt này bị trùng với nhân viên '{other.FullName}' (Mã: {other.EmployeeCode}, độ giống: {similarity * 100:F1}%)."));
            }
        }

        // Bước 6: Chuẩn hóa nhãn góc mặt (mặc định FRONTAL nếu client không truyền)
        var normalizedPose = string.IsNullOrWhiteSpace(request.PoseLabel)
            ? "FRONTAL"
            : request.PoseLabel.Trim().ToUpperInvariant();

        // Bước 7: Xác định khóa đối tượng ảnh mẫu trên R2/MinIO (ưu tiên key thật đã upload từ bước trước)
        var sampleKey = string.IsNullOrWhiteSpace(request.SampleImageKey)
            ? $"biometrics/{employee.EmployeeCode.ToLowerInvariant()}/samples/{normalizedPose.ToLowerInvariant()}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.jpg"
            : request.SampleImageKey.Trim();

        // Bước 8: Tạo entity BiometricVector và lưu vào DB
        var biometricVector = new BiometricVector
        {
            EmployeeId = employeeId,
            EmbeddingVector = request.EmbeddingVector,
            SampleImageKey = sampleKey,
            QualityScore = request.QualityScore,
            PoseLabel = normalizedPose
        };

        dbContext.BiometricVectors.Add(biometricVector);
        await dbContext.SaveChangesAsync(ct);

        // Bước 9: Tạo Presigned URL để Frontend hiển thị ngay ảnh mẫu vừa đăng ký thành công
        string? samplePresignedUrl = null;
        if (!string.IsNullOrWhiteSpace(biometricVector.SampleImageKey))
        {
            samplePresignedUrl = await objectStorage.GetPresignedUrlAsync(
                biometricVector.SampleImageKey,
                DefaultPresignedExpiryMinutes,
                ct);
        }

        return Result.Success(new BiometricVectorResponse(
            biometricVector.Id,
            biometricVector.EmployeeId,
            biometricVector.SampleImageKey,
            biometricVector.QualityScore,
            biometricVector.PoseLabel,
            biometricVector.EmbeddingVector.Length,
            biometricVector.CreatedAt,
            samplePresignedUrl));
    }

    /// <summary>
    /// Nhận diện khuôn mặt 1:N từ vector đặc trưng 512 chiều do AI Worker gửi lên.
    /// Tính Cosine Similarity với toàn bộ mẫu của nhân viên đang hoạt động, chọn ứng viên điểm cao nhất
    /// và đối chiếu với ngưỡng nhận diện (<see cref="BiometricMath.MatchThreshold"/>) để kết luận danh tính hoặc "UNKNOWN".
    /// </summary>
    public async Task<Result<IdentifyFaceResponse>> IdentifyByVectorAsync(
        IdentifyFaceRequest request,
        CancellationToken ct = default)
    {
        // Lấy vector truy vấn hiệu lực từ request (hỗ trợ các định dạng đầu vào khác nhau) và kiểm tra rỗng
        var queryVector = request.EffectiveVector;
        if (queryVector.Length == 0)
        {
            return Result.Failure<IdentifyFaceResponse>(
                new Error("INVALID_VECTOR", "Vector truy vấn không hợp lệ."));
        }

        // Bước 1: Lấy toàn bộ vector của nhân viên đang hoạt động (IsActive = true) để đối chiếu 1:N
        var candidates = await (from v in dbContext.BiometricVectors
                                join e in dbContext.Employees on v.EmployeeId equals e.Id
                                where e.IsActive
                                select new { e.Id, e.EmployeeCode, e.FullName, v.EmbeddingVector })
                               .ToListAsync(ct);

        // Bước 2: Tìm ứng viên có Cosine Similarity cao nhất (khởi tạo maxSimilarity = -1.0f vì miền giá trị Cosine là [-1, 1])
        float maxSimilarity = -1.0f;
        Guid? matchedEmpId = null;
        string? matchedCode = null;
        string? matchedName = null;

        foreach (var candidate in candidates)
        {
            var sim = BiometricMath.CosineSimilarity(queryVector, candidate.EmbeddingVector);
            if (sim > maxSimilarity)
            {
                maxSimilarity = sim;
                matchedEmpId = candidate.Id;
                matchedCode = candidate.EmployeeCode;
                matchedName = candidate.FullName;
            }
        }

        // Bước 3: So sánh điểm cao nhất với ngưỡng nhận diện (mặc định BiometricMath.MatchThreshold = 0.70); đạt ngưỡng mới kết luận khớp
        var matchThreshold = request.Threshold ?? BiometricMath.MatchThreshold;
        if (maxSimilarity >= matchThreshold && matchedEmpId.HasValue)
        {
            return Result.Success(new IdentifyFaceResponse(
                true,
                matchedEmpId,
                matchedCode,
                matchedName,
                maxSimilarity,
                matchedCode!));
        }

        // Không đạt ngưỡng nhận diện: trả về nhãn "UNKNOWN" (chặn điểm âm về 0 để hiển thị thân thiện)
        return Result.Success(new IdentifyFaceResponse(
            false,
            null,
            null,
            null,
            Math.Max(0f, maxSimilarity),
            "UNKNOWN"));
    }

    /// <summary>
    /// Lấy danh sách toàn bộ ảnh mẫu và vector sinh trắc học đã đăng ký của một nhân viên,
    /// sắp xếp mới nhất trước và đính kèm Presigned URL cho từng ảnh mẫu.
    /// </summary>
    public async Task<Result<IReadOnlyList<BiometricVectorResponse>>> GetEmployeeBiometricSamplesAsync(
        Guid employeeId,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra nhân viên có tồn tại không trước khi truy vấn danh sách mẫu
        var exists = await dbContext.Employees.AnyAsync(e => e.Id == employeeId, ct);
        if (!exists)
        {
            return Result.Failure<IReadOnlyList<BiometricVectorResponse>>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên trong hệ thống."));
        }

        // Bước 2: Đọc danh sách vector không theo dõi thay đổi (AsNoTracking để tối ưu hiệu năng đọc), mới nhất lên đầu
        var vectors = await dbContext.BiometricVectors
            .AsNoTracking()
            .Where(v => v.EmployeeId == employeeId)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync(ct);

        // Bước 3: Ký Presigned URL cho từng ảnh mẫu đã lưu trên R2/MinIO và đóng gói thành danh sách DTO
        var responses = new List<BiometricVectorResponse>(vectors.Count);
        foreach (var v in vectors)
        {
            string? sampleUrl = null;
            if (!string.IsNullOrWhiteSpace(v.SampleImageKey))
            {
                sampleUrl = await objectStorage.GetPresignedUrlAsync(
                    v.SampleImageKey,
                    DefaultPresignedExpiryMinutes,
                    ct);
            }

            responses.Add(new BiometricVectorResponse(
                v.Id,
                v.EmployeeId,
                v.SampleImageKey,
                v.QualityScore,
                v.PoseLabel,
                v.EmbeddingVector.Length,
                v.CreatedAt,
                sampleUrl));
        }

        return Result.Success<IReadOnlyList<BiometricVectorResponse>>(responses);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="Employee"/> sang DTO <see cref="EmployeeResponse"/>
    /// đồng thời tự động sinh Presigned URL cho ảnh đại diện nếu nhân viên đã có <c>AvatarObjectKey</c>.
    /// </summary>
    private async Task<EmployeeResponse> MapEmployeeResponseAsync(
        Employee employee,
        string departmentCode,
        int vectorCount,
        CancellationToken ct)
    {
        // Chỉ gọi Object Storage ký Presigned URL khi nhân viên thực sự có ảnh đại diện
        string? avatarUrl = null;
        if (!string.IsNullOrWhiteSpace(employee.AvatarObjectKey))
        {
            avatarUrl = await objectStorage.GetPresignedUrlAsync(
                employee.AvatarObjectKey,
                DefaultPresignedExpiryMinutes,
                ct);
        }

        return new EmployeeResponse(
            employee.Id,
            employee.EmployeeCode,
            employee.FullName,
            employee.Email,
            employee.PhoneNumber,
            employee.DepartmentId,
            departmentCode,
            employee.DefaultShiftId,
            employee.AvatarObjectKey,
            employee.IsActive,
            vectorCount,
            employee.CreatedAt,
            avatarUrl,
            employee.TelegramChatId);
    }
}
