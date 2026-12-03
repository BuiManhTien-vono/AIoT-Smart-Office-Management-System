using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.SharedKernel.Contracts;

namespace SmartOffice.Modules.Biometrics.Application.Services;

/// <summary>
/// PHƯƠNG THỨC GIAO TIẾP 2 (Thực thi Contract Interface - IEmployeeLookupContract):
/// Module Biometrics triển khai interface đặt tại SharedKernel để các Module khác
/// (Attendance, Occupancy, Security, Notification) tra cứu thông tin nhân viên
/// mà không cần truy cập trực tiếp vào <see cref="BiometricsDbContext"/>, giữ đúng nguyên tắc cô lập Module.
/// </summary>
public sealed class BiometricsEmployeeLookupService(BiometricsDbContext dbContext) : IEmployeeLookupContract
{
    /// <summary>
    /// Tra cứu thông tin cơ bản của nhân viên (kèm mã phòng ban) theo khóa chính EmployeeId.
    /// Thường được các module Attendance / Security gọi sau khi có EmployeeId từ sự kiện hoặc request.
    /// </summary>
    public async Task<EmployeeContractDto?> GetByIdAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        // Thực hiện LEFT JOIN giữa bảng Employees và Departments để lấy mã phòng ban (DepartmentCode).
        // Nếu nhân viên chưa gán hoặc không tìm thấy phòng ban, gán giá trị dự phòng "DEPT".
        return await (
            from e in dbContext.Employees
            join d in dbContext.Departments on e.DepartmentId equals d.Id into deptJoin
            from dept in deptJoin.DefaultIfEmpty()
            where e.Id == employeeId
            select new EmployeeContractDto(
                e.Id,
                e.EmployeeCode,
                e.FullName,
                e.DepartmentId,
                e.DefaultShiftId,
                e.IsActive,
                dept != null ? dept.DepartmentCode : "DEPT")
        ).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Tra cứu thông tin nhân viên theo mã nhân viên (ví dụ: "NV001").
    /// Tự động chuẩn hóa cắt khoảng trắng và chuyển thành chữ hoa để tránh sai khác định dạng nhập liệu.
    /// </summary>
    public async Task<EmployeeContractDto?> GetByCodeAsync(string employeeCode, CancellationToken cancellationToken = default)
    {
        // Chuẩn hóa mã nhân viên (trim + UPPERCASE) trước khi so khớp chính xác trong DB
        var normalized = employeeCode.Trim().ToUpperInvariant();

        // LEFT JOIN với Departments tương tự GetByIdAsync và trả về DTO đầu tiên khớp mã
        return await (
            from e in dbContext.Employees
            join d in dbContext.Departments on e.DepartmentId equals d.Id into deptJoin
            from dept in deptJoin.DefaultIfEmpty()
            where e.EmployeeCode == normalized
            select new EmployeeContractDto(
                e.Id,
                e.EmployeeCode,
                e.FullName,
                e.DepartmentId,
                e.DefaultShiftId,
                e.IsActive,
                dept != null ? dept.DepartmentCode : "DEPT")
        ).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Lấy danh sách toàn bộ nhân viên đang hoạt động (IsActive = true), sắp xếp tăng dần theo mã nhân viên.
    /// Dùng cho các tác vụ quét hàng loạt như đánh dấu vắng mặt cuối ngày (Attendance) hoặc đồng bộ báo cáo.
    /// </summary>
    public async Task<IReadOnlyList<EmployeeContractDto>> GetAllActiveAsync(CancellationToken cancellationToken = default)
    {
        // Lọc chỉ những nhân viên chưa bị vô hiệu hóa (IsActive = true), LEFT JOIN lấy mã phòng ban
        return await (
            from e in dbContext.Employees
            join d in dbContext.Departments on e.DepartmentId equals d.Id into deptJoin
            from dept in deptJoin.DefaultIfEmpty()
            where e.IsActive
            orderby e.EmployeeCode
            select new EmployeeContractDto(
                e.Id,
                e.EmployeeCode,
                e.FullName,
                e.DepartmentId,
                e.DefaultShiftId,
                e.IsActive,
                dept != null ? dept.DepartmentCode : "DEPT")
        ).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Lấy Telegram Chat ID của nhân viên đang hoạt động để Notification Worker gửi cảnh báo cá nhân qua Telegram Bot.
    /// Trả về null nếu nhân viên không tồn tại, đã ngưng hoạt động hoặc chưa liên kết Telegram.
    /// </summary>
    public async Task<string?> GetTelegramChatIdAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        // Chỉ chọn duy nhất cột TelegramChatId (projection) để tối ưu truy vấn SQL
        return await dbContext.Employees
            .Where(e => e.Id == employeeId && e.IsActive)
            .Select(e => e.TelegramChatId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Lấy địa chỉ Email của nhân viên đang hoạt động để gửi thông báo nghiệp vụ qua kênh Email.
    /// Trả về null nếu nhân viên không tồn tại, đã ngưng hoạt động hoặc chưa khai báo email.
    /// </summary>
    public async Task<string?> GetEmailAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        // Chỉ chọn duy nhất cột Email (projection) thay vì tải toàn bộ entity Employee
        return await dbContext.Employees
            .Where(e => e.Id == employeeId && e.IsActive)
            .Select(e => e.Email)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
