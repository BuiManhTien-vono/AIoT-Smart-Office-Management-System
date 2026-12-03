using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Security.Application.DTOs;
using SmartOffice.Modules.Security.Domain;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Contracts;

namespace SmartOffice.Modules.Security.Application.Services;

/// <summary>
/// Dịch vụ quản lý đăng ký làm thêm ngoài giờ (Overtime - US-SEC-01 / W2-6) thuộc Module Security:
/// - Cho phép tạo và phê duyệt đơn đăng ký OT (hỗ trợ cả ca OT trong ngày và ca vắt qua nửa đêm khi EndTime &lt; StartTime).
/// - Khi duyệt đơn OT (APPROVED), tự động đóng các sự cố "hiện diện ngoài giờ chưa có OT" đang mở của nhân viên trong ngày đó.
/// - Triển khai hợp đồng <see cref="IOvertimeLookupContract"/> để cây quyết định Night Guard kiểm tra quyền ở lại ngoài giờ.
/// Dependencies:
/// - <paramref name="dbContext"/>: Truy cập bảng OtRegistrations và SecurityIncidents trong schema Security.
/// - <paramref name="employeeLookup"/>: Hợp đồng tra cứu thông tin nhân viên từ module Biometrics.
/// </summary>
public sealed class OtService(
    SecurityDbContext dbContext,
    IEmployeeLookupContract employeeLookup) : IOtService, IOvertimeLookupContract
{
    /// <summary>Tập hợp các trạng thái phê duyệt hợp lệ cho một đơn đăng ký OT (không phân biệt hoa/thường).</summary>
    public static readonly HashSet<string> AllowedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PENDING",
        "APPROVED",
        "REJECTED"
    };

    /// <summary>Múi giờ văn phòng (Việt Nam, UTC+7) dùng để diễn giải ngày/giờ đăng ký OT.</summary>
    public static readonly TimeSpan OfficeUtcOffset = TimeSpan.FromHours(7);

    /// <summary>Thời gian ân hạn (phút) sau giờ kết thúc OT để nhân viên thu dọn và rời văn phòng mà không bị báo động.</summary>
    public const int OtEndGraceMinutes = 20;

    /// <summary>
    /// Kiểm tra thời điểm (đã quy đổi sang giờ địa phương VN) có nằm trong khung hợp lệ [StartTime, EndTime + ân hạn] của đơn OT hay không.
    /// Hỗ trợ cả ca OT trong ngày lẫn ca vắt qua nửa đêm bằng cách quy đổi tất cả về số phút tính từ 00:00 ngày OtDate.
    /// </summary>
    internal static bool IsWithinOtWindow(OtRegistration reg, DateOnly checkDate, TimeOnly checkTime)
    {
        // Bước 1: Tính chênh lệch số ngày giữa ngày kiểm tra và ngày đăng ký OT.
        // Chỉ hợp lệ khi dayOffset = 0 (cùng ngày OtDate) hoặc dayOffset = 1 (ngày hôm sau đối với ca OT vắt qua nửa đêm).
        int dayOffset = checkDate.DayNumber - reg.OtDate.DayNumber;
        if (dayOffset is < 0 or > 1)
        {
            return false;
        }

        // Bước 2: Quy đổi toàn bộ mốc thời gian về số phút tính từ 00:00 của ngày OtDate (1 ngày = 1440 phút)
        int checkMinute = dayOffset * 1440 + (int)checkTime.ToTimeSpan().TotalMinutes;
        int startMinute = (int)reg.StartTime.ToTimeSpan().TotalMinutes;
        int endMinute = (int)reg.EndTime.ToTimeSpan().TotalMinutes;

        // Nếu EndTime < StartTime nghĩa là ca OT kéo dài qua 00:00 sang ngày hôm sau -> cộng thêm 1440 phút (24 giờ)
        if (reg.EndTime < reg.StartTime)
        {
            endMinute += 1440; // Ca qua đêm: cộng thêm 24 giờ cho giờ kết thúc
        }

        // Bước 3: Hợp lệ nếu thời điểm hiện tại nằm trong đoạn [StartTime, EndTime + OtEndGraceMinutes]
        return checkMinute >= startMinute && checkMinute <= endMinute + OtEndGraceMinutes;
    }

    /// <summary>
    /// Tạo mới một đơn đăng ký làm thêm giờ (OT) cho nhân viên đang hoạt động (trạng thái mặc định là PENDING).
    /// </summary>
    public async Task<Result<OtRegistrationResponse>> CreateOtRegistrationAsync(
        CreateOtRegistrationRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra khung giờ hợp lệ (giờ bắt đầu và giờ kết thúc không được trùng nhau; cho phép EndTime < StartTime nếu làm qua đêm)
        if (request.StartTime == request.EndTime)
        {
            return Result.Failure<OtRegistrationResponse>(
                new Error("INVALID_OT_TIME_WINDOW", "Giờ bắt đầu và giờ kết thúc đăng ký OT không được trùng nhau."));
        }

        // Bước 2: Chuẩn hóa và kiểm tra trạng thái phê duyệt ban đầu (mặc định PENDING nếu client không truyền)
        var status = string.IsNullOrWhiteSpace(request.ApprovalStatus)
            ? "PENDING"
            : request.ApprovalStatus.Trim().ToUpperInvariant();

        if (!AllowedStatuses.Contains(status))
        {
            return Result.Failure<OtRegistrationResponse>(
                new Error("INVALID_APPROVAL_STATUS", $"Trạng thái phê duyệt '{status}' không hợp lệ (chấp nhận PENDING, APPROVED, REJECTED)."));
        }

        // Bước 3: Xác minh nhân viên tồn tại và vẫn đang hoạt động qua hợp đồng IEmployeeLookupContract
        var employee = await employeeLookup.GetByIdAsync(request.EmployeeId, ct);
        if (employee is null || !employee.IsActive)
        {
            return Result.Failure<OtRegistrationResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Nhân viên đăng ký làm thêm giờ không tồn tại hoặc đã nghỉ việc."));
        }

        // Bước 4: Khởi tạo bản ghi OtRegistration và lưu xuống DB
        var ot = new OtRegistration
        {
            EmployeeId = employee.EmployeeId,
            EmployeeCode = employee.EmployeeCode,
            OtDate = request.OtDate,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            Reason = request.Reason?.Trim(),
            ProjectName = request.ProjectName?.Trim(),
            ApprovalStatus = status,
            ApprovedByUserId = request.ApprovedByUserId
        };


        dbContext.OtRegistrations.Add(ot);
        await dbContext.SaveChangesAsync(ct);

        // Bước 5: Ánh xạ sang DTO trả về (tự tính cờ IsOvernight và số giờ ước tính)
        return Result.Success(MapResponse(ot, employee.FullName));
    }

    /// <summary>
    /// Cập nhật trạng thái phê duyệt đơn OT (PENDING / APPROVED / REJECTED).
    /// Đặc biệt: nếu duyệt APPROVED, hệ thống tự động đóng các sự cố "hiện diện ngoài giờ" (OPEN) của nhân viên trong ngày OT đó.
    /// </summary>
    public async Task<Result<OtRegistrationResponse>> UpdateApprovalStatusAsync(
        Guid id,
        UpdateOtApprovalRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra trạng thái phê duyệt gửi lên có thuộc danh sách AllowedStatuses hay không
        if (string.IsNullOrWhiteSpace(request.ApprovalStatus) ||
            !AllowedStatuses.Contains(request.ApprovalStatus.Trim()))
        {
            return Result.Failure<OtRegistrationResponse>(
                new Error("INVALID_APPROVAL_STATUS", $"Trạng thái phê duyệt '{request.ApprovalStatus}' không hợp lệ."));
        }

        // Bước 2: Tìm bản ghi đơn OT cần cập nhật theo ID
        var ot = await dbContext.OtRegistrations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (ot is null)
        {
            return Result.Failure<OtRegistrationResponse>(
                new Error("OT_REGISTRATION_NOT_FOUND", "Không tìm thấy bản ghi đăng ký làm thêm giờ."));
        }

        // Bước 3: Cập nhật trạng thái duyệt, người duyệt và lý do (nếu có bổ sung)
        ot.ApprovalStatus = request.ApprovalStatus.Trim().ToUpperInvariant();
        if (request.ApprovedByUserId.HasValue)
        {
            ot.ApprovedByUserId = request.ApprovedByUserId;
        }

        if (!string.IsNullOrWhiteSpace(request.Reason))
        {
            ot.Reason = request.Reason.Trim();
        }

        // Bước 4: Nghiệp vụ đồng bộ sự cố an ninh:
        // Nếu đơn OT được phê duyệt (APPROVED), tìm các sự cố UNREGISTERED_AFTER_HOURS_PRESENCE đang OPEN của nhân viên này
        // trong đúng ngày OtDate (theo giờ VN UTC+7) và tự động hạ xuống Mức 1 + đóng biên bản (ACKNOWLEDGED).
        if (ot.ApprovalStatus == "APPROVED")
        {
            var openIncidents = await dbContext.SecurityIncidents
                .Where(x => x.DetectedEmployeeId == ot.EmployeeId &&
                            x.IncidentType == SecurityIncidentService.TypeUnregisteredAfterHours &&
                            x.TicketStatus == SecurityIncidentService.TicketOpen)
                .ToListAsync(ct);

            foreach (var inc in openIncidents)
            {
                var incDate = DateOnly.FromDateTime(inc.DetectedAt.ToOffset(OfficeUtcOffset).DateTime);
                if (incDate == ot.OtDate)
                {
                    inc.TicketStatus = SecurityIncidentService.TicketAcknowledged;
                    inc.AlertLevel = SecurityIncidentService.AlertLevel1ApprovedOt;
                    inc.Severity = SecurityIncidentService.SeverityLow;
                    inc.ResolutionNote = $"Tự động đóng sự cố: ca làm thêm ngày {ot.OtDate:dd/MM/yyyy} ({ot.StartTime:HH\\:mm} - {ot.EndTime:HH\\:mm}) đã được phê duyệt.";
                    inc.ResolvedAt = DateTimeOffset.UtcNow;
                    inc.ResolvedByUserId = request.ApprovedByUserId;
                }
            }
        }

        // Bước 5: Lưu toàn bộ thay đổi (đơn OT + các sự cố được đóng tự động) trong cùng một SaveChanges
        await dbContext.SaveChangesAsync(ct);

        // Bước 6: Tra cứu tên nhân viên để trả về DTO đầy đủ
        var emp = await employeeLookup.GetByIdAsync(ot.EmployeeId, ct);
        return Result.Success(MapResponse(ot, emp?.FullName ?? ot.EmployeeCode));
    }

    /// <summary>
    /// Lấy danh sách các đơn đăng ký OT (hỗ trợ lọc tùy chọn theo ngày OT hoặc theo nhân viên),
    /// sắp xếp ngày mới nhất lên đầu và tăng dần theo giờ bắt đầu.
    /// </summary>
    public async Task<IReadOnlyList<OtRegistrationResponse>> GetOtRegistrationsAsync(
        DateOnly? otDate = null,
        Guid? employeeId = null,
        CancellationToken ct = default)
    {
        // Bước 1: Xây dựng truy vấn động theo các bộ lọc tùy chọn
        var query = dbContext.OtRegistrations.AsQueryable();
        if (otDate.HasValue)
        {
            query = query.Where(x => x.OtDate == otDate.Value);
        }

        if (employeeId.HasValue)
        {
            query = query.Where(x => x.EmployeeId == employeeId.Value);
        }

        // Bước 2: Sắp xếp ngày OT giảm dần, giờ bắt đầu tăng dần và thực thi truy vấn
        var items = await query
            .OrderByDescending(x => x.OtDate)
            .ThenBy(x => x.StartTime)
            .ToListAsync(ct);

        // Bước 3: Bổ sung họ tên nhân viên qua IEmployeeLookupContract và ánh xạ sang DTO
        var results = new List<OtRegistrationResponse>(items.Count);
        foreach (var item in items)
        {
            var emp = await employeeLookup.GetByIdAsync(item.EmployeeId, ct);
            results.Add(MapResponse(item, emp?.FullName ?? item.EmployeeCode));
        }

        return results;
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IOvertimeLookupContract"/>: kiểm tra tại thời điểm <paramref name="checkTimeUtc"/>
    /// nhân viên có đang nằm trong khung giờ của một đơn OT đã được phê duyệt (APPROVED) hay không.
    /// </summary>
    public async Task<OvertimeLookupResultDto> CheckApprovedOvertimeAsync(
        Guid employeeId,
        DateTimeOffset checkTimeUtc,
        CancellationToken ct = default)
    {
        // Bước 1: Quy đổi thời điểm UTC sang giờ văn phòng Việt Nam (UTC+7) vì đơn OT lưu theo giờ địa phương.
        // Lấy cả ngày hiện tại (checkDate) và ngày hôm trước (previousDate) để bao phủ trường hợp ca OT vắt qua nửa đêm.
        var localTime = checkTimeUtc.ToOffset(OfficeUtcOffset);
        var checkDate = DateOnly.FromDateTime(localTime.DateTime);
        var previousDate = checkDate.AddDays(-1);
        var checkTime = TimeOnly.FromDateTime(localTime.DateTime);

        // Bước 2: Truy vấn các đơn OT đã được APPROVED của nhân viên trong ngày hôm nay hoặc hôm qua
        var candidates = await dbContext.OtRegistrations
            .Where(x => x.EmployeeId == employeeId &&
                        x.ApprovalStatus == "APPROVED" &&
                        (x.OtDate == checkDate || x.OtDate == previousDate))
            .ToListAsync(ct);

        // Bước 3: Duyệt từng đơn ứng viên và kiểm tra bằng IsWithinOtWindow (đã tính cả ân hạn 20 phút)
        foreach (var reg in candidates)
        {
            if (IsWithinOtWindow(reg, checkDate, checkTime))
            {
                return new OvertimeLookupResultDto(
                    true,
                    reg.Id,
                    reg.EmployeeId,
                    reg.EmployeeCode,
                    reg.OtDate,
                    reg.StartTime,
                    reg.EndTime);
            }
        }

        // Không có đơn OT hợp lệ nào khớp thời điểm kiểm tra
        return new OvertimeLookupResultDto(
            false,
            null,
            employeeId,
            string.Empty,
            null,
            null,
            null);
    }

    /// <summary>
    /// Hàm hỗ trợ tính tổng số giờ làm thêm từ <paramref name="start"/> đến <paramref name="end"/>
    /// (nếu end &lt;= start nghĩa là ca qua đêm, tính bằng 24 giờ trừ đi khoảng chênh lệch ngược).
    /// </summary>
    private static double CalculateHours(TimeOnly start, TimeOnly end)
    {
        if (end > start)
        {
            return (end - start).TotalHours;
        }
        return 24 - (start - end).TotalHours;
    }

    /// <summary>
    /// Hàm hỗ trợ ánh xạ entity <see cref="OtRegistration"/> sang DTO <see cref="OtRegistrationResponse"/>,
    /// tự động tính cờ ca qua đêm (<c>IsOvernight</c>) và làm tròn số giờ OT đến 1 chữ số thập phân.
    /// </summary>
    private static OtRegistrationResponse MapResponse(OtRegistration ot, string fullName)
    {
        var hours = CalculateHours(ot.StartTime, ot.EndTime);
        return new OtRegistrationResponse(
            ot.Id,
            ot.EmployeeId,
            ot.EmployeeCode,
            fullName,
            ot.OtDate,
            ot.StartTime,
            ot.EndTime,
            IsOvernight: ot.EndTime < ot.StartTime,
            EstimatedHours: Math.Round(hours, 1),
            ot.ProjectName,
            ot.Reason,
            ot.ApprovalStatus,
            ot.ApprovedByUserId,
            ot.CreatedAt);
    }
}

