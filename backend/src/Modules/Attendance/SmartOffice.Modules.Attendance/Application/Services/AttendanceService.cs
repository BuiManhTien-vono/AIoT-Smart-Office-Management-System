using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Attendance.Application.DTOs;
using SmartOffice.Modules.Attendance.Domain;
using SmartOffice.Modules.Attendance.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;
using SmartOffice.SharedKernel.Security;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.Modules.Attendance.Application.Services;

/// <summary>
/// Dịch vụ xử lý nghiệp vụ cốt lõi của Module 2 (Attendance - Chấm công, Ca làm việc &amp; Nghỉ phép):
/// - Quản lý Ca làm việc (<c>Shift</c>: giờ vào/ra, ân hạn đi muộn, khung giờ nghỉ trưa, ca mặc định).
/// - Tiếp nhận chấm công tự động từ Kiosk AI (<see cref="ProcessCheckInOutAsync"/>): kiểm tra độ tin cậy &gt;= 70%,
///   chống quét trùng 5 phút (Debounce 300s), tính đi muộn (LATE) / về sớm (EARLY_LEAVE) / đúng giờ (ON_TIME), có xét đơn nghỉ phép nửa buổi.
/// - Quản lý điều chỉnh công thủ công, tạo công bù, hủy công (VOID_ERRONEOUS / REVOKE_PENALTY) kèm ghi vết kiểm toán Audit Log &amp; khóa dữ liệu tuần cũ.
/// - Quản lý đơn nghỉ phép / công vụ và tự động dọn bản ghi chấm công bị trùng khung giờ nghỉ.
/// - Chốt vắng mặt cuối ngày (ABSENT) và cung cấp 2 hợp đồng liên module (<see cref="IWorkScheduleLookupContract"/>, <see cref="ILeaveLookupContract"/>).
/// - Phát các Integration Events (<c>AttendanceChecked</c>, <c>AttendanceLogAdjusted</c>, <c>AttendanceLogRemoved</c>, <c>AttendanceAbsentMarked</c>, <c>LeaveRequestCreated</c>) sang Reporting.
/// </summary>
public sealed class AttendanceService(
    AttendanceDbContext dbContext,
    IEmployeeLookupContract employeeLookup,
    IOvertimeLookupContract overtimeLookup,
    IObjectStorageService objectStorage,
    IInMemoryEventBus eventBus,
    IHolidayLookupContract? holidayLookup = null) : IAttendanceService, IWorkScheduleLookupContract, ILeaveLookupContract
{
    /// <summary>Cửa sổ chống quét trùng lặp tại cổng Kiosk (300 giây = 5 phút).</summary>
    public const int DebounceWindowSeconds = 300; // 5 phút

    /// <summary>Ngưỡng độ tin cậy tối thiểu (70%) của mô hình nhận diện khuôn mặt để chấp nhận chấm công.</summary>
    public const float MinMatchConfidence = 0.70f;

    /// <summary>Thời hạn hiệu lực (phút) của Presigned URL xem ảnh chụp lúc chấm công trên R2/MinIO.</summary>
    public const int DefaultPresignedExpiryMinutes = 15;

    /// <summary>Danh sách các loại đơn nghỉ phép / công vụ hợp lệ trong hệ thống.</summary>
    public static readonly HashSet<string> AllowedLeaveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANNUAL_LEAVE",
        "SICK_LEAVE",
        "PERSONAL_LEAVE",
        "UNPAID_LEAVE",
        "OFFICIAL_DUTY",
        "SUDDENLY_ALLOWED_LEAVE"
    };

    /// <summary>Các vai trò RBAC được phép điều chỉnh/tạo bù/hủy bản ghi chấm công và xem Audit Log.</summary>
    public static readonly HashSet<string> AllowedAdjustmentRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADMIN",
        "HR",
        "DEPT_LEAD"
    };

    /// <summary>Tập hợp các trạng thái chấm công hợp lệ khi ghi đè thủ công.</summary>
    public static readonly HashSet<string> AllowedAttendanceStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ON_TIME",
        "LATE",
        "EARLY_LEAVE",
        "ABSENT",
        "REVOKED"
    };

    /// <summary>
    /// 2 chế độ hủy bản ghi chấm công:
    /// - <c>VOID_ERRONEOUS</c>: Xóa hẳn bản ghi chấm nhầm (vẫn lưu vết trong Audit Log).
    /// - <c>REVOKE_PENALTY</c>: Giữ bản ghi + ảnh đối chứng nhưng chuyển trạng thái sang REVOKED (trừ công kỷ luật).
    /// </summary>
    public static readonly HashSet<string> AllowedCancelModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "VOID_ERRONEOUS",
        "REVOKE_PENALTY"
    };

    /// <summary>
    /// Tạo mới một ca làm việc (hỗ trợ cấu hình giờ nghỉ trưa hoặc để null nếu ca làm liên tục không nghỉ trưa).
    /// </summary>
    public async Task<Result<ShiftResponse>> CreateShiftAsync(
        CreateShiftRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Chuẩn hóa mã ca về chữ hoa và kiểm tra không bị trùng trong DB
        var code = request.ShiftCode.Trim().ToUpperInvariant();
        if (await dbContext.Shifts.AnyAsync(s => s.ShiftCode == code, ct))
        {
            return Result.Failure<ShiftResponse>(
                new Error("SHIFT_CODE_EXISTS", $"Mã ca làm việc '{code}' đã tồn tại."));
        }

        // Bước 2: Khởi tạo entity Shift và lưu xuống DB
        var earlyCheckoutWindow = Math.Clamp(request.EarlyCheckoutWindowMinutes, 0, 360);
        var shift = new Shift
        {
            ShiftCode = code,
            ShiftName = request.ShiftName.Trim(),
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            GraceMinutes = request.GraceMinutes,
            EarlyCheckoutWindowMinutes = earlyCheckoutWindow,
            LunchStart = request.LunchStart,
            LunchEnd = request.LunchEnd,
            IsDefault = request.IsDefault
        };

        dbContext.Shifts.Add(shift);
        await dbContext.SaveChangesAsync(ct);

        return Result.Success(new ShiftResponse(
            shift.Id,
            shift.ShiftCode,
            shift.ShiftName,
            shift.StartTime,
            shift.EndTime,
            shift.GraceMinutes,
            shift.LunchStart,
            shift.LunchEnd,
            shift.IsDefault,
            shift.EarlyCheckoutWindowMinutes));
    }


    /// <summary>
    /// Cập nhật thông tin ca làm việc. Nếu đặt ca này là ca mặc định (<c>IsDefault = true</c>),
    /// hệ thống tự động tắt cờ mặc định ở các ca khác để đảm bảo luôn chỉ có 1 ca mặc định toàn công ty.
    /// </summary>
    public async Task<Result<ShiftResponse>> UpdateShiftAsync(
        Guid shiftId,
        CreateShiftRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm ca cần sửa và kiểm tra trùng mã ca với các ca khác
        var shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == shiftId, ct);
        if (shift is null)
        {
            return Result.Failure<ShiftResponse>(
                new Error("SHIFT_NOT_FOUND", "Không tìm thấy ca làm việc cần chỉnh sửa."));
        }

        var code = request.ShiftCode.Trim().ToUpperInvariant();
        if (await dbContext.Shifts.AnyAsync(s => s.Id != shiftId && s.ShiftCode == code, ct))
        {
            return Result.Failure<ShiftResponse>(
                new Error("SHIFT_CODE_EXISTS", $"Mã ca làm việc '{code}' đã tồn tại."));
        }

        // Bước 2: Nếu ca này được chọn làm mặc định -> bỏ cờ IsDefault của các ca mặc định trước đó
        if (request.IsDefault)
        {
            var otherDefaults = await dbContext.Shifts
                .Where(s => s.Id != shiftId && s.IsDefault)
                .ToListAsync(ct);
            foreach (var other in otherDefaults)
            {
                other.IsDefault = false;
            }
        }

        // Bước 3: Ghi đè các trường cấu hình và lưu xuống DB
        shift.ShiftCode = code;
        shift.ShiftName = request.ShiftName.Trim();
        shift.StartTime = request.StartTime;
        shift.EndTime = request.EndTime;
        shift.GraceMinutes = request.GraceMinutes;
        shift.EarlyCheckoutWindowMinutes = Math.Clamp(request.EarlyCheckoutWindowMinutes, 0, 360);
        shift.LunchStart = request.LunchStart;
        shift.LunchEnd = request.LunchEnd;
        shift.IsDefault = request.IsDefault;

        await dbContext.SaveChangesAsync(ct);

        return Result.Success(new ShiftResponse(
            shift.Id,
            shift.ShiftCode,
            shift.ShiftName,
            shift.StartTime,
            shift.EndTime,
            shift.GraceMinutes,
            shift.LunchStart,
            shift.LunchEnd,
            shift.IsDefault,
            shift.EarlyCheckoutWindowMinutes));
    }


    /// <summary>
    /// Xóa một ca làm việc sau khi kiểm tra 2 điều kiện an toàn: không phải ca mặc định toàn công ty
    /// và chưa từng có bản ghi chấm công nào tham chiếu đến ca này.
    /// </summary>
    public async Task<Result> DeleteShiftAsync(Guid shiftId, CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra ca tồn tại
        var shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == shiftId, ct);
        if (shift is null)
        {
            return Result.Failure(
                new Error("SHIFT_NOT_FOUND", "Không tìm thấy ca làm việc cần xóa."));
        }

        // Bước 2: Chặn xóa ca mặc định (bảo vệ luồng chấm công khi nhân viên chưa gán ca riêng)
        if (shift.IsDefault)
        {
            return Result.Failure(
                new Error("SHIFT_IS_DEFAULT", "Không thể xóa ca mặc định toàn công ty. Hãy đặt ca khác làm mặc định trước."));
        }

        // Bước 3: Chặn xóa ca đã có lịch sử chấm công gắn vào (bảo toàn toàn vẹn dữ liệu lịch sử)
        var hasLogs = await dbContext.AttendanceLogs.AnyAsync(l => l.ShiftId == shiftId, ct);
        if (hasLogs)
        {
            return Result.Failure(
                new Error("SHIFT_IN_USE", "Không thể xóa ca làm việc vì đã có dữ liệu chấm công gắn với ca này."));
        }

        dbContext.Shifts.Remove(shift);
        await dbContext.SaveChangesAsync(ct);

        return Result.Success();
    }

    /// <summary>
    /// Lấy danh sách toàn bộ ca làm việc trong hệ thống, sắp xếp tăng dần theo giờ bắt đầu (<c>StartTime</c>).
    /// </summary>
    public async Task<IReadOnlyList<ShiftResponse>> GetShiftsAsync(CancellationToken ct = default)
    {
        return await dbContext.Shifts
            .OrderBy(s => s.StartTime)
            .Select(s => new ShiftResponse(
                s.Id,
                s.ShiftCode,
                s.ShiftName,
                s.StartTime,
                s.EndTime,
                s.GraceMinutes,
                s.LunchStart,
                s.LunchEnd,
                s.IsDefault,
                s.EarlyCheckoutWindowMinutes))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Hàm lõi xử lý chấm công vào/ra từ Kiosk AI:
    /// (1) Kiểm tra độ tin cậy >= 70% và trạng thái hoạt động của nhân viên ->
    /// (2) Xác định ca làm việc &amp; giờ làm thực tế (đã co giãn theo đơn nghỉ phép nửa buổi nếu có) ->
    /// (3) Chặn chấm công nếu nhân viên đang trong khung giờ nghỉ phép hoặc ngày công đã bị REVOKED ->
    /// (4) Lượt đầu tiên trong ngày: tạo log Check-in (tính ON_TIME / LATE) và phát Event ->
    /// (5) Các lượt sau: lọc chống quét trùng 5 phút (Debounce 300s), nếu quá 5 phút thì cập nhật giờ Check-out (tính EARLY_LEAVE) và phát Event.
    /// </summary>
    public async Task<Result<AttendanceRecordResponse>> ProcessCheckInOutAsync(
        CheckAttendanceRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra độ tin cậy nhận diện khuôn mặt (FR-ATT-02: phải >= 0.70 mới cho phép chấm công)
        if (request.MatchConfidence < MinMatchConfidence)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("LOW_CONFIDENCE", $"Độ tin cậy nhận diện ({request.MatchConfidence:P0}) thấp hơn ngưỡng cho phép (70%)."));
        }

        // Bước 2 (PHƯƠNG THỨC GIAO TIẾP 2 - Contract Interface):
        // Tra cứu thông tin nhân viên qua IEmployeeLookupContract mà không cần phụ thuộc trực tiếp vào BiometricsDbContext
        var employee = await employeeLookup.GetByIdAsync(request.EmployeeId, ct);
        if (employee is null || !employee.IsActive)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("EMPLOYEE_INACTIVE_OR_NOT_FOUND", "Nhân viên không tồn tại hoặc đã ngừng làm việc."));
        }

        // Bước 3: Xác định ca làm việc (ưu tiên DefaultShiftId của nhân viên; nếu không có thì lấy ca mặc định công ty)
        Shift? shift = null;
        if (employee.DefaultShiftId.HasValue)
        {
            shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == employee.DefaultShiftId.Value, ct);
        }

        shift ??= await dbContext.Shifts.OrderByDescending(s => s.IsDefault).FirstOrDefaultAsync(ct);
        if (shift is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("SHIFT_NOT_CONFIGURED", "Hệ thống chưa được cấu hình ca làm việc."));
        }

        // Bước 4: Xác định mốc thời gian chấm công (ưu tiên TimestampUtc nếu có truyền từ test/offline; mặc định dùng giờ VN GMT+7)
        DateTimeOffset nowUtc;
        TimeOnly currentTimeOfDay;
        DateOnly workDate;

        if (request.TimestampUtc.HasValue)
        {
            var reqTime = request.TimestampUtc.Value;
            nowUtc = reqTime;
            currentTimeOfDay = TimeOnly.FromDateTime(reqTime.DateTime);
            workDate = DateOnly.FromDateTime(reqTime.DateTime);
        }
        else
        {
            // Runtime thực tế (Webcam / AI Gate Camera): Lấy ngày & giờ theo múi giờ chuẩn Việt Nam (UTC+7)
            var nowVn = VietnamDateTime.Now;
            nowUtc = DateTimeOffset.UtcNow;
            currentTimeOfDay = TimeOnly.FromDateTime(nowVn.DateTime);
            workDate = DateOnly.FromDateTime(nowVn.DateTime);
        }

        // Bước 5: Chặn chấm công nếu thời điểm hiện tại rơi vào đơn nghỉ phép đã duyệt (không tính loại OFFICIAL_DUTY đi công tác)
        var activeLeave = await FindActiveLeaveAtAsync(
            employee.EmployeeId,
            workDate,
            currentTimeOfDay,
            includeOfficialDuty: false,
            ct);

        if (activeLeave is not null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("EMPLOYEE_ON_LEAVE", "Nhân viên đang trong thời gian nghỉ phép"));
        }

        // Bước 6: Kiểm tra nhân viên đã có bản ghi chấm công trong ngày workDate chưa; chặn ghi đè nếu ngày công đã bị REVOKED kỷ luật
        var existingLog = await dbContext.AttendanceLogs
            .FirstOrDefaultAsync(x => x.EmployeeId == employee.EmployeeId && x.WorkDate == workDate, ct);

        if (existingLog is not null && string.Equals(existingLog.Status, "REVOKED", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("ATTENDANCE_REVOKED", "Ngày công của nhân viên đã bị hủy/trừ công kỷ luật, không thể ghi đè tự động bằng camera."));
        }

        // Bước 7: Tính khung giờ làm việc hiệu lực (nếu nhân viên nghỉ phép buổi sáng hoặc buổi chiều thì thu hẹp giờ vào/ra tương ứng)
        var (effectiveStartTime, effectiveEndTime) = await ResolveEffectiveShiftWindowAsync(
            employee.EmployeeId,
            workDate,
            shift,
            ct);

        // Bước 8: Trường hợp lượt chấm công ĐẦU TIÊN trong ngày (Check-in vào ca - FR-ATT-04)
        if (existingLog is null)
        {
            // Cộng thêm phút ân hạn (GraceMinutes) vào giờ bắt đầu ca; vượt quá mốc này bị tính là LATE
            var latestAllowedTime = effectiveStartTime.AddMinutes(shift.GraceMinutes);
            var isLate = currentTimeOfDay > latestAllowedTime;
            var lateMinutes = isLate
                ? (int)Math.Ceiling((currentTimeOfDay - effectiveStartTime).TotalMinutes)
                : 0;
            var status = isLate ? "LATE" : "ON_TIME";

            var newLog = new AttendanceLog
            {
                EmployeeId = employee.EmployeeId,
                EmployeeCode = employee.EmployeeCode,
                ShiftId = shift.Id,
                GateCameraId = request.GateCameraId,
                WorkDate = workDate,
                CheckInTime = nowUtc,
                LastSeenTime = nowUtc,
                Status = status,
                LateMinutes = lateMinutes,
                EarlyLeaveMinutes = 0,
                MatchConfidence = request.MatchConfidence,
                CheckinSnapshotKey = request.SnapshotObjectKey
            };

            dbContext.AttendanceLogs.Add(newLog);
            await dbContext.SaveChangesAsync(ct);

            // PHƯƠNG THỨC GIAO TIẾP 1 (In-Memory Event Bus):
            // Phát sự kiện chấm công thành công (IsFirstCheckInOfDay = true) để Module Reporting cập nhật thống kê phòng ban
            await eventBus.PublishAsync(new AttendanceCheckedIntegrationEvent(
                Guid.NewGuid(),
                nowUtc,
                newLog.Id,
                employee.EmployeeId,
                employee.EmployeeCode,
                employee.DepartmentId,
                workDate,
                status,
                lateMinutes,
                IsFirstCheckInOfDay: true), ct);

            return Result.Success(await MapAttendanceRecordResponseAsync(
                newLog,
                employee.FullName,
                isDebounced: false,
                message: isLate
                    ? $"Ghi nhận vào ca (Đi muộn {lateMinutes} phút)."
                    : "Ghi nhận vào ca đúng giờ.",
                ct,
                employee.DepartmentId,
                scanAction: "CHECK_IN"));
        }

        // Bước 9: Đã có log hôm nay -> Kiểm tra bộ lọc chống quét trùng lặp 5 phút (FR-ATT-03: Debounce 300 giây)
        if (existingLog.LastSeenTime.HasValue)
        {
            var elapsedSeconds = (nowUtc - existingLog.LastSeenTime.Value).TotalSeconds;
            if (elapsedSeconds >= 0 && elapsedSeconds < DebounceWindowSeconds)
            {
                var isAlreadyOut = existingLog.CheckOutTime.HasValue;
                var lastRefTime = existingLog.CheckOutTime ?? existingLog.CheckInTime ?? existingLog.LastSeenTime.Value;
                var lastLocalTime = request.TimestampUtc.HasValue
                    ? TimeOnly.FromDateTime(lastRefTime.DateTime)
                    : VietnamDateTime.ToVietnamTimeOnly(lastRefTime);
                return Result.Success(await MapAttendanceRecordResponseAsync(
                    existingLog,
                    employee.FullName,
                    isDebounced: true,
                    message: isAlreadyOut
                        ? $"Bạn đã chấm công ra ca lúc {lastLocalTime:HH:mm} rồi (cách lần trước {elapsedSeconds:F0} giây)."
                        : $"Bạn đã chấm công vào ca lúc {lastLocalTime:HH:mm} rồi (cách lần trước {elapsedSeconds:F0} giây).",
                    ct,
                    employee.DepartmentId,
                    scanAction: isAlreadyOut ? "ALREADY_CHECKED_OUT" : "ALREADY_CHECKED_IN"));
            }
        }

        // Bước 9.5: Kiểm tra cửa sổ mở chấm công ra ca theo cấu hình ca làm việc (EarlyCheckoutWindowMinutes)
        // Tránh logic sai: quét lần 1 vào ca, quét lần 2 giữa ca bị tính ngay là ra về sớm.
        if (effectiveEndTime > effectiveStartTime)
        {
            var effectiveShiftMinutes = (int)(effectiveEndTime - effectiveStartTime).TotalMinutes;
            var effectiveEarlyWindow = Math.Clamp(
                shift.EarlyCheckoutWindowMinutes,
                0,
                Math.Max(0, effectiveShiftMinutes / 2));
            var checkoutOpenTime = effectiveEndTime.AddMinutes(-effectiveEarlyWindow);

            if (currentTimeOfDay < checkoutOpenTime)
            {
                var checkInRef = existingLog.CheckInTime ?? existingLog.LastSeenTime ?? nowUtc;
                var checkInLocal = request.TimestampUtc.HasValue
                    ? TimeOnly.FromDateTime(checkInRef.DateTime)
                    : VietnamDateTime.ToVietnamTimeOnly(checkInRef);
                return Result.Success(await MapAttendanceRecordResponseAsync(
                    existingLog,
                    employee.FullName,
                    isDebounced: true,
                    message: $"Bạn đã chấm công vào ca lúc {checkInLocal:HH:mm} rồi. Cửa sổ chấm công ra ca mở từ {checkoutOpenTime:HH:mm} (trước giờ tan ca {effectiveEarlyWindow} phút).",
                    ct,
                    employee.DepartmentId,
                    scanAction: "ALREADY_CHECKED_IN"));
            }
        }

        // Bước 10: Đã vào cửa sổ chấm công ra ca -> Cập nhật Giờ ra về (Check-out - FR-ATT-05) và tính về sớm hoặc đúng giờ
        existingLog.CheckOutTime = nowUtc;
        existingLog.LastSeenTime = nowUtc;

        string checkOutScanAction;
        string checkOutMessage;
        if (currentTimeOfDay < effectiveEndTime)
        {
            existingLog.EarlyLeaveMinutes = (int)Math.Ceiling((effectiveEndTime - currentTimeOfDay).TotalMinutes);
            if (existingLog.Status == "ON_TIME")
            {
                existingLog.Status = "EARLY_LEAVE";
            }
            checkOutScanAction = "CHECK_OUT_EARLY";
            checkOutMessage = $"Ghi nhận ra ca (Về sớm {existingLog.EarlyLeaveMinutes} phút).";
        }
        else
        {
            // Nếu lần quét mới đã qua giờ tan ca -> xóa lỗi về sớm trước đó và khôi phục về LATE hoặc ON_TIME
            existingLog.EarlyLeaveMinutes = 0;
            if (existingLog.Status == "EARLY_LEAVE")
            {
                existingLog.Status = existingLog.LateMinutes > 0 ? "LATE" : "ON_TIME";
            }
            checkOutScanAction = "CHECK_OUT_ON_TIME";
            checkOutMessage = "Ghi nhận ra ca đúng giờ.";
        }

        await dbContext.SaveChangesAsync(ct);

        // Phát sự kiện Check-out (IsFirstCheckInOfDay = false) để giao diện và các module liên quan cập nhật thời gian thực
        await eventBus.PublishAsync(new AttendanceCheckedIntegrationEvent(
            Guid.NewGuid(),
            nowUtc,
            existingLog.Id,
            employee.EmployeeId,
            employee.EmployeeCode,
            employee.DepartmentId,
            workDate,
            existingLog.Status,
            existingLog.LateMinutes,
            IsFirstCheckInOfDay: false), ct);

        return Result.Success(await MapAttendanceRecordResponseAsync(
            existingLog,
            employee.FullName,
            isDebounced: false,
            message: checkOutMessage,
            ct,
            employee.DepartmentId,
            scanAction: checkOutScanAction));
    }

    /// <summary>
    /// Lấy danh sách nhật ký chấm công theo 1 ngày cụ thể (<paramref name="workDate"/>, mặc định hôm nay theo giờ VN)
    /// hoặc theo khoảng thời gian [<paramref name="fromDate"/>, <paramref name="toDate"/>], kèm cache tra cứu thông tin nhân viên.
    /// </summary>
    public async Task<IReadOnlyList<AttendanceRecordResponse>> GetDailyAttendanceLogsAsync(
        DateOnly? workDate = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default)
    {
        // Bước 1: Xây dựng truy vấn theo khoảng ngày (tự hoán đổi nếu end < start) hoặc theo 1 ngày đơn lẻ
        IQueryable<AttendanceLog> query = dbContext.AttendanceLogs;

        if (fromDate.HasValue || toDate.HasValue)
        {
            var start = fromDate ?? toDate!.Value;
            var end = toDate ?? fromDate!.Value;
            if (end < start)
            {
                (start, end) = (end, start);
            }

            query = query
                .Where(x => x.WorkDate >= start && x.WorkDate <= end)
                .OrderByDescending(x => x.WorkDate)
                .ThenByDescending(x => x.CheckInTime);
        }
        else
        {
            var targetDate = workDate ?? VietnamDateTime.Today;
            query = query
                .Where(x => x.WorkDate == targetDate)
                .OrderByDescending(x => x.CheckInTime);
        }

        var logs = await query.ToListAsync(ct);

        // Bước 2: Dùng employeeCache trong phạm vi request để tránh gọi lặp IEmployeeLookupContract cho cùng một nhân viên
        var employeeCache = new Dictionary<Guid, EmployeeContractDto?>();
        var responses = new List<AttendanceRecordResponse>(logs.Count);
        foreach (var log in logs)
        {
            if (!employeeCache.TryGetValue(log.EmployeeId, out var emp))
            {
                emp = await employeeLookup.GetByIdAsync(log.EmployeeId, ct);
                employeeCache[log.EmployeeId] = emp;
            }

            responses.Add(await MapAttendanceRecordResponseAsync(
                log,
                emp?.FullName ?? log.EmployeeCode,
                isDebounced: false,
                message: log.IsManuallyAdjusted && !string.IsNullOrWhiteSpace(log.AdjustmentReason)
                    ? log.AdjustmentReason
                    : string.Empty,
                ct,
                emp?.DepartmentId));
        }

        return responses;
    }

    /// <summary>
    /// Điều chỉnh thủ công một bản ghi chấm công hiện có (giờ vào/ra, ca làm việc hoặc ghi đè trạng thái).
    /// Kiểm tra phân quyền RBAC + khóa dữ liệu tuần cũ, tính lại số phút đi muộn/về sớm,
    /// ghi đầy đủ vết kiểm toán trước/sau vào <c>AttendanceAdjustmentAudits</c> và phát Event đồng bộ lại Reporting.
    /// </summary>
    public async Task<Result<AttendanceRecordResponse>> AdjustAttendanceLogAsync(
        Guid attendanceLogId,
        AdjustAttendanceRequest request,
        ActorContext actor,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm bản ghi chấm công và thông tin nhân viên tương ứng
        var log = await dbContext.AttendanceLogs.FirstOrDefaultAsync(x => x.Id == attendanceLogId, ct);
        if (log is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("ATTENDANCE_LOG_NOT_FOUND", "Không tìm thấy bản ghi chấm công cần điều chỉnh."));
        }

        var employee = await employeeLookup.GetByIdAsync(log.EmployeeId, ct);
        if (employee is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên tương ứng với bản ghi chấm công."));
        }

        // Bước 2: Kiểm tra phân quyền (ADMIN/HR/DEPT_LEAD đúng phòng ban) và quy tắc khóa dữ liệu tuần cũ
        var authError = ValidateAdjustmentAuthorization(actor, employee.DepartmentId, log.WorkDate);
        if (authError is not null)
        {
            return Result.Failure<AttendanceRecordResponse>(authError);
        }

        // Bước 3: Bắt buộc nhập lý do điều chỉnh >= 5 ký tự để đảm bảo tính minh bạch khi kiểm toán
        var trimmedReason = (request.Reason ?? string.Empty).Trim();
        if (trimmedReason.Length < 5)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("INVALID_REASON", "Vui lòng nhập lý do điều chỉnh công tối thiểu 5 ký tự."));
        }

        // Bước 4: Xác định ca làm việc áp dụng và đánh giá lại trạng thái / phút đi muộn / phút về sớm
        var shift = await ResolveShiftAsync(request.ShiftId ?? log.ShiftId, employee.DefaultShiftId, ct);
        if (shift is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("SHIFT_NOT_CONFIGURED", "Hệ thống chưa được cấu hình ca làm việc."));
        }

        var evaluated = await EvaluateAdjustedAttendanceAsync(
            employee.EmployeeId,
            log.WorkDate,
            shift,
            request.CheckInTime,
            request.CheckOutTime,
            request.IsStatusOverridden,
            request.OverrideStatus,
            request.OverrideLateMinutes,
            request.OverrideEarlyLeaveMinutes,
            ct);

        if (evaluated.IsFailure)
        {
            return Result.Failure<AttendanceRecordResponse>(evaluated.Error);
        }

        // Bước 5: Lưu lại giá trị cũ (trước khi sửa) để ghi vào bảng Audit và tính chênh lệch cho Reporting
        var eval = evaluated.Value;
        var previousStatus = log.Status;
        var previousCheckIn = log.CheckInTime;
        var previousCheckOut = log.CheckOutTime;
        var previousLateMinutes = log.LateMinutes;
        var previousEarlyLeaveMinutes = log.EarlyLeaveMinutes;
        var nowUtc = DateTimeOffset.UtcNow;

        // Bước 6: Cập nhật bản ghi chấm công và đánh dấu đã chỉnh sửa thủ công (IsManuallyAdjusted = true)
        log.ShiftId = shift.Id;
        log.CheckInTime = eval.CheckInTimeUtc;
        log.CheckOutTime = eval.CheckOutTimeUtc;
        log.LastSeenTime = eval.CheckOutTimeUtc ?? eval.CheckInTimeUtc;
        log.Status = eval.Status;
        log.LateMinutes = eval.LateMinutes;
        log.EarlyLeaveMinutes = eval.EarlyLeaveMinutes;
        log.IsManuallyAdjusted = true;
        log.AdjustmentReason = trimmedReason;
        log.AdjustedByUserId = actor.UserId;
        log.AdjustedByName = string.IsNullOrWhiteSpace(actor.FullName) ? actor.Username : actor.FullName;
        log.AdjustedAt = nowUtc;
        log.UpdatedAt = nowUtc;

        var actionType = string.Equals(eval.Status, "REVOKED", StringComparison.OrdinalIgnoreCase)
            ? "REVOKE_PENALTY"
            : "ADJUST";

        // Bước 7: Ghi bản ghi vết kiểm toán (Audit Log) lưu toàn bộ trạng thái trước/sau và người thao tác
        dbContext.AttendanceAdjustmentAudits.Add(new AttendanceAdjustmentAudit
        {
            AttendanceLogId = log.Id,
            EmployeeId = employee.EmployeeId,
            EmployeeCode = employee.EmployeeCode,
            EmployeeFullName = employee.FullName,
            DepartmentId = employee.DepartmentId,
            WorkDate = log.WorkDate,
            ActionType = actionType,
            PreviousStatus = previousStatus,
            NewStatus = log.Status,
            PreviousCheckInTime = previousCheckIn,
            NewCheckInTime = log.CheckInTime,
            PreviousCheckOutTime = previousCheckOut,
            NewCheckOutTime = log.CheckOutTime,
            PreviousLateMinutes = previousLateMinutes,
            NewLateMinutes = log.LateMinutes,
            PreviousEarlyLeaveMinutes = previousEarlyLeaveMinutes,
            NewEarlyLeaveMinutes = log.EarlyLeaveMinutes,
            PreviousSnapshotKey = log.CheckinSnapshotKey,
            IsStatusOverridden = request.IsStatusOverridden,
            Reason = trimmedReason,
            SourceScreen = NormalizeSourceScreen(request.SourceScreen),
            AdjustedByUserId = actor.UserId,
            AdjustedByUsername = actor.Username,
            AdjustedByName = log.AdjustedByName!,
            AdjustedByRole = actor.Role,
            CreatedAt = nowUtc
        });

        await dbContext.SaveChangesAsync(ct);

        // Bước 8: Phát sự kiện điều chỉnh công để Module Reporting cộng/trừ lại số liệu tổng hợp phòng ban
        await eventBus.PublishAsync(new AttendanceLogAdjustedIntegrationEvent(
            Guid.NewGuid(),
            nowUtc,
            log.Id,
            employee.EmployeeId,
            employee.EmployeeCode,
            employee.DepartmentId,
            employee.DepartmentCode,
            log.WorkDate,
            previousStatus,
            previousLateMinutes,
            log.Status,
            log.LateMinutes,
            actionType,
            trimmedReason), ct);

        return Result.Success(await MapAttendanceRecordResponseAsync(
            log,
            employee.FullName,
            isDebounced: false,
            message: trimmedReason,
            ct,
            employee.DepartmentId));
    }

    /// <summary>
    /// Tạo mới thủ công một bản ghi chấm công bù khi nhân viên quên chấm công hoặc Kiosk gặp sự cố.
    /// Chặn tạo trùng nếu ngày đó nhân viên đã có bản ghi, ghi vết kiểm toán <c>MANUAL_CREATE</c> và đồng bộ sang Reporting.
    /// </summary>
    public async Task<Result<AttendanceRecordResponse>> CreateManualAttendanceLogAsync(
        ManualAttendanceRequest request,
        ActorContext actor,
        CancellationToken ct = default)
    {
        // Bước 1: Xác minh nhân viên, quyền điều chỉnh của actor và lý do bổ sung công (>= 5 ký tự)
        var employee = await employeeLookup.GetByIdAsync(request.EmployeeId, ct);
        if (employee is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên để bổ sung công."));
        }

        var authError = ValidateAdjustmentAuthorization(actor, employee.DepartmentId, request.WorkDate);
        if (authError is not null)
        {
            return Result.Failure<AttendanceRecordResponse>(authError);
        }

        var trimmedReason = (request.Reason ?? string.Empty).Trim();
        if (trimmedReason.Length < 5)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("INVALID_REASON", "Vui lòng nhập lý do bổ sung công tối thiểu 5 ký tự."));
        }

        // Bước 2: Chặn tạo trùng nếu ngày WorkDate nhân viên đã có bản ghi chấm công (bắt buộc dùng Adjust thay thế)
        var existingLog = await dbContext.AttendanceLogs
            .FirstOrDefaultAsync(x => x.EmployeeId == employee.EmployeeId && x.WorkDate == request.WorkDate, ct);
        if (existingLog is not null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("ATTENDANCE_LOG_EXISTS", $"Nhân viên {employee.EmployeeCode} đã có bản ghi chấm công ngày {request.WorkDate:dd/MM/yyyy}. Vui lòng dùng chức năng chỉnh sửa bản ghi hiện có."));
        }

        // Bước 3: Xác định ca làm việc và đánh giá trạng thái công từ giờ vào/ra được nhập
        var shift = await ResolveShiftAsync(request.ShiftId, employee.DefaultShiftId, ct);
        if (shift is null)
        {
            return Result.Failure<AttendanceRecordResponse>(
                new Error("SHIFT_NOT_CONFIGURED", "Hệ thống chưa được cấu hình ca làm việc."));
        }

        var evaluated = await EvaluateAdjustedAttendanceAsync(
            employee.EmployeeId,
            request.WorkDate,
            shift,
            request.CheckInTime,
            request.CheckOutTime,
            request.IsStatusOverridden,
            request.OverrideStatus,
            request.OverrideLateMinutes,
            request.OverrideEarlyLeaveMinutes,
            ct);

        if (evaluated.IsFailure)
        {
            return Result.Failure<AttendanceRecordResponse>(evaluated.Error);
        }

        // Bước 4: Tạo entity AttendanceLog mới (MatchConfidence = 0 vì tạo thủ công, không qua AI) và ghi Audit Log
        var eval = evaluated.Value;
        var nowUtc = DateTimeOffset.UtcNow;
        var actorName = string.IsNullOrWhiteSpace(actor.FullName) ? actor.Username : actor.FullName;

        var newLog = new AttendanceLog
        {
            EmployeeId = employee.EmployeeId,
            EmployeeCode = employee.EmployeeCode,
            ShiftId = shift.Id,
            WorkDate = request.WorkDate,
            CheckInTime = eval.CheckInTimeUtc,
            CheckOutTime = eval.CheckOutTimeUtc,
            LastSeenTime = eval.CheckOutTimeUtc ?? eval.CheckInTimeUtc,
            Status = eval.Status,
            LateMinutes = eval.LateMinutes,
            EarlyLeaveMinutes = eval.EarlyLeaveMinutes,
            MatchConfidence = 0f,
            IsManuallyAdjusted = true,
            AdjustmentReason = trimmedReason,
            AdjustedByUserId = actor.UserId,
            AdjustedByName = actorName,
            AdjustedAt = nowUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        };

        dbContext.AttendanceLogs.Add(newLog);

        dbContext.AttendanceAdjustmentAudits.Add(new AttendanceAdjustmentAudit
        {
            AttendanceLogId = newLog.Id,
            EmployeeId = employee.EmployeeId,
            EmployeeCode = employee.EmployeeCode,
            EmployeeFullName = employee.FullName,
            DepartmentId = employee.DepartmentId,
            WorkDate = newLog.WorkDate,
            ActionType = "MANUAL_CREATE",
            PreviousStatus = null,
            NewStatus = newLog.Status,
            PreviousCheckInTime = null,
            NewCheckInTime = newLog.CheckInTime,
            PreviousCheckOutTime = null,
            NewCheckOutTime = newLog.CheckOutTime,
            PreviousLateMinutes = 0,
            NewLateMinutes = newLog.LateMinutes,
            PreviousEarlyLeaveMinutes = 0,
            NewEarlyLeaveMinutes = newLog.EarlyLeaveMinutes,
            PreviousSnapshotKey = null,
            IsStatusOverridden = request.IsStatusOverridden,
            Reason = trimmedReason,
            SourceScreen = NormalizeSourceScreen(request.SourceScreen),
            AdjustedByUserId = actor.UserId,
            AdjustedByUsername = actor.Username,
            AdjustedByName = actorName,
            AdjustedByRole = actor.Role,
            CreatedAt = nowUtc
        });

        await dbContext.SaveChangesAsync(ct);

        // Bước 5: Phát sự kiện MANUAL_CREATE (PreviousStatus = null) để Reporting cộng thêm số liệu ngày công mới
        await eventBus.PublishAsync(new AttendanceLogAdjustedIntegrationEvent(
            Guid.NewGuid(),
            nowUtc,
            newLog.Id,
            employee.EmployeeId,
            employee.EmployeeCode,
            employee.DepartmentId,
            employee.DepartmentCode,
            newLog.WorkDate,
            PreviousStatus: null,
            PreviousLateMinutes: 0,
            NewStatus: newLog.Status,
            NewLateMinutes: newLog.LateMinutes,
            ActionType: "MANUAL_CREATE",
            Reason: trimmedReason), ct);

        return Result.Success(await MapAttendanceRecordResponseAsync(
            newLog,
            employee.FullName,
            isDebounced: false,
            message: trimmedReason,
            ct,
            employee.DepartmentId));
    }

    /// <summary>
    /// Hủy bản ghi chấm công theo 2 chế độ nghiệp vụ rõ ràng:
    /// - <c>VOID_ERRONEOUS</c>: Xóa hẳn bản ghi chấm nhầm khỏi <c>AttendanceLogs</c>, lưu vết kiểm toán và bắn <see cref="AttendanceLogRemovedIntegrationEvent"/> để hoàn tác số liệu Reporting.
    /// - <c>REVOKE_PENALTY</c>: Giữ nguyên bản ghi, giờ và ảnh đối chứng nhưng chuyển sang trạng thái <c>REVOKED</c> (trừ công kỷ luật) và bắn <see cref="AttendanceLogAdjustedIntegrationEvent"/>.
    /// </summary>
    public async Task<Result<CancelAttendanceResponse>> CancelAttendanceLogAsync(
        Guid attendanceLogId,
        CancelAttendanceRequest request,
        ActorContext actor,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra tồn tại bản ghi, nhân viên, phân quyền và tính hợp lệ của chế độ hủy + lý do
        var log = await dbContext.AttendanceLogs.FirstOrDefaultAsync(x => x.Id == attendanceLogId, ct);
        if (log is null)
        {
            return Result.Failure<CancelAttendanceResponse>(
                new Error("ATTENDANCE_LOG_NOT_FOUND", "Không tìm thấy bản ghi chấm công cần hủy."));
        }

        var employee = await employeeLookup.GetByIdAsync(log.EmployeeId, ct);
        if (employee is null)
        {
            return Result.Failure<CancelAttendanceResponse>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên tương ứng với bản ghi chấm công."));
        }

        var authError = ValidateAdjustmentAuthorization(actor, employee.DepartmentId, log.WorkDate);
        if (authError is not null)
        {
            return Result.Failure<CancelAttendanceResponse>(authError);
        }

        var cancelMode = (request.CancelMode ?? string.Empty).Trim().ToUpperInvariant();
        if (!AllowedCancelModes.Contains(cancelMode))
        {
            return Result.Failure<CancelAttendanceResponse>(
                new Error("INVALID_CANCEL_MODE", "Chế độ hủy công không hợp lệ. Chỉ chấp nhận VOID_ERRONEOUS hoặc REVOKE_PENALTY."));
        }

        var trimmedReason = (request.Reason ?? string.Empty).Trim();
        if (trimmedReason.Length < 5)
        {
            return Result.Failure<CancelAttendanceResponse>(
                new Error("INVALID_REASON", "Vui lòng nhập lý do hủy công tối thiểu 5 ký tự."));
        }

        // Lưu snapshot các trường cũ trước khi xóa/sửa để đưa vào Audit Log và Integration Event
        var nowUtc = DateTimeOffset.UtcNow;
        var actorName = string.IsNullOrWhiteSpace(actor.FullName) ? actor.Username : actor.FullName;
        var previousStatus = log.Status;
        var previousLateMinutes = log.LateMinutes;
        var previousEarlyLeaveMinutes = log.EarlyLeaveMinutes;
        var previousCheckIn = log.CheckInTime;
        var previousCheckOut = log.CheckOutTime;
        var previousSnapshotKey = log.CheckinSnapshotKey;

        // Chế độ 1: VOID_ERRONEOUS — Gỡ bỏ hoàn toàn bản ghi bị ghi nhầm (ví dụ nhận diện nhầm), chỉ giữ vết trong Audit Log
        if (cancelMode == "VOID_ERRONEOUS")
        {
            dbContext.AttendanceAdjustmentAudits.Add(new AttendanceAdjustmentAudit
            {
                AttendanceLogId = log.Id,
                EmployeeId = employee.EmployeeId,
                EmployeeCode = employee.EmployeeCode,
                EmployeeFullName = employee.FullName,
                DepartmentId = employee.DepartmentId,
                WorkDate = log.WorkDate,
                ActionType = "VOID_ERRONEOUS",
                PreviousStatus = previousStatus,
                NewStatus = null,
                PreviousCheckInTime = previousCheckIn,
                NewCheckInTime = null,
                PreviousCheckOutTime = previousCheckOut,
                NewCheckOutTime = null,
                PreviousLateMinutes = previousLateMinutes,
                NewLateMinutes = 0,
                PreviousEarlyLeaveMinutes = previousEarlyLeaveMinutes,
                NewEarlyLeaveMinutes = 0,
                PreviousSnapshotKey = previousSnapshotKey,
                IsStatusOverridden = false,
                Reason = trimmedReason,
                SourceScreen = NormalizeSourceScreen(request.SourceScreen),
                AdjustedByUserId = actor.UserId,
                AdjustedByUsername = actor.Username,
                AdjustedByName = actorName,
                AdjustedByRole = actor.Role,
                CreatedAt = nowUtc
            });

            dbContext.AttendanceLogs.Remove(log);
            await dbContext.SaveChangesAsync(ct);

            await eventBus.PublishAsync(new AttendanceLogRemovedIntegrationEvent(
                Guid.NewGuid(),
                nowUtc,
                log.Id,
                employee.EmployeeId,
                employee.EmployeeCode,
                employee.DepartmentId,
                log.WorkDate,
                previousStatus,
                previousLateMinutes,
                employee.DepartmentCode,
                trimmedReason), ct);

            return Result.Success(new CancelAttendanceResponse(
                log.Id,
                employee.EmployeeId,
                employee.EmployeeCode,
                log.WorkDate,
                cancelMode,
                previousStatus,
                NewStatus: null,
                trimmedReason,
                "Đã gỡ bản ghi chấm công bị ghi nhầm và lưu đầy đủ vết kiểm toán."));
        }

        // Chế độ 2: REVOKE_PENALTY (Phạt kỷ luật / Trừ toàn bộ lương ngày công — giữ bản ghi đối chứng, chuyển trạng thái REVOKED)
        if (string.Equals(log.Status, "REVOKED", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure<CancelAttendanceResponse>(
                new Error("ALREADY_REVOKED", "Bản ghi chấm công này đã ở trạng thái Hủy công (Trừ lương)."));
        }

        log.Status = "REVOKED";
        log.LateMinutes = 0;
        log.EarlyLeaveMinutes = 0;
        log.IsManuallyAdjusted = true;
        log.AdjustmentReason = trimmedReason;
        log.AdjustedByUserId = actor.UserId;
        log.AdjustedByName = actorName;
        log.AdjustedAt = nowUtc;
        log.UpdatedAt = nowUtc;

        dbContext.AttendanceAdjustmentAudits.Add(new AttendanceAdjustmentAudit
        {
            AttendanceLogId = log.Id,
            EmployeeId = employee.EmployeeId,
            EmployeeCode = employee.EmployeeCode,
            EmployeeFullName = employee.FullName,
            DepartmentId = employee.DepartmentId,
            WorkDate = log.WorkDate,
            ActionType = "REVOKE_PENALTY",
            PreviousStatus = previousStatus,
            NewStatus = "REVOKED",
            PreviousCheckInTime = previousCheckIn,
            NewCheckInTime = log.CheckInTime,
            PreviousCheckOutTime = previousCheckOut,
            NewCheckOutTime = log.CheckOutTime,
            PreviousLateMinutes = previousLateMinutes,
            NewLateMinutes = 0,
            PreviousEarlyLeaveMinutes = previousEarlyLeaveMinutes,
            NewEarlyLeaveMinutes = 0,
            PreviousSnapshotKey = previousSnapshotKey,
            IsStatusOverridden = true,
            Reason = trimmedReason,
            SourceScreen = NormalizeSourceScreen(request.SourceScreen),
            AdjustedByUserId = actor.UserId,
            AdjustedByUsername = actor.Username,
            AdjustedByName = actorName,
            AdjustedByRole = actor.Role,
            CreatedAt = nowUtc
        });

        await dbContext.SaveChangesAsync(ct);

        await eventBus.PublishAsync(new AttendanceLogAdjustedIntegrationEvent(
            Guid.NewGuid(),
            nowUtc,
            log.Id,
            employee.EmployeeId,
            employee.EmployeeCode,
            employee.DepartmentId,
            employee.DepartmentCode,
            log.WorkDate,
            previousStatus,
            previousLateMinutes,
            "REVOKED",
            NewLateMinutes: 0,
            ActionType: "REVOKE_PENALTY",
            Reason: trimmedReason), ct);

        var updatedRecord = await MapAttendanceRecordResponseAsync(
            log,
            employee.FullName,
            isDebounced: false,
            message: trimmedReason,
            ct,
            employee.DepartmentId);

        return Result.Success(new CancelAttendanceResponse(
            log.Id,
            employee.EmployeeId,
            employee.EmployeeCode,
            log.WorkDate,
            cancelMode,
            previousStatus,
            NewStatus: "REVOKED",
            trimmedReason,
            "Đã hủy công (trừ lương ngày công) và giữ nguyên giờ/ảnh đối chứng.",
            updatedRecord));
    }

    /// <summary>
    /// Lấy lịch sử kiểm toán (Audit Log, tối đa 500 bản ghi mới nhất) các thao tác điều chỉnh / tạo bù / hủy công.
    /// Tự động cô lập dữ liệu theo phòng ban đối với vai trò <c>DEPT_LEAD</c>.
    /// </summary>
    public async Task<Result<IReadOnlyList<AttendanceAdjustmentAuditResponse>>> GetAttendanceAuditsAsync(
        ActorContext actor,
        Guid? employeeId = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra vai trò RBAC hợp lệ (chỉ ADMIN, HR, DEPT_LEAD)
        if (!AllowedAdjustmentRoles.Contains(actor.Role))
        {
            return Result.Failure<IReadOnlyList<AttendanceAdjustmentAuditResponse>>(
                new Error("FORBIDDEN_ROLE", "Vai trò của bạn không có quyền xem lịch sử điều chỉnh công."));
        }

        IQueryable<AttendanceAdjustmentAudit> query = dbContext.AttendanceAdjustmentAudits;

        // Bước 2: Cô lập phòng ban đối với Trưởng bộ phận (DEPT_LEAD chỉ xem audit của nhân sự phòng mình)
        if (string.Equals(actor.Role, "DEPT_LEAD", StringComparison.OrdinalIgnoreCase))
        {
            if (!actor.DepartmentId.HasValue)
            {
                return Result.Failure<IReadOnlyList<AttendanceAdjustmentAuditResponse>>(
                    new Error("FORBIDDEN_DEPARTMENT", "Tài khoản Trưởng bộ phận chưa được gán phòng ban."));
            }

            var deptId = actor.DepartmentId.Value;
            query = query.Where(a => a.DepartmentId == deptId);
        }

        // Bước 3: Áp dụng bộ lọc tùy chọn theo nhân viên và khoảng ngày công
        if (employeeId.HasValue)
        {
            query = query.Where(a => a.EmployeeId == employeeId.Value);
        }

        if (fromDate.HasValue || toDate.HasValue)
        {
            var start = fromDate ?? toDate!.Value;
            var end = toDate ?? fromDate!.Value;
            if (end < start)
            {
                (start, end) = (end, start);
            }

            query = query.Where(a => a.WorkDate >= start && a.WorkDate <= end);
        }

        // Bước 4: Lấy tối đa 500 bản ghi mới nhất và projection trực tiếp sang DTO
        var items = await query
            .OrderByDescending(a => a.CreatedAt)
            .Take(500)
            .Select(a => new AttendanceAdjustmentAuditResponse(
                a.Id,
                a.AttendanceLogId,
                a.EmployeeId,
                a.EmployeeCode,
                a.EmployeeFullName,
                a.DepartmentId,
                a.WorkDate,
                a.ActionType,
                a.PreviousStatus,
                a.NewStatus,
                a.PreviousCheckInTime,
                a.NewCheckInTime,
                a.PreviousCheckOutTime,
                a.NewCheckOutTime,
                a.PreviousLateMinutes,
                a.NewLateMinutes,
                a.PreviousEarlyLeaveMinutes,
                a.NewEarlyLeaveMinutes,
                a.IsStatusOverridden,
                a.Reason,
                a.SourceScreen,
                a.AdjustedByUserId,
                a.AdjustedByUsername,
                a.AdjustedByName,
                a.AdjustedByRole,
                a.CreatedAt))
            .ToListAsync(ct);

        return Result.Success<IReadOnlyList<AttendanceAdjustmentAuditResponse>>(items);
    }

    /// <summary>
    /// Tính ngày Thứ Hai đầu tuần hiện tại chứa <paramref name="today"/> (phục vụ kiểm tra khóa dữ liệu công từ tuần trước trở về trước).
    /// </summary>
    public static DateOnly GetStartOfCurrentWeek(DateOnly today)
    {
        // Sunday = 0 (lùi 6 ngày về Thứ 2), Monday = 1..Saturday = 6 (lùi dayOfWeek - 1 ngày)
        var dayOfWeek = (int)today.DayOfWeek;
        var daysFromMonday = dayOfWeek == 0 ? 6 : dayOfWeek - 1;
        return today.AddDays(-daysFromMonday);
    }

    /// <summary>
    /// Kiểm tra quyền điều chỉnh/bổ sung/hủy bản ghi chấm công theo 4 quy tắc bảo mật nghiệp vụ:
    /// (1) Vai trò phải thuộc ADMIN, HR hoặc DEPT_LEAD;
    /// (2) DEPT_LEAD chỉ được sửa cho nhân sự cùng phòng ban;
    /// (3) Không cho phép sửa/bổ sung công của ngày trong tương lai;
    /// (4) Dữ liệu trước Thứ Hai tuần hiện tại bị khóa lịch sử — chỉ ADMIN mới có quyền can thiệp.
    /// Trả về <c>null</c> nếu hợp lệ, hoặc <see cref="Error"/> nếu vi phạm.
    /// </summary>
    public static Error? ValidateAdjustmentAuthorization(
        ActorContext actor,
        Guid targetDepartmentId,
        DateOnly workDate,
        DateOnly? referenceToday = null)
    {
        // Quy tắc 1: Chặn các vai trò không có thẩm quyền (ví dụ SECURITY)
        if (!AllowedAdjustmentRoles.Contains(actor.Role))
        {
            return new Error("FORBIDDEN_ROLE", "Chỉ ADMIN, HR hoặc Trưởng bộ phận (DEPT_LEAD) mới có quyền điều chỉnh/hủy công.");
        }

        // Quy tắc 2: Cô lập phòng ban đối với Trưởng bộ phận
        if (string.Equals(actor.Role, "DEPT_LEAD", StringComparison.OrdinalIgnoreCase))
        {
            if (!actor.DepartmentId.HasValue || actor.DepartmentId.Value != targetDepartmentId)
            {
                return new Error("FORBIDDEN_DEPARTMENT", "Trưởng bộ phận chỉ được phép chỉnh sửa hoặc hủy công cho nhân sự thuộc phòng ban của mình.");
            }
        }

        // Quy tắc 3: Không cho phép chỉnh sửa/bổ sung công của ngày tương lai
        var today = referenceToday ?? VietnamDateTime.Today;
        if (workDate > today)
        {
            return new Error("INVALID_WORK_DATE", "Không thể chỉnh sửa hoặc bổ sung công cho ngày trong tương lai.");
        }

        // Quy tắc 4: Khóa dữ liệu lịch sử trước Thứ Hai tuần hiện tại (chỉ ADMIN được phép mở khóa)
        var currentWeekStart = GetStartOfCurrentWeek(today);
        if (workDate < currentWeekStart && !string.Equals(actor.Role, "ADMIN", StringComparison.OrdinalIgnoreCase))
        {
            return new Error(
                "FORBIDDEN_HISTORICAL_LOCK",
                $"Dữ liệu công từ tuần trước trở về trước (trước ngày {currentWeekStart:dd/MM/yyyy}) đã bị khóa. Chỉ Quản trị viên (ADMIN) mới có quyền chỉnh sửa hoặc hủy.");
        }

        return null;
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: chọn ca làm việc theo thứ tự ưu tiên:
    /// (1) Ca chỉ định tường minh (<paramref name="requestedShiftId"/>) -> (2) Ca mặc định của nhân viên -> (3) Ca mặc định toàn công ty.
    /// </summary>
    private async Task<Shift?> ResolveShiftAsync(Guid? requestedShiftId, Guid? defaultShiftId, CancellationToken ct)
    {
        Shift? shift = null;
        if (requestedShiftId.HasValue)
        {
            shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == requestedShiftId.Value, ct);
        }

        if (shift is null && defaultShiftId.HasValue)
        {
            shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == defaultShiftId.Value, ct);
        }

        return shift ?? await dbContext.Shifts.OrderByDescending(s => s.IsDefault).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: tính khung giờ làm việc thực tế (<c>EffectiveStartTime</c>, <c>EffectiveEndTime</c>) của nhân viên trong ngày <paramref name="workDate"/>
    /// sau khi trừ các đơn nghỉ phép đã duyệt trùng đầu ca (ví dụ xin nghỉ buổi sáng -> giờ vào ca đẩy sang chiều)
    /// hoặc trùng cuối ca (ví dụ xin nghỉ buổi chiều -> giờ tan ca kéo sớm về trưa).
    /// </summary>
    private async Task<(TimeOnly EffectiveStartTime, TimeOnly EffectiveEndTime)> ResolveEffectiveShiftWindowAsync(
        Guid employeeId,
        DateOnly workDate,
        Shift shift,
        CancellationToken ct)
    {
        // Lấy tất cả đơn nghỉ phép đã APPROVED bao phủ ngày workDate
        var approvedLeavesToday = await dbContext.LeaveRequests
            .Where(l => l.EmployeeId == employeeId &&
                        l.ApprovalStatus == "APPROVED" &&
                        l.StartDate <= workDate &&
                        l.EndDate >= workDate)
            .ToListAsync(ct);

        var effectiveStartTime = shift.StartTime;
        var effectiveEndTime = shift.EndTime;

        // Vòng 1: Nếu có đơn nghỉ bao phủ mốc bắt đầu ca -> tịnh tiến effectiveStartTime về cuối khung nghỉ
        foreach (var lv in approvedLeavesToday.OrderBy(x => x.StartDate).ThenBy(x => x.StartTime))
        {
            var dayStart = lv.StartDate < workDate ? TimeOnly.MinValue : lv.StartTime;
            var dayEnd = lv.EndDate > workDate ? TimeOnly.MaxValue : lv.EndTime;
            if (dayStart <= effectiveStartTime && dayEnd > effectiveStartTime)
            {
                effectiveStartTime = dayEnd < shift.EndTime ? dayEnd : shift.EndTime;
            }
        }

        // Vòng 2: Nếu có đơn nghỉ bao phủ mốc kết thúc ca -> kéo lùi effectiveEndTime về đầu khung nghỉ
        foreach (var lv in approvedLeavesToday.OrderByDescending(x => x.EndDate).ThenByDescending(x => x.EndTime))
        {
            var dayStart = lv.StartDate < workDate ? TimeOnly.MinValue : lv.StartTime;
            var dayEnd = lv.EndDate > workDate ? TimeOnly.MaxValue : lv.EndTime;
            if (dayEnd >= effectiveEndTime && dayStart < effectiveEndTime)
            {
                effectiveEndTime = dayStart > shift.StartTime ? dayStart : shift.StartTime;
            }
        }

        return (effectiveStartTime, effectiveEndTime);
    }

    /// <summary>Record nội bộ đóng gói kết quả tính toán lại giờ vào/ra, trạng thái và phút đi muộn/về sớm khi chỉnh sửa thủ công.</summary>
    private sealed record EvaluatedAttendance(
        DateTimeOffset? CheckInTimeUtc,
        DateTimeOffset? CheckOutTimeUtc,
        string Status,
        int LateMinutes,
        int EarlyLeaveMinutes);

    /// <summary>
    /// Hàm hỗ trợ nội bộ: kiểm tra tính hợp lệ và tính toán lại trạng thái công (<c>ON_TIME</c>/<c>LATE</c>/<c>EARLY_LEAVE</c>/<c>ABSENT</c>/<c>REVOKED</c>)
    /// khi HR/Admin chỉnh sửa hoặc tạo công bù; hỗ trợ cả chế độ tính tự động theo giờ vào/ra lẫn chế độ ghi đè trạng thái (<paramref name="isStatusOverridden"/>).
    /// </summary>
    private async Task<Result<EvaluatedAttendance>> EvaluateAdjustedAttendanceAsync(
        Guid employeeId,
        DateOnly workDate,
        Shift shift,
        DateTimeOffset? checkInTime,
        DateTimeOffset? checkOutTime,
        bool isStatusOverridden,
        string? overrideStatus,
        int? overrideLateMinutes,
        int? overrideEarlyLeaveMinutes,
        CancellationToken ct)
    {
        // Bước 1: Chuẩn hóa giờ vào/ra sang UTC và chặn trường hợp Check-out <= Check-in
        var checkInUtc = checkInTime?.ToUniversalTime();
        var checkOutUtc = checkOutTime?.ToUniversalTime();

        if (checkInUtc.HasValue && checkOutUtc.HasValue && checkOutUtc.Value <= checkInUtc.Value)
        {
            return Result.Failure<EvaluatedAttendance>(
                new Error("INVALID_TIME_RANGE", "Giờ ra (Check-out) phải lớn hơn giờ vào (Check-in)."));
        }

        // Bước 2: Lấy khung giờ ca hiệu lực (đã xét đơn nghỉ phép nửa buổi nếu có)
        var (effectiveStartTime, effectiveEndTime) = await ResolveEffectiveShiftWindowAsync(
            employeeId,
            workDate,
            shift,
            ct);

        string computedStatus;
        int computedLateMinutes = 0;
        int computedEarlyLeaveMinutes = 0;

        // Bước 3: Tính trạng thái & phút vi phạm tự động từ giờ vào/ra (theo múi giờ Việt Nam)
        if (!checkInUtc.HasValue)
        {
            // Có Check-out nhưng thiếu Check-in và không ghi đè trạng thái -> báo lỗi nhập liệu
            if (checkOutUtc.HasValue && !isStatusOverridden)
            {
                return Result.Failure<EvaluatedAttendance>(
                    new Error("CHECKIN_REQUIRED", "Vui lòng nhập giờ vào (Check-in) khi đã có giờ ra (Check-out)."));
            }

            computedStatus = "ABSENT";
        }
        else
        {
            var checkInLocal = VietnamDateTime.ToVietnamTimeOnly(checkInUtc.Value);
            var latestAllowedTime = effectiveStartTime.AddMinutes(shift.GraceMinutes);
            var isLate = checkInLocal > latestAllowedTime;
            computedLateMinutes = isLate
                ? Math.Max(1, (int)Math.Ceiling((checkInLocal - effectiveStartTime).TotalMinutes))
                : 0;
            computedStatus = isLate ? "LATE" : "ON_TIME";

            if (checkOutUtc.HasValue)
            {
                var checkOutLocal = VietnamDateTime.ToVietnamTimeOnly(checkOutUtc.Value);
                if (checkOutLocal < effectiveEndTime)
                {
                    computedEarlyLeaveMinutes = Math.Max(1, (int)Math.Ceiling((effectiveEndTime - checkOutLocal).TotalMinutes));
                    if (computedStatus == "ON_TIME")
                    {
                        computedStatus = "EARLY_LEAVE";
                    }
                }
            }
        }

        // Bước 4: Nếu người dùng không bật chế độ ghi đè trạng thái -> trả về kết quả tính tự động
        if (!isStatusOverridden)
        {
            return Result.Success(new EvaluatedAttendance(
                checkInUtc,
                checkOutUtc,
                computedStatus,
                computedLateMinutes,
                computedEarlyLeaveMinutes));
        }

        // Bước 5: Chế độ ghi đè trạng thái (Override) -> kiểm tra hợp lệ và chuẩn hóa phút vi phạm theo từng trạng thái
        var normalizedOverride = (overrideStatus ?? string.Empty).Trim().ToUpperInvariant();
        if (!AllowedAttendanceStatuses.Contains(normalizedOverride))
        {
            return Result.Failure<EvaluatedAttendance>(
                new Error("INVALID_STATUS", $"Trạng thái ghi đè '{overrideStatus}' không hợp lệ."));
        }

        if (normalizedOverride == "ABSENT")
        {
            // Ép sang ABSENT thì xóa giờ vào/ra và reset phút muộn/về sớm về 0
            return Result.Success(new EvaluatedAttendance(null, null, "ABSENT", 0, 0));
        }

        if (normalizedOverride == "REVOKED")
        {
            // Ép sang REVOKED giữ nguyên giờ vào/ra đối chứng nhưng đặt phút vi phạm = 0
            return Result.Success(new EvaluatedAttendance(checkInUtc, checkOutUtc, "REVOKED", 0, 0));
        }

        if (normalizedOverride == "ON_TIME")
        {
            return Result.Success(new EvaluatedAttendance(
                checkInUtc,
                checkOutUtc,
                "ON_TIME",
                Math.Max(0, overrideLateMinutes ?? 0),
                Math.Max(0, overrideEarlyLeaveMinutes ?? 0)));
        }

        return Result.Success(new EvaluatedAttendance(
            checkInUtc,
            checkOutUtc,
            normalizedOverride,
            Math.Max(0, overrideLateMinutes ?? computedLateMinutes),
            Math.Max(0, overrideEarlyLeaveMinutes ?? computedEarlyLeaveMinutes)));
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: chuẩn hóa tên màn hình nguồn gọi thao tác điều chỉnh công (chữ hoa, tối đa 50 ký tự) để lưu vào Audit Log.
    /// </summary>
    private static string? NormalizeSourceScreen(string? sourceScreen)
    {
        if (string.IsNullOrWhiteSpace(sourceScreen))
        {
            return null;
        }

        var trimmed = sourceScreen.Trim().ToUpperInvariant();
        return trimmed.Length > 50 ? trimmed[..50] : trimmed;
    }

    /// <summary>
    /// Tải ảnh chụp bằng chứng lúc chấm công tại Kiosk lên Object Storage (R2/MinIO),
    /// gắn khóa lưu trữ (<c>CheckinSnapshotKey</c>) vào bản ghi <c>AttendanceLog</c> và trả về Presigned URL.
    /// </summary>
    public async Task<Result<AttendanceSnapshotUploadResponse>> UploadAttendanceSnapshotAsync(
        Guid attendanceLogId,
        Stream fileStream,
        string contentType,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra bản ghi chấm công tồn tại
        var log = await dbContext.AttendanceLogs.FirstOrDefaultAsync(x => x.Id == attendanceLogId, ct);
        if (log is null)
        {
            return Result.Failure<AttendanceSnapshotUploadResponse>(
                new Error("ATTENDANCE_LOG_NOT_FOUND", "Không tìm thấy bản ghi chấm công để đính kèm ảnh chụp."));
        }

        // Bước 2: Đẩy ảnh lên Object Storage theo đường dẫn phân thư mục theo ngày công
        var objectKey = $"attendance_snapshots/{log.WorkDate:yyyy-MM-dd}/{log.EmployeeCode.ToLowerInvariant()}_{log.Id:N}.jpg";
        var savedKey = await objectStorage.UploadFileAsync(objectKey, fileStream, contentType, ct);

        // Bước 3: Lưu objectKey vào DB và ký Presigned URL 15 phút
        log.CheckinSnapshotKey = savedKey;
        await dbContext.SaveChangesAsync(ct);

        var presignedUrl = await objectStorage.GetPresignedUrlAsync(savedKey, DefaultPresignedExpiryMinutes, ct);

        return Result.Success(new AttendanceSnapshotUploadResponse(
            log.Id,
            log.EmployeeCode,
            savedKey,
            presignedUrl,
            DefaultPresignedExpiryMinutes));
    }

    /// <summary>
    /// Tạo mới đơn nghỉ phép / công vụ / nghỉ đột xuất (mặc định được duyệt APPROVED ngay do HR/Quản lý tạo).
    /// Tự động dọn các bản ghi chấm công bị trùng khung giờ nghỉ, lưu DB rồi phát đồng thời sự kiện tạo đơn &amp; gỡ công sang Reporting.
    /// </summary>
    public async Task<Result<LeaveRequestResponse>> CreateLeaveRequestAsync(
        CreateLeaveRequestDto request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra hợp lệ ngày/giờ, loại nghỉ, chống trùng với đơn nghỉ cũ và tạo entity LeaveRequest
        var prepared = await PrepareLeaveEntityAsync(request, excludeLeaveId: null, ct);
        if (prepared.IsFailure)
        {
            return Result.Failure<LeaveRequestResponse>(prepared.Error);
        }

        // Bước 2: Thêm đơn nghỉ phép và tự động dọn/xóa các log chấm công (ABSENT/Check-in/Check-out) nằm trong khoảng nghỉ
        var (leave, employee) = prepared.Value;
        dbContext.LeaveRequests.Add(leave);
        var removedEvents = await CleanupOverlappingAttendanceLogsAsync(leave, employee, ct);
        await dbContext.SaveChangesAsync(ct);

        // Bước 3: Phát Integration Event tạo đơn nghỉ phép và các sự kiện gỡ log chấm công (nếu có) sau khi commit DB
        await PublishLeaveCreatedEventAsync(leave, employee, ct);
        foreach (var removedEvt in removedEvents)
        {
            await eventBus.PublishAsync(removedEvt, ct);
        }

        return Result.Success(MapLeaveResponse(leave, employee.EmployeeCode, employee.FullName));
    }

    /// <summary>
    /// Hủy một đơn nghỉ phép đang còn hiệu lực (chuyển <c>ApprovalStatus</c> sang <c>CANCELLED</c>).
    /// </summary>
    public async Task<Result<LeaveRequestResponse>> CancelLeaveRequestAsync(
        Guid leaveRequestId,
        CancellationToken ct = default)
    {
        var leave = await dbContext.LeaveRequests.FirstOrDefaultAsync(l => l.Id == leaveRequestId, ct);
        if (leave is null)
        {
            return Result.Failure<LeaveRequestResponse>(
                new Error("LEAVE_NOT_FOUND", "Không tìm thấy đơn xin nghỉ phép cần hủy."));
        }

        // Chặn hủy lặp nếu đơn đã bị CANCELLED hoặc REJECTED trước đó
        if (leave.ApprovalStatus is "CANCELLED" or "REJECTED")
        {
            return Result.Failure<LeaveRequestResponse>(
                new Error("LEAVE_ALREADY_CLOSED", $"Đơn nghỉ phép đang ở trạng thái '{leave.ApprovalStatus}', không thể hủy."));
        }

        leave.ApprovalStatus = "CANCELLED";
        await dbContext.SaveChangesAsync(ct);

        var emp = await employeeLookup.GetByIdAsync(leave.EmployeeId, ct);
        return Result.Success(MapLeaveResponse(leave, emp?.EmployeeCode, emp?.FullName));
    }

    /// <summary>
    /// Thay thế/điều chỉnh đơn nghỉ phép hiện có theo mẫu bất biến (Immutable Replacement):
    /// chuyển đơn cũ sang <c>CANCELLED</c>, tạo đơn mới thay thế (bỏ qua đơn cũ khi kiểm tra trùng giờ),
    /// dọn log chấm công bị trùng với đơn mới và phát sự kiện đồng bộ.
    /// </summary>
    public async Task<Result<LeaveRequestResponse>> ReplaceLeaveRequestAsync(
        Guid leaveRequestId,
        CreateLeaveRequestDto request,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm đơn cũ và xác minh đơn cũ chưa bị đóng (CANCELLED/REJECTED)
        var existingLeave = await dbContext.LeaveRequests.FirstOrDefaultAsync(l => l.Id == leaveRequestId, ct);
        if (existingLeave is null)
        {
            return Result.Failure<LeaveRequestResponse>(
                new Error("LEAVE_NOT_FOUND", "Không tìm thấy đơn xin nghỉ phép cần thay thế."));
        }

        if (existingLeave.ApprovalStatus is "CANCELLED" or "REJECTED")
        {
            return Result.Failure<LeaveRequestResponse>(
                new Error("LEAVE_CANNOT_BE_REPLACED", $"Đơn nghỉ phép đang ở trạng thái '{existingLeave.ApprovalStatus}', không thể thay thế."));
        }

        // Bước 2: Đảm bảo đơn thay thế thuộc đúng cùng nhân viên của đơn cũ
        var normalizedRequest = request.EmployeeId == Guid.Empty
            ? request with { EmployeeId = existingLeave.EmployeeId }
            : request;

        if (normalizedRequest.EmployeeId != existingLeave.EmployeeId)
        {
            return Result.Failure<LeaveRequestResponse>(
                new Error("EMPLOYEE_MISMATCH", "Không thể thay thế đơn nghỉ phép cho một nhân viên khác."));
        }

        // Bước 3: Kiểm tra hợp lệ đơn mới (truyền excludeLeaveId = leaveRequestId để không tự báo trùng với chính đơn cũ)
        var prepared = await PrepareLeaveEntityAsync(normalizedRequest, excludeLeaveId: leaveRequestId, ct);
        if (prepared.IsFailure)
        {
            return Result.Failure<LeaveRequestResponse>(prepared.Error);
        }

        // Bước 4: Đánh dấu đơn cũ CANCELLED, thêm đơn mới, dọn log chấm công trùng lặp và commit trong cùng 1 transaction
        var (newLeave, employee) = prepared.Value;
        existingLeave.ApprovalStatus = "CANCELLED";
        dbContext.LeaveRequests.Add(newLeave);
        var removedEvents = await CleanupOverlappingAttendanceLogsAsync(newLeave, employee, ct);
        await dbContext.SaveChangesAsync(ct);

        // Bước 5: Phát Integration Events sau khi lưu DB thành công
        await PublishLeaveCreatedEventAsync(newLeave, employee, ct);
        foreach (var removedEvt in removedEvents)
        {
            await eventBus.PublishAsync(removedEvt, ct);
        }

        return Result.Success(MapLeaveResponse(newLeave, employee.EmployeeCode, employee.FullName));
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: tự động dọn các bản ghi chấm công bị chồng lấn khi tạo đơn nghỉ phép mới (trừ loại <c>OFFICIAL_DUTY</c> đi công tác):
    /// - Nếu ngày đó bị đánh dấu <c>ABSENT</c> (không có Check-in) -> xóa bỏ bản ghi ABSENT.
    /// - Nếu giờ Check-in nằm trong khoảng nghỉ phép -> xóa bỏ bản ghi chấm công đó.
    /// - Nếu chỉ có giờ Check-out rơi vào khoảng nghỉ phép (nghỉ buổi chiều) -> xóa Check-out và gỡ lỗi về sớm.
    /// Trả về danh sách sự kiện <see cref="AttendanceLogRemovedIntegrationEvent"/> để phát sau khi <c>SaveChangesAsync</c>.
    /// </summary>
    private async Task<List<AttendanceLogRemovedIntegrationEvent>> CleanupOverlappingAttendanceLogsAsync(
        LeaveRequest leave,
        EmployeeContractDto employee,
        CancellationToken ct)
    {
        var removedEvents = new List<AttendanceLogRemovedIntegrationEvent>();

        // Đơn đi công tác (OFFICIAL_DUTY) vẫn cho phép giữ dữ liệu chấm công bình thường -> không dọn
        if (string.Equals(leave.LeaveType, "OFFICIAL_DUTY", StringComparison.OrdinalIgnoreCase))
        {
            return removedEvents;
        }

        var leaveStart = leave.StartDate.ToDateTime(leave.StartTime);
        var leaveEnd = leave.EndDate.ToDateTime(leave.EndTime);

        var logs = await dbContext.AttendanceLogs
            .Where(x => x.EmployeeId == leave.EmployeeId &&
                        x.WorkDate >= leave.StartDate &&
                        x.WorkDate <= leave.EndDate)
            .ToListAsync(ct);

        foreach (var log in logs)
        {
            // Trường hợp 1: Bản ghi ABSENT tự động chốt cuối ngày -> xóa vì nhân viên thực tế có phép
            if (log.Status == "ABSENT" && !log.CheckInTime.HasValue)
            {
                dbContext.AttendanceLogs.Remove(log);
                removedEvents.Add(new AttendanceLogRemovedIntegrationEvent(
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    log.Id,
                    log.EmployeeId,
                    log.EmployeeCode,
                    employee.DepartmentId,
                    log.WorkDate,
                    log.Status,
                    log.LateMinutes,
                    employee.DepartmentCode,
                    leave.Reason));
                continue;
            }

            // Trường hợp 2: Giờ Check-in (giờ VN) rơi gọn vào khoảng nghỉ phép -> gỡ bản ghi chấm công
            if (log.CheckInTime.HasValue)
            {
                var checkInLocal = VietnamDateTime.ToVietnamDateOnly(log.CheckInTime.Value)
                    .ToDateTime(VietnamDateTime.ToVietnamTimeOnly(log.CheckInTime.Value));

                if (leaveStart <= checkInLocal && checkInLocal <= leaveEnd)
                {
                    dbContext.AttendanceLogs.Remove(log);
                    removedEvents.Add(new AttendanceLogRemovedIntegrationEvent(
                        Guid.NewGuid(),
                        DateTimeOffset.UtcNow,
                        log.Id,
                        log.EmployeeId,
                        log.EmployeeCode,
                        employee.DepartmentId,
                        log.WorkDate,
                        log.Status,
                        log.LateMinutes,
                        employee.DepartmentCode,
                        leave.Reason));
                    continue;
                }
            }

            // Trường hợp 3: Chỉ có giờ Check-out rơi vào khoảng nghỉ (ví dụ nghỉ chiều) -> xóa Check-out & bỏ cờ EARLY_LEAVE
            if (log.CheckOutTime.HasValue)
            {
                var checkOutLocal = VietnamDateTime.ToVietnamDateOnly(log.CheckOutTime.Value)
                    .ToDateTime(VietnamDateTime.ToVietnamTimeOnly(log.CheckOutTime.Value));

                if (leaveStart <= checkOutLocal && checkOutLocal <= leaveEnd)
                {
                    log.CheckOutTime = null;
                    log.EarlyLeaveMinutes = 0;
                    if (log.Status == "EARLY_LEAVE")
                    {
                        log.Status = log.LateMinutes > 0 ? "LATE" : "ON_TIME";
                    }
                    log.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
        }

        return removedEvents;
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: xác thực và dựng entity <see cref="LeaveRequest"/> trước khi lưu (dùng chung cho Tạo mới và Thay thế đơn):
    /// kiểm tra ngày bắt đầu/kết thúc, loại nghỉ phép, nhân viên hoạt động, lấy giờ mặc định theo ca,
    /// kiểm tra không trùng khung giờ liên tục với các đơn khác và tự động xác định hưởng lương (<c>IsPaid</c>).
    /// </summary>
    private async Task<Result<(LeaveRequest Leave, EmployeeContractDto Employee)>> PrepareLeaveEntityAsync(
        CreateLeaveRequestDto request,
        Guid? excludeLeaveId,
        CancellationToken ct)
    {
        // Bước 1: Kiểm tra ngày kết thúc không nhỏ hơn ngày bắt đầu và loại nghỉ phép thuộc danh sách AllowedLeaveTypes
        if (request.EndDate < request.StartDate)
        {
            return Result.Failure<(LeaveRequest, EmployeeContractDto)>(
                new Error("INVALID_DATE_RANGE", "Ngày kết thúc nghỉ phép không được nhỏ hơn ngày bắt đầu."));
        }

        var normalizedLeaveType = string.IsNullOrWhiteSpace(request.LeaveType)
            ? "ANNUAL_LEAVE"
            : request.LeaveType.Trim().ToUpperInvariant();

        if (!AllowedLeaveTypes.Contains(normalizedLeaveType))
        {
            return Result.Failure<(LeaveRequest, EmployeeContractDto)>(
                new Error("INVALID_LEAVE_TYPE", $"Loại nghỉ phép '{request.LeaveType}' không hợp lệ."));
        }

        // Bước 2: Xác minh nhân viên tồn tại và đang hoạt động
        var employee = await employeeLookup.GetByIdAsync(request.EmployeeId, ct);
        if (employee is null || !employee.IsActive)
        {
            return Result.Failure<(LeaveRequest, EmployeeContractDto)>(
                new Error("EMPLOYEE_NOT_FOUND", "Không tìm thấy hồ sơ nhân viên hoặc nhân viên đã ngừng làm việc."));
        }

        // Bước 3: Lấy ca làm việc của nhân viên (hoặc ca mặc định) để gán giờ bắt đầu/kết thúc mặc định khi nghỉ cả ngày
        Shift? shift = null;
        if (employee.DefaultShiftId.HasValue)
        {
            shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == employee.DefaultShiftId.Value, ct);
        }

        shift ??= await dbContext.Shifts.OrderByDescending(s => s.IsDefault).FirstOrDefaultAsync(ct);

        var resolvedStartTime = request.StartTime ?? shift?.StartTime ?? new TimeOnly(8, 0);
        var resolvedEndTime = request.EndTime ?? shift?.EndTime ?? new TimeOnly(17, 30);

        if (request.StartDate == request.EndDate && resolvedEndTime <= resolvedStartTime)
        {
            return Result.Failure<(LeaveRequest, EmployeeContractDto)>(
                new Error("INVALID_TIME_RANGE", "Giờ kết thúc phải lớn hơn giờ bắt đầu khi đăng ký trong cùng một ngày."));
        }

        // Bước 4: Kiểm tra chồng lấn khoảng thời gian liên tục [StartDate+StartTime, EndDate+EndTime] với các đơn còn hiệu lực
        var overlapQuery = dbContext.LeaveRequests
            .Where(l => l.EmployeeId == request.EmployeeId &&
                        l.ApprovalStatus != "REJECTED" &&
                        l.ApprovalStatus != "CANCELLED" &&
                        l.StartDate <= request.EndDate &&
                        l.EndDate >= request.StartDate);

        if (excludeLeaveId.HasValue)
        {
            overlapQuery = overlapQuery.Where(l => l.Id != excludeLeaveId.Value);
        }

        var reqStartDt = request.StartDate.ToDateTime(resolvedStartTime);
        var reqEndDt = request.EndDate.ToDateTime(resolvedEndTime);
        var candidateLeaves = await overlapQuery.ToListAsync(ct);
        var overlappingLeave = candidateLeaves.FirstOrDefault(l =>
        {
            var existStartDt = l.StartDate.ToDateTime(l.StartTime);
            var existEndDt = l.EndDate.ToDateTime(l.EndTime);
            return existStartDt < reqEndDt && existEndDt > reqStartDt;
        });

        if (overlappingLeave is not null)
        {
            return Result.Failure<(LeaveRequest, EmployeeContractDto)>(
                new Error(
                    "LEAVE_OVERLAP",
                    $"Nhân viên đã có đơn nghỉ phép trùng khung giờ ({overlappingLeave.StartDate:dd/MM/yyyy} - {overlappingLeave.EndDate:dd/MM/yyyy}, {overlappingLeave.StartTime:HH\\:mm} - {overlappingLeave.EndTime:HH\\:mm}). Vui lòng hủy hoặc điều chỉnh đơn cũ."));
        }

        // Bước 5: Quy định hưởng lương mặc định theo loại nghỉ phép (Công tác = có lương; Nghỉ không lương/đột xuất = không lương)
        bool isPaid = normalizedLeaveType switch
        {
            "OFFICIAL_DUTY" => true,
            "SUDDENLY_ALLOWED_LEAVE" => false,
            "UNPAID_LEAVE" => false,
            _ => request.IsPaid ?? true
        };

        var leave = new LeaveRequest
        {
            EmployeeId = request.EmployeeId,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            StartTime = resolvedStartTime,
            EndTime = resolvedEndTime,
            LeaveType = normalizedLeaveType,
            IsPaid = isPaid,
            Reason = request.Reason,
            ApprovalStatus = "APPROVED"
        };

        return Result.Success((leave, employee));
    }

    /// <summary>Hàm hỗ trợ nội bộ: phát sự kiện <see cref="LeaveRequestCreatedIntegrationEvent"/> sang Event Bus sau khi lưu đơn nghỉ phép.</summary>
    private Task PublishLeaveCreatedEventAsync(
        LeaveRequest leave,
        EmployeeContractDto employee,
        CancellationToken ct)
    {
        return eventBus.PublishAsync(new LeaveRequestCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            leave.Id,
            leave.EmployeeId,
            employee.EmployeeCode,
            employee.DepartmentId,
            leave.StartDate,
            leave.EndDate,
            leave.StartTime,
            leave.EndTime,
            leave.LeaveType,
            leave.IsPaid,
            leave.ApprovalStatus), ct);
    }

    /// <summary>Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="LeaveRequest"/> sang DTO <see cref="LeaveRequestResponse"/>.</summary>
    private static LeaveRequestResponse MapLeaveResponse(
        LeaveRequest leave,
        string? employeeCode,
        string? employeeName) => new(
            leave.Id,
            leave.EmployeeId,
            leave.StartDate,
            leave.EndDate,
            leave.StartTime,
            leave.EndTime,
            leave.LeaveType,
            leave.IsPaid,
            leave.Reason,
            leave.ApprovalStatus,
            leave.CreatedAt,
            employeeCode,
            employeeName);

    /// <summary>
    /// Lấy danh sách đơn nghỉ phép / công vụ (hỗ trợ lọc tùy chọn các đơn có hiệu lực trong ngày <paramref name="date"/>),
    /// sắp xếp ngày mới nhất lên đầu và bổ sung mã/họ tên nhân viên.
    /// </summary>
    public async Task<IReadOnlyList<LeaveRequestResponse>> GetLeaveRequestsAsync(
        DateOnly? date = null,
        CancellationToken ct = default)
    {
        var query = dbContext.LeaveRequests.AsQueryable();
        if (date.HasValue)
        {
            query = query.Where(l => l.StartDate <= date.Value && l.EndDate >= date.Value);
        }

        var leaves = await query
            .OrderByDescending(l => l.StartDate)
            .ThenByDescending(l => l.StartTime)
            .ToListAsync(ct);

        var responses = new List<LeaveRequestResponse>(leaves.Count);
        foreach (var l in leaves)
        {
            var emp = await employeeLookup.GetByIdAsync(l.EmployeeId, ct);
            responses.Add(new LeaveRequestResponse(
                l.Id,
                l.EmployeeId,
                l.StartDate,
                l.EndDate,
                l.StartTime,
                l.EndTime,
                l.LeaveType,
                l.IsPaid,
                l.Reason,
                l.ApprovalStatus,
                l.CreatedAt,
                emp?.EmployeeCode,
                emp?.FullName));
        }

        return responses;
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="ILeaveLookupContract"/>: kiểm tra tại thời điểm <paramref name="checkTimeUtc"/> (quy đổi sang giờ VN)
    /// nhân viên có đơn nghỉ phép hoặc công vụ (<c>OFFICIAL_DUTY</c>) đã duyệt hay không (được module Occupancy gọi để miễn trừ cảnh báo rời chỗ).
    /// </summary>
    public async Task<LeaveLookupResultDto> CheckApprovedLeaveAsync(
        Guid employeeId,
        DateTimeOffset checkTimeUtc,
        CancellationToken cancellationToken = default)
    {
        var checkDate = VietnamDateTime.ToVietnamDateOnly(checkTimeUtc);
        var checkTime = VietnamDateTime.ToVietnamTimeOnly(checkTimeUtc);

        var matched = await FindActiveLeaveAtAsync(
            employeeId,
            checkDate,
            checkTime,
            includeOfficialDuty: true,
            cancellationToken);

        if (matched is not null)
        {
            return new LeaveLookupResultDto(
                HasApprovedLeave: true,
                LeaveRequestId: matched.Id,
                EmployeeId: matched.EmployeeId,
                LeaveType: matched.LeaveType,
                IsPaid: matched.IsPaid,
                StartDate: matched.StartDate,
                EndDate: matched.EndDate,
                StartTime: matched.StartTime,
                EndTime: matched.EndTime);
        }

        return new LeaveLookupResultDto(
            HasApprovedLeave: false,
            LeaveRequestId: null,
            EmployeeId: employeeId,
            LeaveType: null,
            IsPaid: false,
            StartDate: null,
            EndDate: null,
            StartTime: null,
            EndTime: null);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: tìm đơn nghỉ phép <c>APPROVED</c> đang bao phủ đúng thời điểm (<paramref name="targetDate"/>, <paramref name="targetTime"/>).
    /// Ưu tiên đơn hưởng lương (<c>IsPaid = true</c>) và đơn tạo mới nhất; có cờ <paramref name="includeOfficialDuty"/> để loại trừ đơn công tác khi chặn chấm công.
    /// </summary>
    private async Task<LeaveRequest?> FindActiveLeaveAtAsync(
        Guid employeeId,
        DateOnly targetDate,
        TimeOnly targetTime,
        bool includeOfficialDuty,
        CancellationToken ct)
    {
        var targetDateTime = targetDate.ToDateTime(targetTime);
        var candidates = await dbContext.LeaveRequests
            .Where(l => l.EmployeeId == employeeId &&
                        l.ApprovalStatus == "APPROVED" &&
                        l.StartDate <= targetDate &&
                        l.EndDate >= targetDate)
            .OrderByDescending(l => l.IsPaid)
            .ThenByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(l =>
        {
            if (!includeOfficialDuty && string.Equals(l.LeaveType, "OFFICIAL_DUTY", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var leaveStart = l.StartDate.ToDateTime(l.StartTime);
            var leaveEnd = l.EndDate.ToDateTime(l.EndTime);
            return leaveStart <= targetDateTime && targetDateTime <= leaveEnd;
        });
    }

    /// <summary>
    /// Tiến trình chốt vắng mặt cuối ngày (FR-ATT-06 / US-ATT-03):
    /// Đối chiếu toàn bộ nhân sự đang hoạt động với danh sách đã có log chấm công trong ngày và danh sách có đơn nghỉ phép APPROVED.
    /// Nhân viên không thuộc cả 2 nhóm trên sẽ bị tạo bản ghi <c>ABSENT</c> và phát <see cref="AttendanceAbsentMarkedIntegrationEvent"/> sang Reporting.
    /// </summary>
    public async Task<Result<DailyAbsentProcessResponse>> MarkDailyAbsentEmployeesAsync(
        DateOnly? workDate = null,
        CancellationToken ct = default)
    {
        // Bước 1: Xác định ngày chốt (mặc định hôm nay theo giờ VN) và kiểm tra hệ thống đã có ca mặc định
        var targetDate = workDate ?? VietnamDateTime.Today;
        var defaultShift = await dbContext.Shifts
            .OrderByDescending(s => s.IsDefault)
            .FirstOrDefaultAsync(ct);

        if (defaultShift is null)
        {
            return Result.Failure<DailyAbsentProcessResponse>(
                new Error("SHIFT_NOT_CONFIGURED", "Hệ thống chưa cấu hình ca làm việc để chốt vắng mặt."));
        }

        // Bước 2: Tải 3 tập dữ liệu: toàn bộ nhân viên đang hoạt động, tập ID đã có log hôm nay, tập ID có đơn nghỉ phép hôm nay
        var activeEmployees = await employeeLookup.GetAllActiveAsync(ct);
        var existingLogEmpIds = (await dbContext.AttendanceLogs
            .Where(x => x.WorkDate == targetDate)
            .Select(x => x.EmployeeId)
            .ToListAsync(ct)).ToHashSet();

        var approvedLeaveEmpIds = (await dbContext.LeaveRequests
            .Where(l => l.ApprovalStatus == "APPROVED" &&
                        l.StartDate <= targetDate &&
                        l.EndDate >= targetDate)
            .Select(l => l.EmployeeId)
            .ToListAsync(ct)).ToHashSet();

        var absentCodes = new List<string>();
        var pendingAbsentEvents = new List<AttendanceAbsentMarkedIntegrationEvent>();
        int onLeaveCount = 0;

        // Bước 3: Duyệt từng nhân viên hoạt động -> bỏ qua nếu đã có công hoặc có đơn nghỉ phép; còn lại tạo bản ghi ABSENT
        foreach (var emp in activeEmployees)
        {
            if (existingLogEmpIds.Contains(emp.EmployeeId))
            {
                continue;
            }

            if (approvedLeaveEmpIds.Contains(emp.EmployeeId))
            {
                onLeaveCount++;
                continue;
            }

            var absentLog = new AttendanceLog
            {
                EmployeeId = emp.EmployeeId,
                EmployeeCode = emp.EmployeeCode,
                ShiftId = emp.DefaultShiftId ?? defaultShift.Id,
                WorkDate = targetDate,
                Status = "ABSENT",
                LateMinutes = 0,
                EarlyLeaveMinutes = 0,
                MatchConfidence = 0f
            };

            dbContext.AttendanceLogs.Add(absentLog);
            absentCodes.Add(emp.EmployeeCode);

            pendingAbsentEvents.Add(new AttendanceAbsentMarkedIntegrationEvent(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                absentLog.Id,
                emp.EmployeeId,
                emp.EmployeeCode,
                emp.DepartmentId,
                targetDate));
        }

        // Bước 4: Lưu toàn bộ bản ghi ABSENT vào DB trước rồi mới phát hàng loạt sự kiện sang Reporting
        if (pendingAbsentEvents.Count > 0)
        {
            await dbContext.SaveChangesAsync(ct);

            foreach (var evt in pendingAbsentEvents)
            {
                await eventBus.PublishAsync(evt, ct);
            }
        }

        return Result.Success(new DailyAbsentProcessResponse(
            targetDate,
            activeEmployees.Count,
            existingLogEmpIds.Count,
            onLeaveCount,
            absentCodes.Count,
            absentCodes));
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="AttendanceLog"/> sang DTO <see cref="AttendanceRecordResponse"/>
    /// và ký Presigned URL 15 phút cho ảnh chụp lúc chấm công (<c>CheckinSnapshotKey</c>) nếu có.
    /// </summary>
    private async Task<AttendanceRecordResponse> MapAttendanceRecordResponseAsync(
        AttendanceLog log,
        string fullName,
        bool isDebounced,
        string message,
        CancellationToken ct,
        Guid? departmentId = null,
        string? scanAction = null)
    {
        string? snapshotPresignedUrl = null;
        if (!string.IsNullOrWhiteSpace(log.CheckinSnapshotKey))
        {
            snapshotPresignedUrl = await objectStorage.GetPresignedUrlAsync(
                log.CheckinSnapshotKey,
                DefaultPresignedExpiryMinutes,
                ct);
        }

        return new AttendanceRecordResponse(
            log.Id,
            log.EmployeeId,
            log.EmployeeCode,
            fullName,
            log.ShiftId,
            log.WorkDate,
            log.CheckInTime,
            log.CheckOutTime,
            log.Status,
            log.LateMinutes,
            log.EarlyLeaveMinutes,
            log.MatchConfidence,
            isDebounced,
            message,
            log.CheckinSnapshotKey,
            snapshotPresignedUrl,
            log.IsManuallyAdjusted,
            log.AdjustmentReason,
            log.AdjustedByUserId,
            log.AdjustedByName,
            log.AdjustedAt,
            departmentId,
            scanAction);
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IWorkScheduleLookupContract"/>: kiểm tra nhân viên đã có lượt chấm công hợp lệ
    /// (không phải ABSENT hay REVOKED) trong ngày <paramref name="workDate"/> hoặc ngày hôm trước (hỗ trợ ca qua đêm) hay chưa.
    /// </summary>
    public async Task<bool> HasEmployeeCheckedInTodayAsync(
        Guid employeeId,
        DateOnly workDate,
        CancellationToken ct = default)
    {
        var previousDate = workDate.AddDays(-1);
        return await dbContext.AttendanceLogs
            .AnyAsync(x => x.EmployeeId == employeeId &&
                           (x.WorkDate == workDate || x.WorkDate == previousDate) &&
                           x.CheckInTime != null &&
                           x.Status != "ABSENT" &&
                           x.Status != "REVOKED", ct);
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IWorkScheduleLookupContract"/>: đánh giá tính hợp lệ khi nhân viên hiện diện tại văn phòng ở thời điểm <paramref name="presenceTimeUtc"/>.
    /// Hợp lệ (<c>IsAuthorizedToWork = true</c>) nếu thuộc 1 trong 3 trường hợp:
    /// (1) Đang trong ca hành chính (không phải cuối tuần và không phải ngày lễ);
    /// (2) Đang trong thời gian ân hạn sau tan ca (mặc định 20 phút);
    /// (3) Có đơn làm thêm giờ (OT) đã được phê duyệt khớp thời điểm hiện tại.
    /// </summary>
    public async Task<WorkScheduleValidationResult> ValidateEmployeePresenceTimeAsync(
        Guid employeeId,
        DateTimeOffset presenceTimeUtc,
        int gracePeriodMinutes = 20,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra nhân viên tồn tại và đang hoạt động
        var employee = await employeeLookup.GetByIdAsync(employeeId, ct);
        if (employee is null || !employee.IsActive)
        {
            return new WorkScheduleValidationResult(
                IsAuthorizedToWork: false,
                IsWithinDefaultShift: false,
                IsWithinGracePeriod: false,
                IsWithinApprovedOt: false,
                ShiftName: string.Empty,
                ShiftStart: null,
                ShiftEnd: null,
                ApprovedOtId: null,
                OtStart: null,
                OtEnd: null,
                SummaryMessage: "Nhân viên không tồn tại hoặc đã ngừng làm việc.");
        }

        // Bước 2: Lấy ca làm việc của nhân viên (hoặc ca mặc định công ty)
        Shift? shift = null;
        if (employee.DefaultShiftId.HasValue)
        {
            shift = await dbContext.Shifts.FirstOrDefaultAsync(s => s.Id == employee.DefaultShiftId.Value, ct);
        }
        shift ??= await dbContext.Shifts.OrderByDescending(s => s.IsDefault).FirstOrDefaultAsync(ct);

        // Bước 3: Quy đổi thời điểm hiện diện sang múi giờ Việt Nam (UTC+7) và kiểm tra cuối tuần / ngày lễ
        var localTime = presenceTimeUtc.ToOffset(TimeSpan.FromHours(7));
        var currentTime = TimeOnly.FromDateTime(localTime.DateTime);
        var workDate = DateOnly.FromDateTime(localTime.DateTime);
        var dayOfWeek = localTime.DayOfWeek;
        var isWeekend = dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        // Hỏi Module Security (qua IHolidayLookupContract) xem workDate có phải ngày lễ/nghỉ công ty không
        var isHoliday = holidayLookup is not null && await holidayLookup.IsHolidayAsync(workDate, ct);

        // Bước 4: Kiểm tra đơn làm thêm ngoài giờ (OT) đã được phê duyệt (APPROVED) qua IOvertimeLookupContract
        var otCheck = await overtimeLookup.CheckApprovedOvertimeAsync(employeeId, presenceTimeUtc, ct);

        // Bước 5: Kiểm tra khung ca hành chính chuẩn + thời gian ân hạn (cuối tuần và ngày lễ không tính là ca hành chính)
        bool isWithinShift = false;
        bool isWithinGrace = false;
        string shiftName = shift?.ShiftName ?? "Ca hành chính mặc định";
        TimeOnly? shiftStart = shift?.StartTime;
        TimeOnly? shiftEnd = shift?.EndTime;

        if (shift is not null && !isWeekend && !isHoliday)
        {
            // Cộng thêm thời gian ân hạn (mặc định 20 phút) sau giờ tan ca để nhân viên thu dọn ra về
            var graceEnd = shift.EndTime.AddMinutes(gracePeriodMinutes);
            if (shift.EndTime < shift.StartTime)
            {
                // Ca làm việc qua đêm (StartTime > EndTime)
                isWithinShift = currentTime >= shift.StartTime || currentTime <= shift.EndTime;
                isWithinGrace = !isWithinShift && currentTime > shift.EndTime && currentTime <= graceEnd;
            }
            else
            {
                isWithinShift = currentTime >= shift.StartTime && currentTime <= shift.EndTime;
                isWithinGrace = !isWithinShift && currentTime > shift.EndTime && currentTime <= graceEnd;
            }
        }

        // Bước 6: Tổng hợp kết luận và tạo câu thông báo giải thích chi tiết lý do hợp lệ / vi phạm
        bool isAuthorized = isWithinShift || isWithinGrace || otCheck.HasApprovedOvertime;

        string summary;
        if (otCheck.HasApprovedOvertime)
        {
            summary = $"Nhân viên có lịch làm thêm ngoài giờ (OT: {otCheck.StartTime:HH:mm} - {otCheck.EndTime:HH:mm}) đã được phê duyệt.";
        }
        else if (isWithinShift)
        {
            summary = $"Nhân viên đang trong ca làm việc ({shiftName}: {shiftStart:HH:mm} - {shiftEnd:HH:mm}).";
        }
        else if (isWithinGrace)
        {
            summary = $"Nhân viên đang trong thời gian ân hạn {gracePeriodMinutes} phút sau ca làm việc ({shiftEnd:HH:mm}).";
        }
        else if (isHoliday)
        {
            summary = $"Ngày lễ ({workDate:dd/MM/yyyy}): Nhân viên hiện diện nhưng chưa được phê duyệt làm thêm giờ (OT).";
        }
        else if (isWeekend)
        {
            summary = $"Ngày cuối tuần ({dayOfWeek}): Nhân viên hiện diện nhưng chưa được phê duyệt làm thêm giờ (OT).";
        }
        else
        {
            summary = $"Nhân viên hiện diện ngoài giờ làm việc ({currentTime:HH:mm}) mà chưa được phê duyệt làm thêm giờ (OT).";
        }

        return new WorkScheduleValidationResult(
            IsAuthorizedToWork: isAuthorized,
            IsWithinDefaultShift: isWithinShift,
            IsWithinGracePeriod: isWithinGrace,
            IsWithinApprovedOt: otCheck.HasApprovedOvertime,
            ShiftName: shiftName,
            ShiftStart: shiftStart,
            ShiftEnd: shiftEnd,
            ApprovedOtId: otCheck.OtRegistrationId,
            OtStart: otCheck.StartTime,
            OtEnd: otCheck.EndTime,
            SummaryMessage: summary);
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IWorkScheduleLookupContract"/>: trả về khung giờ nghỉ trưa (<c>LunchStart</c>, <c>LunchEnd</c>)
    /// theo ca làm việc của nhân viên (hoặc ca mặc định toàn công ty) để module Occupancy áp dụng cơ chế Lunchtime Mute.
    /// </summary>
    public async Task<(bool HasShift, TimeOnly? LunchStart, TimeOnly? LunchEnd)> GetEmployeeLunchWindowAsync(
        Guid? employeeId,
        CancellationToken ct = default)
    {
        // Ưu tiên lấy ca riêng của nhân viên (AsNoTracking để tối ưu hiệu năng đọc)
        Shift? shift = null;
        if (employeeId.HasValue)
        {
            var employee = await employeeLookup.GetByIdAsync(employeeId.Value, ct);
            if (employee?.DefaultShiftId is Guid shiftId)
            {
                shift = await dbContext.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == shiftId, ct);
            }
        }

        // Nếu nhân viên không có ca riêng -> lấy ca mặc định công ty
        shift ??= await dbContext.Shifts.AsNoTracking()
            .OrderByDescending(s => s.IsDefault)
            .FirstOrDefaultAsync(ct);

        if (shift is null)
        {
            return (false, null, null);
        }

        return (true, shift.LunchStart, shift.LunchEnd);
    }
}
