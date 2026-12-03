using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.SharedKernel.Contracts;

namespace SmartOffice.Modules.Biometrics.Application.Services;

/// <summary>
/// PHƯƠNG THỨC GIAO TIẾP 2 (Thực thi Contract Interface):
/// Module Biometrics viết phần ruột cho IEmployeeLookupContract (đặt tại SharedKernel)
/// để các Module khác như Attendance, Occupancy, Security hỏi thông tin nhân viên mà không vi phạm cô lập Module.
/// </summary>
public sealed class BiometricsEmployeeLookupService(BiometricsDbContext dbContext) : IEmployeeLookupContract
{
    /// <summary>Tra cứu thông tin nhân viên kèm mã phòng ban theo EmployeeId.</summary>
    public async Task<EmployeeContractDto?> GetByIdAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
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

    /// <summary>Tra cứu thông tin nhân viên theo mã nhân viên (chuẩn hóa chữ hoa).</summary>
    public async Task<EmployeeContractDto?> GetByCodeAsync(string employeeCode, CancellationToken cancellationToken = default)
    {
        var normalized = employeeCode.Trim().ToUpperInvariant();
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

    /// <summary>Lấy danh sách toàn bộ nhân viên đang hoạt động, sắp xếp theo mã nhân viên.</summary>
    public async Task<IReadOnlyList<EmployeeContractDto>> GetAllActiveAsync(CancellationToken cancellationToken = default)
    {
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

    /// <summary>Lấy Telegram Chat ID của nhân viên đang hoạt động để gửi thông báo trực tiếp.</summary>
    public async Task<string?> GetTelegramChatIdAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        return await dbContext.Employees
            .Where(e => e.Id == employeeId && e.IsActive)
            .Select(e => e.TelegramChatId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Lấy địa chỉ email của nhân viên đang hoạt động để gửi cảnh báo nghiệp vụ.</summary>
    public async Task<string?> GetEmailAsync(Guid employeeId, CancellationToken cancellationToken = default)
    {
        return await dbContext.Employees
            .Where(e => e.Id == employeeId && e.IsActive)
            .Select(e => e.Email)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
