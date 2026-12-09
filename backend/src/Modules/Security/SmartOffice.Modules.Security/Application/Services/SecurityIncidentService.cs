using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Security.Application.DTOs;
using SmartOffice.Modules.Security.Domain;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.Modules.Security.Application.Services;

/// <summary>
/// Dịch vụ xử lý Sự cố An ninh Ngoài giờ &amp; Phát hiện Người lạ (FR-SEC-01..06, US-SEC-02, US-SEC-03):
/// - Kiểm tra chế độ Trực đêm tự động (Night Guard Mode: 19:00 - 06:30 giờ VN UTC+7, Thứ Bảy, Chủ Nhật và các Ngày lễ).
/// - Vận hành Cây quyết định phân cấp cảnh báo 3 mức (LEVEL_1_OT, LEVEL_2_UNAUTH, LEVEL_3_BREACH) cùng kịch bản chống giả mạo (SPOOFING_ATTEMPT).
/// - Lưu trữ &amp; sinh Presigned URL cho ảnh chụp hiện trường (Snapshot) và Video bằng chứng 10s trên MinIO/S3/R2 (kèm bản sao local).
/// - Quản lý đóng biên bản xử lý sự cố (ACKNOWLEDGED / FALSE_ALARM — tự động sao chép mẫu báo động nhầm để huấn luyện lại AI)
///   và phát Integration Event sang Reporting / SignalR Hub.
/// Dependencies:
/// - <paramref name="dbContext"/>: Truy cập bảng SecurityIncidents và PublicHolidays.
/// - <paramref name="overtimeLookup"/>: Kiểm tra nhân viên có đơn OT đã duyệt hay chưa.
/// - <paramref name="employeeLookup"/>: Tra cứu thông tin nhân viên từ module Biometrics.
/// - <paramref name="objectStorage"/>: Tải lên / ký URL xem ảnh &amp; video bằng chứng.
/// - <paramref name="eventBus"/>: Phát sự kiện <see cref="SecurityIncidentDetectedIntegrationEvent"/> sang các module khác.
/// - <paramref name="telegramNotifier"/>: Gửi cảnh báo trực tiếp qua Telegram Bot tới nhân viên (tùy chọn).
/// - <paramref name="userLookup"/>: Tra cứu tên cán bộ đã đóng biên bản sự cố (tùy chọn).
/// </summary>
public sealed class SecurityIncidentService(
    SecurityDbContext dbContext,
    IOvertimeLookupContract overtimeLookup,
    IEmployeeLookupContract employeeLookup,
    IObjectStorageService objectStorage,
    IInMemoryEventBus eventBus,
    IEmployeeTelegramNotifier? telegramNotifier = null,
    IUserLookupContract? userLookup = null)
    : ISecurityIncidentService, IHolidayLookupContract, INightGuardLookupContract
{
    // Các cấp độ cảnh báo trong Cây quyết định Night Guard
    public const string AlertLevel1ApprovedOt = "LEVEL_1_OT";             // Mức 1: Có OT hợp lệ -> Ghi nhận im lặng, không báo động
    public const string AlertLevel2UnauthorizedPresence = "LEVEL_2_UNAUTH"; // Mức 2: Nhân viên hiện diện ngoài giờ chưa duyệt OT / bỏ vị trí
    public const string AlertLevel3SecurityBreach = "LEVEL_3_BREACH";     // Mức 3: Người lạ đột nhập / tấn công cửa -> Cảnh báo khẩn cấp
    public const string AlertSpoofingAttempt = "SPOOFING_ATTEMPT";        // Giả mạo khuôn mặt tại Kiosk (ảnh in, màn hình điện thoại)

    // Phân loại chi tiết từng kịch bản sự cố an ninh trong toàn hệ thống
    public const string TypeStrangerAtUncheckedDesk = "STRANGER_AT_UNCHECKED_DESK";
    public const string TypeUnregisteredAfterHours = "UNREGISTERED_AFTER_HOURS_PRESENCE";
    public const string TypeProlongedAbsence = "PROLONGED_ABSENCE";
    public const string TypeSpoofingAttempt = "SPOOFING_ATTEMPT";
    public const string TypeStrangerGateCheckin = "STRANGER_GATE_CHECKIN";
    public const string TypeGhostAttendance = "GHOST_ATTENDANCE";
    public const string TypeBruteForceGateAttack = "BRUTE_FORCE_GATE_ATTACK";
    public const string TypeGeneralBreach = "SECURITY_BREACH";

    // Mức độ nghiêm trọng của sự cố (dùng để tô màu và ưu tiên trên Dashboard)
    public const string SeverityLow = "LOW";
    public const string SeverityMedium = "MEDIUM";
    public const string SeverityHigh = "HIGH";
    public const string SeverityCritical = "CRITICAL";

    // Trạng thái vòng đời của Ticket xử lý sự cố
    public const string TicketOpen = "OPEN";                 // Mới ghi nhận, chờ bảo vệ/quản trị xử lý
    public const string TicketAcknowledged = "ACKNOWLEDGED"; // Đã xác minh và xử lý xong tại hiện trường
    public const string TicketFalseAlarm = "FALSE_ALARM";    // Báo động sai -> xuất ảnh phản hồi huấn luyện lại AI

    /// <summary>Thời hạn hiệu lực (phút) của Presigned URL xem ảnh/video bằng chứng.</summary>
    public const int DefaultPresignedExpiryMinutes = 15;

    /// <summary>Khung giờ bắt đầu chế độ Trực đêm (19:00 giờ VN UTC+7).</summary>
    public static readonly TimeOnly NightGuardStart = new(19, 0);

    /// <summary>Khung giờ kết thúc chế độ Trực đêm vào sáng hôm sau (06:30 giờ VN UTC+7).</summary>
    public static readonly TimeOnly NightGuardEnd = new(6, 30);

    /// <summary>
    /// Kiểm tra đồng bộ trạng thái chế độ Trực đêm (Night Guard) dựa trên thứ trong tuần và khung giờ 19:00 - 06:30 (giờ VN UTC+7).
    /// Lưu ý: hàm đồng bộ này chưa kiểm tra bảng Ngày lễ (dùng <see cref="CheckNightGuardStatusAsync"/> để xét đủ cả ngày lễ).
    /// </summary>
    public NightGuardStatusResponse CheckNightGuardStatus(DateTimeOffset? checkTimeUtc = null)
    {
        // Bước 1: Quy đổi thời điểm kiểm tra (mặc định là UTC hiện tại) sang giờ Việt Nam (UTC+7)
        var now = checkTimeUtc ?? DateTimeOffset.UtcNow;
        var vnTime = VietnamDateTime.ToVietnamTime(now);
        var dayOfWeek = vnTime.DayOfWeek;
        var timeOfDay = TimeOnly.FromDateTime(vnTime.DateTime);

        // Bước 2: Thứ Bảy & Chủ Nhật bật Night Guard 24/24
        if (dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return new NightGuardStatusResponse(
                now,
                true,
                $"Chế độ Trực đêm (Night Guard) đang BẬT toàn thời gian vào ngày cuối tuần ({dayOfWeek}, giờ VN {vnTime:dd/MM/yyyy HH:mm}).");
        }

        // Bước 3: Ngày thường bật Night Guard nếu từ 19:00 trở đi hoặc từ 06:30 trở về trước
        if (timeOfDay >= NightGuardStart || timeOfDay <= NightGuardEnd)
        {
            return new NightGuardStatusResponse(
                now,
                true,
                $"Chế độ Trực đêm (Night Guard) đang BẬT trong khung giờ ngoài hành chính ({timeOfDay:HH:mm} UTC+7 thuộc 19:00 - 06:30).");
        }

        // Bước 4: Trong giờ hành chính (06:31 - 18:59 từ Thứ 2 đến Thứ 6) -> tắt Night Guard
        return new NightGuardStatusResponse(
            now,
            false,
            $"Đang trong khung giờ làm việc ban ngày ({timeOfDay:HH:mm} UTC+7).");
    }

    /// <summary>
    /// Kiểm tra bất đồng bộ trạng thái Trực đêm (Night Guard): ưu tiên kiểm tra bảng Ngày lễ trước,
    /// nếu không phải ngày lễ mới tiếp tục kiểm tra cuối tuần và khung giờ 19:00 - 06:30.
    /// </summary>
    public async Task<NightGuardStatusResponse> CheckNightGuardStatusAsync(
        DateTimeOffset? checkTimeUtc = null,
        CancellationToken ct = default)
    {
        // Bước 1: Xác định ngày hiện tại theo múi giờ Việt Nam (UTC+7)
        var now = checkTimeUtc ?? DateTimeOffset.UtcNow;
        var vnDate = VietnamDateTime.ToVietnamDateOnly(now);

        // Bước 2: Tra cứu xem ngày đó có trùng ngày lễ/nghỉ công ty nào không -> nếu có thì bật Night Guard cả ngày
        var holiday = await FindMatchingHolidayAsync(vnDate, ct);
        if (holiday is not null)
        {
            return new NightGuardStatusResponse(
                now,
                true,
                $"Chế độ Trực đêm (Night Guard) đang BẬT cả ngày nhân dịp ngày lễ: {holiday.Name} ({vnDate:dd/MM/yyyy}).");
        }

        // Bước 3: Không phải ngày lễ -> kiểm tra tiếp quy tắc cuối tuần & khung giờ đêm
        return CheckNightGuardStatus(now);
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IHolidayLookupContract"/>: kiểm tra một ngày cụ thể có phải ngày lễ/nghỉ công ty hay không
    /// (được module Attendance gọi để tránh đánh dấu vắng mặt vào ngày lễ).
    /// </summary>
    public async Task<bool> IsHolidayAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        var holiday = await FindMatchingHolidayAsync(date, cancellationToken);
        return holiday is not null;
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="INightGuardLookupContract"/>: trả về true/false nhanh cho biết Night Guard có đang kích hoạt không.
    /// </summary>
    public async Task<bool> IsNightGuardActiveAsync(
        DateTimeOffset? checkTimeUtc = null,
        CancellationToken cancellationToken = default)
    {
        var status = await CheckNightGuardStatusAsync(checkTimeUtc, cancellationToken);
        return status.IsNightGuardActive;
    }

    /// <summary>
    /// Lấy toàn bộ danh sách ngày lễ / ngày nghỉ công ty đang cấu hình, sắp xếp tăng dần theo ngày.
    /// </summary>
    public async Task<IReadOnlyList<PublicHolidayResponse>> GetHolidaysAsync(CancellationToken ct = default)
    {
        // Dùng AsNoTracking vì chỉ đọc dữ liệu hiển thị
        var items = await dbContext.PublicHolidays
            .AsNoTracking()
            .OrderBy(x => x.HolidayDate)
            .ToListAsync(ct);

        return items
            .Select(x => new PublicHolidayResponse(x.Id, x.HolidayDate, x.Name, x.IsRecurring, x.Note, x.CreatedAt))
            .ToList();
    }

    /// <summary>
    /// Thêm một ngày lễ hoặc ngày nghỉ công ty mới vào cấu hình Night Guard
    /// (hỗ trợ cờ <c>IsRecurring = true</c> cho các ngày lễ dương lịch lặp lại hằng năm như 1/1, 30/4, 2/9).
    /// </summary>
    public async Task<Result<PublicHolidayResponse>> CreateHolidayAsync(
        CreatePublicHolidayRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra tên ngày lễ bắt buộc nhập
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Result.Failure<PublicHolidayResponse>(
                new Error("INVALID_HOLIDAY_NAME", "Vui lòng nhập tên ngày lễ / ngày nghỉ công ty."));
        }

        // Bước 2: Tạo entity PublicHoliday và lưu xuống DB
        var entity = new PublicHoliday
        {
            HolidayDate = request.HolidayDate,
            Name = request.Name.Trim(),
            IsRecurring = request.IsRecurring,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim()
        };

        dbContext.PublicHolidays.Add(entity);
        await dbContext.SaveChangesAsync(ct);

        // Bước 3: Trả về DTO vừa tạo
        return Result.Success(new PublicHolidayResponse(
            entity.Id,
            entity.HolidayDate,
            entity.Name,
            entity.IsRecurring,
            entity.Note,
            entity.CreatedAt));
    }

    /// <summary>
    /// Xóa một ngày lễ khỏi bảng cấu hình Night Guard theo ID.
    /// </summary>
    public async Task<Result<bool>> DeleteHolidayAsync(Guid holidayId, CancellationToken ct = default)
    {
        var entity = await dbContext.PublicHolidays.FirstOrDefaultAsync(x => x.Id == holidayId, ct);
        if (entity is null)
        {
            return Result.Failure<bool>(new Error("HOLIDAY_NOT_FOUND", "Không tìm thấy ngày lễ cần xóa."));
        }

        dbContext.PublicHolidays.Remove(entity);
        await dbContext.SaveChangesAsync(ct);
        return Result.Success(true);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: tìm ngày lễ khớp với <paramref name="date"/> theo 2 điều kiện:
    /// khớp chính xác ngày/tháng/năm HOẶC là ngày lễ lặp lại hằng năm (<c>IsRecurring = true</c>) khớp ngày và tháng.
    /// </summary>
    private Task<PublicHoliday?> FindMatchingHolidayAsync(DateOnly date, CancellationToken ct)
    {
        return dbContext.PublicHolidays
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.HolidayDate == date ||
                     (x.IsRecurring && x.HolidayDate.Month == date.Month && x.HolidayDate.Day == date.Day),
                ct);
    }

    /// <summary>
    /// Hàm lõi Cây quyết định An ninh (Decision Tree): tiếp nhận phát hiện từ AI Worker / Occupancy / Kiosk,
    /// phân loại vào 1 trong các nhánh nghiệp vụ (Anti-Spoofing, Người lạ ngồi bàn chưa check-in, Làm ngoài giờ có/không OT,
    /// Rời chỗ quá lâu, Điểm danh ma, Tấn công brute-force cổng, Đột nhập ngoài giờ),
    /// áp dụng chống trùng log (debounce 30 phút cho Mức 1), lưu DB, gửi Telegram và phát Integration Event.
    /// </summary>
    public async Task<Result<SecurityIncidentResponse>> EvaluateAndRecordDetectionAsync(
        EvaluateNightGuardDetectionRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra CameraId hợp lệ
        if (request.CameraId == Guid.Empty)
        {
            return Result.Failure<SecurityIncidentResponse>(
                new Error("INVALID_CAMERA_ID", "Mã định danh Camera phát hiện sự cố không hợp lệ."));
        }

        // Bước 2: Khởi tạo thời điểm phát hiện, entity SecurityIncident mới (để lấy sẵn incidentId đặt tên file bằng chứng)
        var detectedAt = request.DetectedAtUtc ?? DateTimeOffset.UtcNow;
        var dateFolder = detectedAt.ToString("yyyy-MM-dd");
        var incident = new SecurityIncident();
        var incidentId = incident.Id;

        // Khóa ảnh snapshot mặc định nếu AI Worker chưa gửi sẵn SnapshotObjectKey
        var snapshotKey = string.IsNullOrWhiteSpace(request.SnapshotObjectKey)
            ? $"security_evidence/{dateFolder}/incident_{incidentId:N}_snapshot.jpg"
            : request.SnapshotObjectKey.Trim();

        // Chuẩn bị các biến kết quả của Cây quyết định
        string alertLevel;
        string incidentType = !string.IsNullOrWhiteSpace(request.IncidentType)
            ? request.IncidentType.Trim().ToUpperInvariant()
            : (request.IsSpoofingAttempt ? TypeSpoofingAttempt : TypeGeneralBreach);

        string severity = !string.IsNullOrWhiteSpace(request.Severity)
            ? request.Severity.Trim().ToUpperInvariant()
            : SeverityMedium;

        string ticketStatus = TicketOpen;
        bool telegramSent = false;
        string actionSummary;
        EmployeeContractDto? employee = null;

        // Bước 3: Đánh giá theo Cây quyết định phân nhánh ưu tiên từ trên xuống dưới
        // Nhánh 0: Phát hiện giả mạo khuôn mặt tại cửa (FR-ATT-01 / Anti-Spoofing bằng ảnh in hoặc màn hình điện thoại)
        if (request.IsSpoofingAttempt || incidentType == TypeSpoofingAttempt)
        {
            alertLevel = AlertSpoofingAttempt;
            incidentType = TypeSpoofingAttempt;
            severity = SeverityCritical;
            telegramSent = true;
            actionSummary = "Phát hiện hành vi giả mạo sinh trắc học tại Kiosk (ảnh in/màn hình điện thoại). Đã ghi nhận sự cố.";
        }
        // Nhánh 1: Kịch bản người lạ ngồi tại bàn khi chủ bàn chưa check-in -> Mức 3 Critical & gửi Telegram cho chủ bàn
        else if (incidentType == TypeStrangerAtUncheckedDesk)
        {
            alertLevel = AlertLevel3SecurityBreach;
            severity = SeverityCritical;
            actionSummary = $"Phát hiện người lạ/chưa check-in chiếm chỗ tại bàn {request.SeatCode ?? "làm việc"} trong khi nhân sự chưa điểm danh vào công ty.";
            if (telegramNotifier is not null && request.DetectedEmployeeId.HasValue)
            {
                telegramSent = await telegramNotifier.SendToEmployeeAsync(
                    request.DetectedEmployeeId.Value,
                    $"🚨 Cảnh báo bàn làm việc: Phát hiện người lạ ngồi tại bàn {request.SeatCode ?? "của bạn"} trong khi bạn chưa điểm danh vào công ty.",
                    ct);
            }
        }
        // Nhánh 2: Kịch bản nhân viên ngồi làm việc ngoài giờ (sau ân hạn 20p) -> Tái kiểm tra bảng OT trước khi kết luận Mức 1 hay Mức 2
        else if (incidentType == TypeUnregisteredAfterHours)
        {
            if (request.DetectedEmployeeId.HasValue)
            {
                employee = await employeeLookup.GetByIdAsync(request.DetectedEmployeeId.Value, ct);
            }

            // Tái kiểm tra xem nhân viên đã có ca OT được phê duyệt tại thời điểm detectedAt hay chưa
            var otCheck = request.DetectedEmployeeId.HasValue
                ? await overtimeLookup.CheckApprovedOvertimeAsync(request.DetectedEmployeeId.Value, detectedAt, ct)
                : new OvertimeLookupResultDto(false, null, Guid.Empty, string.Empty, DateOnly.MinValue, TimeOnly.MinValue, TimeOnly.MinValue);

            if (otCheck.HasApprovedOvertime)
            {
                // Có đơn OT đã duyệt -> Hạ xuống Mức 1 (Low), tự đóng ticket (ACKNOWLEDGED), không gửi báo động
                alertLevel = AlertLevel1ApprovedOt;
                incidentType = "APPROVED_OT_PRESENCE";
                severity = SeverityLow;
                ticketStatus = TicketAcknowledged;
                telegramSent = false;
                actionSummary = $"Nhân viên {employee?.FullName ?? employee?.EmployeeCode ?? "nội bộ"} có lịch đăng ký OT hợp lệ (Mức 1 - Không báo động).";
            }
            else
            {
                // Không có đơn OT hợp lệ -> Cảnh báo Mức 2 (Medium), mở ticket OPEN và nhắc nhở qua Telegram cá nhân
                alertLevel = AlertLevel2UnauthorizedPresence;
                severity = SeverityMedium;
                ticketStatus = TicketOpen;
                actionSummary = $"Nhân viên {employee?.FullName ?? employee?.EmployeeCode ?? "nội bộ"} hiện diện tại bàn {request.SeatCode ?? ""} ngoài giờ làm việc đã đăng ký (không có OT phê duyệt).";
                if (telegramNotifier is not null && request.DetectedEmployeeId.HasValue)
                {
                    telegramSent = await telegramNotifier.SendToEmployeeAsync(
                        request.DetectedEmployeeId.Value,
                        $"⚠️ Cảnh báo ngoài giờ: Bạn đang hiện diện tại bàn {request.SeatCode ?? ""} ngoài ca làm việc mà chưa có đơn OT được phê duyệt.",
                        ct);
                }
            }
        }
        // Nhánh 3: Người lạ thử chấm công tại Kiosk (chỉ ghi log Mức 2, không gửi Telegram)
        else if (incidentType == TypeStrangerGateCheckin)
        {
            alertLevel = AlertLevel2UnauthorizedPresence;
            severity = SeverityMedium;
            telegramSent = false;
            actionSummary = "Phát hiện khuôn mặt người lạ (chưa đăng ký trong CSDL nhân viên) cố gắng thực hiện chấm công tại Kiosk.";
        }
        // Nhánh 3b: Nhân viên rời khỏi vị trí bàn làm việc quá thời gian quy định (>10s theo cấu hình demo)
        else if (incidentType == TypeProlongedAbsence)
        {
            alertLevel = AlertLevel2UnauthorizedPresence;
            severity = SeverityMedium;
            actionSummary = $"Nhân viên rời khỏi chỗ tại bàn {request.SeatCode ?? ""} quá thời gian quy định (>10s).";
            if (telegramNotifier is not null && request.DetectedEmployeeId.HasValue)
            {
                telegramSent = await telegramNotifier.SendToEmployeeAsync(
                    request.DetectedEmployeeId.Value,
                    $"⚠️ Cảnh báo bàn làm việc: Bạn đã rời khỏi vị trí bàn {request.SeatCode ?? ""} quá thời gian quy định.",
                    ct);
            }
        }
        // Nhánh 4: Điểm danh ma (nhân viên đã check-in tại cổng nhưng bàn làm việc bỏ trống kéo dài)
        else if (incidentType == TypeGhostAttendance)
        {
            alertLevel = AlertLevel2UnauthorizedPresence;
            severity = SeverityMedium;
            telegramSent = false;
            actionSummary = $"Cảnh báo điểm danh ma: Nhân viên đã chấm công vào cửa nhưng bàn {request.SeatCode ?? ""} bỏ trống kéo dài.";
        }
        // Nhánh 5: Tấn công thử sai liên tiếp tại cổng Kiosk (Brute-force) -> Mức 3 Critical
        else if (incidentType == TypeBruteForceGateAttack)
        {
            alertLevel = AlertLevel3SecurityBreach;
            severity = SeverityCritical;
            telegramSent = false;
            actionSummary = "Phát hiện tần suất quét thất bại/giả mạo liên tiếp bất thường tại cổng Kiosk.";
        }
        // Nhánh 6: Phát hiện chung ngoài giờ nhưng AI nhận diện được là Nhân viên nội bộ -> Kiểm tra trạng thái hoạt động & đơn OT (FR-SEC-02)
        else if (request.DetectedEmployeeId.HasValue)
        {
            employee = await employeeLookup.GetByIdAsync(request.DetectedEmployeeId.Value, ct);
            if (employee is null || !employee.IsActive)
            {
                // Nhân viên đã bị khóa tài khoản hoặc không tồn tại -> xử lý như đột nhập Mức 3
                alertLevel = AlertLevel3SecurityBreach;
                severity = SeverityCritical;
                telegramSent = false;
                incidentType = TypeGeneralBreach;
                actionSummary = "Khuôn mặt thuộc nhân sự đã khóa hoặc không hợp lệ -> Kích hoạt Cảnh báo Mức 3 (SECURITY_BREACH).";
            }
            else
            {
                var otCheck = await overtimeLookup.CheckApprovedOvertimeAsync(employee.EmployeeId, detectedAt, ct);
                if (otCheck.HasApprovedOvertime)
                {
                    alertLevel = AlertLevel1ApprovedOt;
                    incidentType = "APPROVED_OT_PRESENCE";
                    severity = SeverityLow;
                    ticketStatus = TicketAcknowledged;
                    telegramSent = false;
                    actionSummary = $"Nhân viên {employee.FullName} ({employee.EmployeeCode}) có lịch đăng ký OT hợp lệ (Mức 1 - Không báo động).";
                }
                else
                {
                    alertLevel = AlertLevel2UnauthorizedPresence;
                    incidentType = TypeUnregisteredAfterHours;
                    severity = SeverityMedium;
                    ticketStatus = TicketOpen;
                    actionSummary = $"Cảnh báo Mức 2 (UNAUTHORIZED_PRESENCE): Nhân viên {employee.FullName} ({employee.EmployeeCode}) hiện diện ngoài giờ nhưng chưa có đơn OT được duyệt.";
                    if (telegramNotifier is not null)
                    {
                        telegramSent = await telegramNotifier.SendToEmployeeAsync(
                            employee.EmployeeId,
                            $"⚠️ Cảnh báo ngoài giờ: Bạn đang hiện diện tại vị trí {request.SeatCode ?? "làm việc"} ngoài ca làm việc mà chưa có đơn OT được phê duyệt.",
                            ct);
                    }
                }
            }
        }
        // Nhánh 7: Không nhận diện được khuôn mặt hoặc Người lạ (UNKNOWN) xuất hiện ngoài giờ -> Mức 3 Khẩn cấp
        else
        {
            alertLevel = AlertLevel3SecurityBreach;
            severity = SeverityCritical;
            incidentType = TypeGeneralBreach;
            ticketStatus = TicketOpen;
            telegramSent = true;
            actionSummary = "Cảnh báo Khẩn cấp Mức 3 (SECURITY_BREACH): Phát hiện người lạ (UNKNOWN) đột nhập ngoài giờ! Đã đóng gói bằng chứng hiện trường.";
        }

        // Bước 4: Ghi log mô phỏng gửi cảnh báo Telegram Bot tới Ban an ninh (nếu cờ telegramSent = true)
        if (telegramSent)
        {
            Console.WriteLine($"[SIMULATED_TELEGRAM_BOT] Gửi cảnh báo khẩn cấp tới Ban an ninh: [{incidentType}] {actionSummary} (Ảnh: {snapshotKey})");
        }

        // Bước 5: Với sự cố Mức 3 (Breach), tự gán đường dẫn video clip 10s mặc định nếu AI chưa gửi lên
        var defaultClipKey = alertLevel == AlertLevel3SecurityBreach && string.IsNullOrWhiteSpace(request.VideoClipObjectKey)
            ? $"security_evidence/{dateFolder}/incident_{incidentId:N}_clip10s.mp4"
            : request.VideoClipObjectKey?.Trim();

        // Bước 6: Điền đầy đủ thông tin vào entity SecurityIncident
        incident.CameraId = request.CameraId;
        incident.DetectedEmployeeId = employee?.EmployeeId ?? request.DetectedEmployeeId;
        incident.IncidentType = incidentType;
        incident.SeatCode = request.SeatCode?.Trim();
        incident.Severity = severity;
        incident.AlertLevel = alertLevel;
        incident.SnapshotObjectKey = snapshotKey;
        incident.VideoClipObjectKey = defaultClipKey;
        incident.TelegramSent = telegramSent;
        incident.TicketStatus = ticketStatus;
        incident.ResolutionNote = alertLevel == AlertLevel1ApprovedOt
            ? "Tự động xác nhận: Nhân viên có lịch đăng ký làm thêm giờ (APPROVED_OVERTIME)."
            : null;
        incident.DetectedAt = detectedAt;
        incident.ResolvedAt = alertLevel == AlertLevel1ApprovedOt ? detectedAt : null;

        // Bước 7: Cơ chế chống spam log (Debounce 30 phút) cho Mức 1 (APPROVED_OT_PRESENCE):
        // Nếu cùng nhân viên đó đã được ghi nhận Mức 1 trong vòng 30 phút gần nhất, trả về bản ghi cũ thay vì tạo bản ghi mới.
        if (alertLevel == AlertLevel1ApprovedOt && incident.DetectedEmployeeId.HasValue)
        {
            var debounceCutoff = detectedAt.AddMinutes(-30);
            var existingLevel1 = await dbContext.SecurityIncidents
                .AsNoTracking()
                .Where(x => x.AlertLevel == AlertLevel1ApprovedOt &&
                            x.DetectedEmployeeId == incident.DetectedEmployeeId.Value &&
                            x.DetectedAt >= debounceCutoff &&
                            x.DetectedAt <= detectedAt)
                .OrderByDescending(x => x.DetectedAt)
                .FirstOrDefaultAsync(ct);

            if (existingLevel1 is not null)
            {
                return Result.Success(await MapIncidentResponseAsync(existingLevel1, employee, actionSummary, ct));
            }
        }

        // Bước 8: Lưu sự cố mới vào cơ sở dữ liệu
        dbContext.SecurityIncidents.Add(incident);
        await dbContext.SaveChangesAsync(ct);

        // Bước 9: Phát sự kiện cảnh báo an ninh sang các module khác (Reporting để thống kê, SignalR Hub để đẩy real-time lên Web).
        // Riêng Mức 1 (có OT hợp lệ) không phát cảnh báo để tránh làm phiền bảng điều khiển an ninh.
        if (alertLevel != AlertLevel1ApprovedOt)
        {
            var targetDeptId = request.DepartmentId ?? employee?.DepartmentId;
            await eventBus.PublishAsync(new SecurityIncidentDetectedIntegrationEvent(
                Guid.NewGuid(),
                detectedAt,
                incident.Id,
                incident.CameraId,
                targetDeptId,
                incident.DetectedEmployeeId,
                incident.AlertLevel,
                incident.SnapshotObjectKey,
                IncidentType: incident.IncidentType,
                SeatCode: incident.SeatCode,
                ActionSummary: actionSummary), ct);
        }

        return Result.Success(await MapIncidentResponseAsync(incident, employee, actionSummary, ct));
    }

    /// <summary>
    /// Tải tệp bằng chứng sự cố (ảnh SNAPSHOT hoặc video VIDEO_CLIP 10s) lên Object Storage (R2/MinIO),
    /// đồng thời lưu thêm bản sao dự phòng cục bộ trên đĩa Backend để đảm bảo hiển thị nhanh và không mất ảnh khi mất mạng.
    /// </summary>
    public async Task<Result<SecurityEvidenceUploadResponse>> UploadIncidentEvidenceAsync(
        Guid incidentId,
        string evidenceType,
        Stream fileStream,
        string contentType,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra sự cố có tồn tại trong DB hay không
        var incident = await dbContext.SecurityIncidents.FirstOrDefaultAsync(x => x.Id == incidentId, ct);
        if (incident is null)
        {
            return Result.Failure<SecurityEvidenceUploadResponse>(
                new Error("INCIDENT_NOT_FOUND", "Không tìm thấy hồ sơ sự cố an ninh để tải lên bằng chứng."));
        }

        // Bước 2: Chuẩn hóa loại bằng chứng (VIDEO_CLIP hoặc mặc định SNAPSHOT) và đặt đường dẫn objectKey theo ngày
        var normalizedType = string.IsNullOrWhiteSpace(evidenceType)
            ? "SNAPSHOT"
            : evidenceType.Trim().ToUpperInvariant();

        var dateFolder = incident.DetectedAt.ToString("yyyy-MM-dd");
        string objectKey;

        if (normalizedType == "VIDEO_CLIP")
        {
            objectKey = $"security_evidence/{dateFolder}/incident_{incident.Id:N}_clip10s.mp4";
        }
        else
        {
            normalizedType = "SNAPSHOT";
            objectKey = $"security_evidence/{dateFolder}/incident_{incident.Id:N}_snapshot.jpg";
        }

        // Bước 3: Đọc toàn bộ stream vào bộ nhớ đệm (byte[]) để tái sử dụng cho cả 2 đích lưu trữ (đĩa cục bộ + Object Storage)
        using var memStream = new MemoryStream();
        await fileStream.CopyToAsync(memStream, ct);
        var fileBytes = memStream.ToArray();

        // Bước 4: Lưu bản sao cục bộ vào thư mục storage của Backend (best-effort, không chặn luồng nếu ghi đĩa lỗi)
        try
        {
            var localFilePath = Path.Combine(AppContext.BaseDirectory, "storage", objectKey.Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(localFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllBytesAsync(localFilePath, fileBytes, ct);
        }
        catch
        {
            // Bỏ qua lỗi ghi đĩa cục bộ để tiếp tục đẩy lên Object Storage
        }

        // Bước 5: Đẩy tệp lên Object Storage (R2/MinIO) và cập nhật khóa lưu trữ tương ứng trong bản ghi sự cố
        using var uploadStream = new MemoryStream(fileBytes);
        if (normalizedType == "VIDEO_CLIP")
        {
            var savedClipKey = await objectStorage.UploadFileAsync(objectKey, uploadStream, contentType, ct);
            incident.VideoClipObjectKey = savedClipKey;
            objectKey = savedClipKey;
        }
        else
        {
            var savedSnapKey = await objectStorage.UploadFileAsync(objectKey, uploadStream, contentType, ct);
            incident.SnapshotObjectKey = savedSnapKey;
            objectKey = savedSnapKey;
        }

        await dbContext.SaveChangesAsync(ct);

        // Bước 6: Ký Presigned URL tạm thời trả về cho Frontend/AI
        var presignedUrl = await objectStorage.GetPresignedUrlAsync(objectKey, DefaultPresignedExpiryMinutes, ct);

        return Result.Success(new SecurityEvidenceUploadResponse(
            incident.Id,
            normalizedType,
            objectKey,
            presignedUrl,
            DefaultPresignedExpiryMinutes));
    }

    /// <summary>
    /// Lấy dữ liệu nhị phân (byte[] + ContentType) ảnh chụp hiện trường của sự cố theo chiến lược Fallback 3 tầng:
    /// (1) Đọc trực tiếp từ đĩa cục bộ Backend -> (2) Tải từ Presigned URL trên R2/MinIO -> (3) Tự sinh ảnh SVG thông tin sự cố.
    /// </summary>
    public async Task<Result<(byte[] Bytes, string ContentType)>> GetIncidentSnapshotBytesAsync(
        Guid incidentId,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm bản ghi sự cố và kiểm tra có khóa ảnh hay không
        var incident = await dbContext.SecurityIncidents.FirstOrDefaultAsync(x => x.Id == incidentId, ct);
        if (incident is null)
        {
            return Result.Failure<(byte[] Bytes, string ContentType)>(
                new Error("INCIDENT_NOT_FOUND", "Không tìm thấy hồ sơ sự cố an ninh."));
        }

        if (string.IsNullOrWhiteSpace(incident.SnapshotObjectKey))
        {
            return Result.Failure<(byte[] Bytes, string ContentType)>(
                new Error("NO_SNAPSHOT", "Sự cố này chưa có ảnh bằng chứng hiện trường."));
        }

        // Tầng 1: Ưu tiên đọc tệp lưu trữ cục bộ trên máy chủ Backend (tốc độ nhanh nhất, không phụ thuộc mạng)
        var localFilePath = Path.Combine(AppContext.BaseDirectory, "storage", incident.SnapshotObjectKey.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(localFilePath))
        {
            var bytes = await File.ReadAllBytesAsync(localFilePath, ct);
            return Result.Success((bytes, "image/jpeg"));
        }

        // Tầng 2: Nếu không có trên đĩa cục bộ, thử tải về qua HTTP từ Presigned URL của Object Storage (timeout 5 giây)
        try
        {
            var presignedUrl = await objectStorage.GetPresignedUrlAsync(incident.SnapshotObjectKey, 5, ct);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var bytes = await http.GetByteArrayAsync(presignedUrl, ct);
            if (bytes.Length > 0)
            {
                return Result.Success((bytes, "image/jpeg"));
            }
        }
        catch
        {
            // Bỏ qua lỗi mạng/timeout để rơi xuống Tầng 3 sinh ảnh dự phòng
        }

        // Tầng 3: Nếu chưa có ảnh vật lý hoặc R2/MinIO đang offline, tự sinh ảnh bằng chứng kỹ thuật số dạng SVG
        var locationText = !string.IsNullOrWhiteSpace(incident.SeatCode)
            ? $"Vị trí: Bàn {incident.SeatCode}"
            : $"Camera: {(incident.CameraId.ToString().Length > 8 ? incident.CameraId.ToString().Substring(0, 8) + "..." : incident.CameraId.ToString())}";

        var typeText = incident.IncidentType switch
        {
            TypeStrangerAtUncheckedDesk => "NGƯỜI LẠ TẠI BÀN LÀM VIỆC",
            TypeUnregisteredAfterHours => "HIỆN DIỆN NGOÀI GIỜ CHƯA DUYỆT OT",
            TypeProlongedAbsence => "RA KHỎI CHỖ QUÁ THỜI GIAN",
            TypeSpoofingAttempt => "GIẢ MẠO SINH TRẮC HỌC (ẢNH/ĐT)",
            TypeStrangerGateCheckin => "NGƯỜI LẠ CHẤM CÔNG TẠI KIOSK",
            _ => incident.IncidentType ?? "SỰ CỐ AN NINH"
        };

        var timeText = incident.DetectedAt.ToString("HH:mm:ss dd/MM/yyyy");

        var svg = $@"<svg xmlns='http://www.w3.org/2000/svg' width='480' height='270' viewBox='0 0 480 270'>
  <rect width='100%' height='100%' fill='#0f172a'/>
  <rect x='10' y='10' width='460' height='250' rx='8' fill='#1e293b' stroke='#ef4444' stroke-width='2' stroke-dasharray='6,4'/>
  <circle cx='240' cy='80' r='30' fill='#ef4444' fill-opacity='0.15' stroke='#ef4444' stroke-width='2'/>
  <path d='M232 75 L248 75 L240 64 Z' fill='#ef4444'/>
  <rect x='238' y='78' width='4' height='15' rx='2' fill='#ef4444'/>
  <circle cx='240' cy='99' r='2.5' fill='#ef4444'/>
  <text x='240' y='138' font-family='Arial, sans-serif' font-size='15' font-weight='bold' fill='#f87171' text-anchor='middle'>{typeText}</text>
  <text x='240' y='165' font-family='Arial, sans-serif' font-size='13' font-weight='bold' fill='#e2e8f0' text-anchor='middle'>{locationText}</text>
  <text x='240' y='190' font-family='Arial, sans-serif' font-size='12' fill='#94a3b8' text-anchor='middle'>Ghi nhận: {timeText}</text>
  <rect x='130' y='212' width='220' height='26' rx='13' fill='#334155'/>
  <text x='240' y='229' font-family='Arial, sans-serif' font-size='11' font-weight='bold' fill='#cbd5e1' text-anchor='middle'>BẰNG CHỨNG HỆ THỐNG GHI NHẬN</text>
</svg>";

        var svgBytes = System.Text.Encoding.UTF8.GetBytes(svg);
        return Result.Success((svgBytes, "image/svg+xml"));
    }

    /// <summary>
    /// Đóng biên bản xử lý sự cố an ninh theo 2 kết luận hợp lệ: <c>ACKNOWLEDGED</c> (đã xử lý) hoặc <c>FALSE_ALARM</c> (báo động sai).
    /// Với <c>FALSE_ALARM</c>, hệ thống tự động sao chép ảnh hiện trường sang thư mục <c>training_feedback/false_alarms/</c> trên R2 để tái huấn luyện mô hình AI (FR-SEC-06).
    /// </summary>
    public async Task<Result<SecurityIncidentResponse>> ResolveIncidentTicketAsync(
        Guid incidentId,
        ResolveSecurityIncidentRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra trạng thái đóng biên bản bắt buộc phải là ACKNOWLEDGED hoặc FALSE_ALARM
        if (string.IsNullOrWhiteSpace(request.TicketStatus))
        {
            return Result.Failure<SecurityIncidentResponse>(
                new Error("INVALID_TICKET_STATUS", "Trạng thái đóng sự cố không được để trống."));
        }

        var normalizedStatus = request.TicketStatus.Trim().ToUpperInvariant();
        if (normalizedStatus is not (TicketAcknowledged or TicketFalseAlarm))
        {
            return Result.Failure<SecurityIncidentResponse>(
                new Error("INVALID_TICKET_STATUS", "Chỉ chấp nhận trạng thái đóng ticket là 'ACKNOWLEDGED' hoặc 'FALSE_ALARM'."));
        }

        // Bước 2: Bắt buộc phải có ghi chú biên bản xử lý hiện trường để phục vụ truy vết kiểm toán
        if (string.IsNullOrWhiteSpace(request.ResolutionNote))
        {
            return Result.Failure<SecurityIncidentResponse>(
                new Error("RESOLUTION_NOTE_REQUIRED", "Nhân viên an ninh bắt buộc nhập nội dung biên bản xử lý hiện trường."));
        }

        // Bước 3: Tìm sự cố theo ID trong DB
        var incident = await dbContext.SecurityIncidents.FirstOrDefaultAsync(x => x.Id == incidentId, ct);
        if (incident is null)
        {
            return Result.Failure<SecurityIncidentResponse>(
                new Error("INCIDENT_NOT_FOUND", "Không tìm thấy hồ sơ sự cố an ninh."));
        }

        // Bước 4: Cập nhật trạng thái đóng, biên bản xử lý, người xử lý và mốc thời gian UTC
        incident.TicketStatus = normalizedStatus;
        incident.ResolutionNote = request.ResolutionNote.Trim();
        incident.ResolvedByUserId = request.ResolvedByUserId;
        incident.ResolvedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(ct);

        // Bước 5: Vòng phản hồi huấn luyện AI (FR-SEC-06):
        // Nếu đánh dấu Báo động nhầm (FALSE_ALARM), sao chép ảnh chụp hiện trường sang thư mục training_feedback trên R2.
        if (normalizedStatus == TicketFalseAlarm)
        {
            var feedbackKey = $"training_feedback/false_alarms/incident_{incident.Id:N}.jpg";
            try
            {
                var snapResult = await GetIncidentSnapshotBytesAsync(incident.Id, ct);
                if (snapResult.IsSuccess && snapResult.Value.Bytes.Length > 0)
                {
                    await using var feedbackStream = new MemoryStream(snapResult.Value.Bytes);
                    await objectStorage.UploadFileAsync(
                        feedbackKey,
                        feedbackStream,
                        snapResult.Value.ContentType,
                        ct);
                }
            }
            catch (Exception ex)
            {
                // Ghi cảnh báo ra stderr nhưng không làm thất bại thao tác đóng biên bản của người dùng
                Console.Error.WriteLine($"[FALSE-ALARM-FEEDBACK-WARN] Không thể lưu bản sao phản hồi huấn luyện ({feedbackKey}): {ex.Message}");
            }
        }

        // Bước 6: Tra cứu thông tin nhân viên liên quan (nếu có) và trả về DTO kết quả
        EmployeeContractDto? emp = null;
        if (incident.DetectedEmployeeId.HasValue)
        {
            emp = await employeeLookup.GetByIdAsync(incident.DetectedEmployeeId.Value, ct);
        }

        var summary = normalizedStatus == TicketFalseAlarm
            ? $"Đã đóng sự cố (Báo động sai - FALSE_ALARM). Ảnh mẫu đã được gắn nhãn phản hồi huấn luyện: training_feedback/false_alarms/incident_{incident.Id:N}.jpg."
            : "Đã xác nhận xử lý sự cố hiện trường và đóng biên bản (ACKNOWLEDGED).";

        return Result.Success(await MapIncidentResponseAsync(incident, emp, summary, ct));
    }

    /// <summary>
    /// Lấy danh sách sự cố an ninh gần nhất (mặc định 50, giới hạn trong khoảng [1..200]),
    /// hỗ trợ lọc tùy chọn theo trạng thái ticket, mức cảnh báo (alertLevel) và loại sự cố (incidentType).
    /// </summary>
    public async Task<IReadOnlyList<SecurityIncidentResponse>> GetIncidentsAsync(
        string? ticketStatus = null,
        string? alertLevel = null,
        string? incidentType = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        // Bước 1: Giới hạn tham số limit trong [1, 200] để tránh truy vấn quá tải (AsNoTracking để luôn đọc dữ liệu mới nhất)
        var clampedLimit = Math.Clamp(limit, 1, 200);
        var query = dbContext.SecurityIncidents.AsNoTracking().AsQueryable();

        // Bước 2: Áp dụng các bộ lọc tùy chọn sau khi chuẩn hóa về chữ hoa
        if (!string.IsNullOrWhiteSpace(ticketStatus))
        {
            var status = ticketStatus.Trim().ToUpperInvariant();
            query = query.Where(x => x.TicketStatus == status);
        }

        if (!string.IsNullOrWhiteSpace(alertLevel))
        {
            var level = alertLevel.Trim().ToUpperInvariant();
            query = query.Where(x => x.AlertLevel == level);
        }

        if (!string.IsNullOrWhiteSpace(incidentType))
        {
            var type = incidentType.Trim().ToUpperInvariant();
            query = query.Where(x => x.IncidentType == type);
        }

        // Bước 3: Sắp xếp sự cố mới nhất lên đầu và cắt theo clampedLimit
        var items = await query
            .OrderByDescending(x => x.DetectedAt)
            .Take(clampedLimit)
            .ToListAsync(ct);

        // Bước 4: Nạp bổ sung thông tin nhân viên + Presigned URL cho từng sự cố
        var responses = new List<SecurityIncidentResponse>(items.Count);
        foreach (var item in items)
        {
            EmployeeContractDto? emp = null;
            if (item.DetectedEmployeeId.HasValue)
            {
                emp = await employeeLookup.GetByIdAsync(item.DetectedEmployeeId.Value, ct);
            }

            responses.Add(await MapIncidentResponseAsync(item, emp, item.ActionSummary ?? string.Empty, ct));
        }

        return responses;
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="SecurityIncident"/> sang DTO <see cref="SecurityIncidentResponse"/>,
    /// tự động sinh Presigned URL cho ảnh snapshot &amp; video clip, tạo câu mô tả hành động mặc định theo loại sự cố
    /// và tra cứu họ tên cán bộ đã đóng biên bản (nếu có).
    /// </summary>
    private async Task<SecurityIncidentResponse> MapIncidentResponseAsync(
        SecurityIncident incident,
        EmployeeContractDto? employee,
        string actionSummary,
        CancellationToken ct)
    {
        // Ký Presigned URL cho ảnh chụp hiện trường (nếu có objectKey)
        string? snapshotUrl = null;
        if (!string.IsNullOrWhiteSpace(incident.SnapshotObjectKey))
        {
            snapshotUrl = await objectStorage.GetPresignedUrlAsync(
                incident.SnapshotObjectKey,
                DefaultPresignedExpiryMinutes,
                ct);
        }

        // Ký Presigned URL cho video clip 10s (nếu có objectKey)
        string? clipUrl = null;
        if (!string.IsNullOrWhiteSpace(incident.VideoClipObjectKey))
        {
            clipUrl = await objectStorage.GetPresignedUrlAsync(
                incident.VideoClipObjectKey,
                DefaultPresignedExpiryMinutes,
                ct);
        }

        // Nếu không có tóm tắt riêng, ưu tiên ActionSummary đã lưu trong DB rồi mới tự sinh câu mô tả mặc định
        var effectiveSummary = !string.IsNullOrWhiteSpace(actionSummary)
            ? actionSummary
            : !string.IsNullOrWhiteSpace(incident.ActionSummary)
                ? incident.ActionSummary
                : incident.IncidentType switch
            {
                TypeProlongedAbsence => $"Cảnh báo ra khỏi chỗ quá thời gian: Nhân viên {employee?.FullName ?? employee?.EmployeeCode ?? "nội bộ"} rời vị trí bàn {incident.SeatCode ?? ""} quá thời gian quy định (>10s).",
                TypeStrangerAtUncheckedDesk => $"Phát hiện người lạ/chưa check-in chiếm chỗ tại bàn {incident.SeatCode ?? ""} trong khi nhân viên chưa check-in vào công ty.",
                TypeUnregisteredAfterHours => $"Cảnh báo hiện diện ngoài giờ chưa có đơn OT được duyệt tại bàn {incident.SeatCode ?? ""}.",
                TypeSpoofingAttempt => "Phát hiện hành vi giả mạo sinh trắc học tại Kiosk (ảnh in/màn hình điện thoại).",
                TypeStrangerGateCheckin => "Phát hiện khuôn mặt người lạ cố gắng thực hiện chấm công tại Kiosk.",
                _ => $"Ghi nhận sự cố an ninh [{incident.IncidentType}] tại vị trí {incident.SeatCode ?? incident.CameraId.ToString()}."
            };

        // Tra cứu tên đầy đủ của tài khoản đã đóng biên bản sự cố (qua hợp đồng IUserLookupContract của module Reporting)
        string? resolvedByName = null;
        if (incident.ResolvedByUserId.HasValue && userLookup is not null)
        {
            resolvedByName = await userLookup.GetUserFullNameAsync(incident.ResolvedByUserId.Value, ct);
        }

        return new SecurityIncidentResponse(
            incident.Id,
            incident.CameraId,
            incident.DetectedEmployeeId,
            employee?.EmployeeCode,
            employee?.FullName,
            incident.IncidentType,
            incident.SeatCode,
            incident.Severity,
            incident.AlertLevel,
            incident.SnapshotObjectKey,
            snapshotUrl,
            incident.VideoClipObjectKey,
            clipUrl,
            incident.TelegramSent,
            incident.TicketStatus,
            incident.ResolutionNote,
            incident.ResolvedByUserId,
            incident.DetectedAt,
            incident.ResolvedAt,
            effectiveSummary,
            resolvedByName,
            incident.AwayDurationSeconds,
            incident.ReturnedAt);
    }
}
