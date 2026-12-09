using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Occupancy.Application.DTOs;
using SmartOffice.Modules.Occupancy.Domain;
using SmartOffice.Modules.Occupancy.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.Modules.Occupancy.Application.Services;

/// <summary>
/// Dịch vụ xử lý nghiệp vụ cốt lõi của Module 3 (Occupancy - Giám sát chỗ ngồi &amp; Hiện diện thông minh):
/// - Quản lý Camera giám sát (cổng GATE / khu vực bàn DESK), ảnh hiệu chuẩn (Calibration Frame trên R2/MinIO) và Đa giác vùng ảo (Virtual Zones / ROI).
/// - Cung cấp cấu hình tọa độ đa giác chuẩn hóa [0.0, 1.0] cho AI Worker vẽ vùng nhận diện.
/// - Vận hành Máy trạng thái hữu hạn chỗ ngồi (4-State FSM: EMPTY, PRESENT, TEMP_AWAY, PROLONGED_AWAY + WRONG_SEAT),
///   chống nhấp nháy Anti-Flicker (3s / 15 frames), tắt cảnh báo giờ nghỉ trưa (Lunchtime Mute) và miễn trừ khi có đơn nghỉ phép.
/// - Phối hợp với Night Guard &amp; Attendance để phát hiện người lạ tại bàn chưa check-in, làm ngoài giờ chưa duyệt OT và rời chỗ quá lâu.
/// - Ghi nhật ký chuyển trạng thái và phát Integration Events sau khi commit DB thành công.
/// </summary>
public sealed class OccupancyService(
    OccupancyDbContext dbContext,
    IEmployeeLookupContract employeeLookup,
    IWorkScheduleLookupContract workScheduleLookup,
    IObjectStorageService objectStorage,
    IInMemoryEventBus eventBus,
    ILeaveLookupContract? leaveLookup = null,
    INightGuardLookupContract? nightGuardLookup = null) : IOccupancyService
{
    /// <summary>Tùy chọn serialize/deserialize JSON (camelCase, không phân biệt hoa/thường) cho danh sách điểm đa giác bàn.</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Bộ đệm trong RAM (thread-safe) lưu chuỗi Base64 ảnh Snapshot gần nhất theo từng CameraId.
    /// Đảm bảo khi phát sinh sự cố vắng mặt/ngoài giờ, luôn có ảnh hiện trường mới nhất kể cả khi payload hiện tại không đính kèm ảnh.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> LatestCameraSnapshots = new();

    /// <summary>
    /// Cờ chống phát cảnh báo trùng lặp (Debounce) theo từng SeatId:
    /// Mỗi phiên nhân viên rời chỗ quá lâu chỉ bắn đúng 1 sự cố PROLONGED_ABSENCE cho đến khi nhân viên quay lại bàn hoặc bàn reset về EMPTY.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> SeatProlongedAlertEmitted = new();

    /// <summary>Tập các loại Camera hợp lệ mà hệ thống hỗ trợ (DESK/DESK_AREA cho bàn làm việc, GATE/GATE_FACE cho Kiosk cổng).</summary>
    public static readonly HashSet<string> AllowedCameraTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DESK",
        "GATE",
        "DESK_AREA",
        "GATE_FACE"
    };

    /// <summary>
    /// Tạo mới một Camera giám sát (cổng Kiosk hoặc khu vực bàn làm việc) sau khi kiểm tra mã camera, nguồn stream và loại camera hợp lệ.
    /// </summary>
    public async Task<Result<CameraResponse>> CreateCameraAsync(
        CreateCameraRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra mã camera và nguồn stream (RTSP/Webcam/URL) bắt buộc phải có
        if (string.IsNullOrWhiteSpace(request.CameraCode))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_CAMERA_CODE", "Mã định danh camera không được để trống."));
        }

        if (string.IsNullOrWhiteSpace(request.StreamSource))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_STREAM_SOURCE", "Nguồn phát video (streamSource) không được để trống."));
        }

        // Bước 2: Chuẩn hóa loại camera (mặc định DESK) và đối chiếu với AllowedCameraTypes
        var cameraType = string.IsNullOrWhiteSpace(request.CameraType)
            ? "DESK"
            : request.CameraType.Trim().ToUpperInvariant();

        if (!AllowedCameraTypes.Contains(cameraType))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_CAMERA_TYPE", $"Loại camera '{cameraType}' không hợp lệ (chấp nhận DESK hoặc GATE)."));
        }

        // Bước 3: Chuẩn hóa mã camera chữ hoa và chặn tạo trùng trong DB
        var code = request.CameraCode.Trim().ToUpperInvariant();
        if (await dbContext.Cameras.AnyAsync(c => c.CameraCode == code, ct))
        {
            return Result.Failure<CameraResponse>(
                new Error("CAMERA_CODE_EXISTS", $"Mã camera '{code}' đã tồn tại trong hệ thống."));
        }

        // Bước 4: Lưu entity Camera mới xuống DB và trả về DTO (kèm Presigned URL ảnh hiệu chuẩn nếu có)
        var camera = new Camera
        {
            CameraCode = code,
            CameraName = request.CameraName.Trim(),
            CameraType = cameraType,
            DepartmentId = request.DepartmentId,
            StreamSource = request.StreamSource.Trim(),
            IsOnline = request.IsOnline
        };

        dbContext.Cameras.Add(camera);
        await dbContext.SaveChangesAsync(ct);

        return Result.Success(await MapCameraResponseAsync(camera, ct));
    }

    /// <summary>
    /// Cập nhật thông tin cấu hình của một Camera hiện có (tên hiển thị, loại camera, nguồn phát video, phòng ban và trạng thái online).
    /// </summary>
    public async Task<Result<CameraResponse>> UpdateCameraAsync(
        Guid id,
        UpdateCameraRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm camera theo ID
        var camera = await dbContext.Cameras.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (camera is null)
        {
            return Result.Failure<CameraResponse>(
                new Error("CAMERA_NOT_FOUND", $"Không tìm thấy camera với ID '{id}'."));
        }

        // Bước 2: Kiểm tra hợp lệ tên camera, nguồn stream và loại camera
        if (string.IsNullOrWhiteSpace(request.CameraName))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_CAMERA_NAME", "Tên camera không được để trống."));
        }

        if (string.IsNullOrWhiteSpace(request.StreamSource))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_STREAM_SOURCE", "Nguồn phát video (streamSource) không được để trống."));
        }

        var cameraType = string.IsNullOrWhiteSpace(request.CameraType)
            ? "DESK"
            : request.CameraType.Trim().ToUpperInvariant();

        if (!AllowedCameraTypes.Contains(cameraType))
        {
            return Result.Failure<CameraResponse>(
                new Error("INVALID_CAMERA_TYPE", $"Loại camera '{cameraType}' không hợp lệ (chấp nhận DESK hoặc GATE)."));
        }

        // Bước 3: Cập nhật các trường cấu hình và lưu xuống DB
        camera.CameraName = request.CameraName.Trim();
        camera.StreamSource = request.StreamSource.Trim();
        camera.CameraType = cameraType;
        camera.DepartmentId = request.DepartmentId;
        camera.IsOnline = request.IsOnline;

        await dbContext.SaveChangesAsync(ct);
        return Result.Success(await MapCameraResponseAsync(camera, ct));
    }

    /// <summary>
    /// Xóa một Camera cùng toàn bộ dữ liệu phụ thuộc theo thứ tự khóa ngoại an toàn:
    /// Nhật ký trạng thái ghế (<c>SeatOccupancyLogs</c>) -> Vị trí ghế (<c>Seats</c>) -> <c>Camera</c>.
    /// </summary>
    public async Task<Result<bool>> DeleteCameraAsync(
        Guid id,
        CancellationToken ct = default)
    {
        // Bước 1: Xác minh camera tồn tại
        var camera = await dbContext.Cameras.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (camera is null)
        {
            return Result.Failure<bool>(
                new Error("CAMERA_NOT_FOUND", $"Không tìm thấy camera với ID '{id}'."));
        }

        // Bước 2: Thu thập toàn bộ ghế thuộc camera và các bản ghi log lịch sử của những ghế đó
        var seats = await dbContext.Seats.Where(s => s.CameraId == id).ToListAsync(ct);
        var seatIds = seats.Select(s => s.Id).ToList();
        var logs = await dbContext.SeatOccupancyLogs.Where(l => seatIds.Contains(l.SeatId)).ToListAsync(ct);

        // Bước 3: Xóa lần lượt từ bảng con (Logs -> Seats) rồi mới xóa bảng cha (Camera) để tránh lỗi khóa ngoại
        if (logs.Count > 0)
        {
            dbContext.SeatOccupancyLogs.RemoveRange(logs);
            await dbContext.SaveChangesAsync(ct);
        }

        if (seats.Count > 0)
        {
            dbContext.Seats.RemoveRange(seats);
            await dbContext.SaveChangesAsync(ct);
        }

        dbContext.Cameras.Remove(camera);
        await dbContext.SaveChangesAsync(ct);
        return Result.Success(true);
    }

    /// <summary>
    /// Lấy danh sách các Camera giám sát (hỗ trợ lọc theo phòng ban), sắp xếp theo mã camera
    /// và đính kèm Presigned URL cho ảnh khung hình hiệu chuẩn.
    /// </summary>
    public async Task<IReadOnlyList<CameraResponse>> GetCamerasAsync(
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        var query = dbContext.Cameras.AsQueryable();
        if (departmentId.HasValue)
        {
            query = query.Where(c => c.DepartmentId == departmentId.Value);
        }

        var cameras = await query.OrderBy(c => c.CameraCode).ToListAsync(ct);
        var results = new List<CameraResponse>(cameras.Count);
        foreach (var cam in cameras)
        {
            results.Add(await MapCameraResponseAsync(cam, ct));
        }

        return results;
    }

    /// <summary>
    /// Tải khung hình hiệu chuẩn (Calibration Frame - ảnh tĩnh chụp từ góc nhìn camera) lên Object Storage
    /// để giao diện quản trị hiển thị làm ảnh nền cho người dùng vẽ đa giác ROI từng bàn làm việc.
    /// </summary>
    public async Task<Result<CalibrationFrameUploadResponse>> UploadCalibrationFrameAsync(
        Guid cameraId,
        Stream fileStream,
        string contentType,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra camera tồn tại
        var camera = await dbContext.Cameras.FirstOrDefaultAsync(c => c.Id == cameraId, ct);
        if (camera is null)
        {
            return Result.Failure<CalibrationFrameUploadResponse>(
                new Error("CAMERA_NOT_FOUND", "Không tìm thấy camera để cập nhật khung hình hiệu chuẩn."));
        }

        // Bước 2: Lưu ảnh hiệu chuẩn với đường dẫn cố định theo mã camera (tự ghi đè khi chụp lại góc camera)
        var objectKey = $"calibration/{camera.CameraCode.ToLowerInvariant()}_frame.jpg";
        var savedKey = await objectStorage.UploadFileAsync(objectKey, fileStream, contentType, ct);

        // Bước 3: Cập nhật CalibrationFrameKey trong DB và trả về Presigned URL có hiệu lực 15 phút
        camera.CalibrationFrameKey = savedKey;
        await dbContext.SaveChangesAsync(ct);

        const int expiryMinutes = 15;
        var presignedUrl = await objectStorage.GetPresignedUrlAsync(savedKey, expiryMinutes, ct);

        return Result.Success(new CalibrationFrameUploadResponse(
            camera.Id,
            camera.CameraCode,
            savedKey,
            presignedUrl,
            expiryMinutes));
    }

    /// <summary>
    /// Tạo mới một vị trí bàn làm việc hoặc vùng ảo (Virtual Zone) gắn với Camera,
    /// kiểm tra tính hợp lệ hình học của đa giác tọa độ chuẩn hóa [0.0, 1.0] (PolygonValidator) và gán nhân viên phụ trách (nếu có).
    /// </summary>
    public async Task<Result<SeatResponse>> CreateSeatAsync(
        CreateSeatRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra mã chỗ ngồi không rỗng
        if (string.IsNullOrWhiteSpace(request.SeatCode))
        {
            return Result.Failure<SeatResponse>(
                new Error("INVALID_SEAT_CODE", "Mã vị trí chỗ ngồi / vùng ảo không được để trống."));
        }

        // Bước 2: Chuẩn hóa loại vùng (mặc định WORK_DESK) và kiểm tra hợp lệ đa giác (>= 3 đỉnh, tọa độ trong [0..1], không tự cắt)
        var zoneType = string.IsNullOrWhiteSpace(request.ZoneType)
            ? "WORK_DESK"
            : request.ZoneType.Trim().ToUpperInvariant();

        var validation = PolygonValidator.Validate(request.PolygonPoints, zoneType);
        if (validation.IsFailure)
        {
            return Result.Failure<SeatResponse>(validation.Error);
        }

        // Bước 3: Xác minh Camera giám sát tồn tại và mã chỗ ngồi chưa bị trùng
        var cameraExists = await dbContext.Cameras.AnyAsync(c => c.Id == request.CameraId, ct);
        if (!cameraExists)
        {
            return Result.Failure<SeatResponse>(
                new Error("CAMERA_NOT_FOUND", "Camera giám sát được chọn không tồn tại."));
        }

        var code = request.SeatCode.Trim().ToUpperInvariant();
        if (await dbContext.Seats.AnyAsync(s => s.SeatCode == code, ct))
        {
            return Result.Failure<SeatResponse>(
                new Error("SEAT_CODE_EXISTS", $"Mã chỗ ngồi / vùng ảo '{code}' đã tồn tại."));
        }

        // Bước 4: Nếu có chỉ định nhân viên ngồi cố định tại bàn, kiểm tra nhân viên tồn tại và đang hoạt động
        EmployeeContractDto? assignedEmployee = null;
        if (request.AssignedEmployeeId.HasValue)
        {
            assignedEmployee = await employeeLookup.GetByIdAsync(request.AssignedEmployeeId.Value, ct);
            if (assignedEmployee is null || !assignedEmployee.IsActive)
            {
                return Result.Failure<SeatResponse>(
                    new Error("EMPLOYEE_NOT_FOUND", "Nhân viên được phân bổ vào bàn không tồn tại hoặc đã nghỉ việc."));
            }
        }

        // Bước 5: Lưu entity Seat với đa giác serialize JSON, trạng thái khởi tạo EMPTY và số giây hoạt động hôm nay = 0
        var seat = new Seat
        {
            SeatCode = code,
            SeatName = string.IsNullOrWhiteSpace(request.SeatName) ? code : request.SeatName.Trim(),
            ZoneType = zoneType,
            CameraId = request.CameraId,
            DepartmentId = request.DepartmentId,
            AssignedEmployeeId = request.AssignedEmployeeId,
            PolygonPointsJson = JsonSerializer.Serialize(request.PolygonPoints, JsonOptions),
            CurrentState = SeatStateMachine.StateEmpty,
            ActiveSecondsToday = 0,
            StateUpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.Seats.Add(seat);
        await dbContext.SaveChangesAsync(ct);

        return Result.Success(MapSeatResponse(seat, request.PolygonPoints, assignedEmployee));
    }

    /// <summary>
    /// Xóa một vị trí bàn làm việc khỏi sơ đồ cùng toàn bộ lịch sử chuyển trạng thái (<c>SeatOccupancyLogs</c>) liên quan.
    /// </summary>
    public async Task<Result<bool>> DeleteSeatAsync(
        Guid seatId,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm vị trí ghế cần xóa
        var seat = await dbContext.Seats.FirstOrDefaultAsync(s => s.Id == seatId, ct);
        if (seat is null)
        {
            return Result.Failure<bool>(
                new Error("SEAT_NOT_FOUND", "Không tìm thấy vị trí bàn làm việc cần xóa."));
        }

        // Bước 2: Xóa trước các bản ghi log lịch sử của ghế rồi mới xóa ghế
        var logs = await dbContext.SeatOccupancyLogs.Where(l => l.SeatId == seatId).ToListAsync(ct);
        if (logs.Count > 0)
        {
            dbContext.SeatOccupancyLogs.RemoveRange(logs);
            await dbContext.SaveChangesAsync(ct);
        }

        dbContext.Seats.Remove(seat);
        await dbContext.SaveChangesAsync(ct);
        return Result.Success(true);
    }

    /// <summary>
    /// Cập nhật lại đa giác tọa độ ROI, loại vùng hoặc nhân viên được phân bổ của một bàn làm việc.
    /// Sau khi đổi vùng, trạng thái bàn được reset về <c>EMPTY</c> và xóa cờ debounce cảnh báo rời chỗ.
    /// </summary>
    public async Task<Result<SeatResponse>> UpdateSeatPolygonAsync(
        Guid seatId,
        UpdateSeatPolygonRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Tìm vị trí bàn theo ID
        var seat = await dbContext.Seats.FirstOrDefaultAsync(s => s.Id == seatId, ct);
        if (seat is null)
        {
            return Result.Failure<SeatResponse>(
                new Error("SEAT_NOT_FOUND", "Không tìm thấy vị trí bàn làm việc / vùng ảo."));
        }

        // Bước 2: Kiểm tra hợp lệ đa giác tọa độ mới theo loại vùng mục tiêu
        var targetZoneType = string.IsNullOrWhiteSpace(request.ZoneType)
            ? seat.ZoneType
            : request.ZoneType.Trim().ToUpperInvariant();

        var validation = PolygonValidator.Validate(request.PolygonPoints, targetZoneType);
        if (validation.IsFailure)
        {
            return Result.Failure<SeatResponse>(validation.Error);
        }

        // Bước 3: Nếu request có đổi nhân viên phụ trách thì xác minh nhân viên mới; nếu không thì giữ nguyên nhân viên cũ
        EmployeeContractDto? assignedEmployee = null;
        var targetEmployeeId = request.AssignedEmployeeId ?? seat.AssignedEmployeeId;
        if (request.AssignedEmployeeId.HasValue)
        {
            assignedEmployee = await employeeLookup.GetByIdAsync(request.AssignedEmployeeId.Value, ct);
            if (assignedEmployee is null || !assignedEmployee.IsActive)
            {
                return Result.Failure<SeatResponse>(
                    new Error("EMPLOYEE_NOT_FOUND", "Nhân viên được phân bổ vào bàn không tồn tại hoặc đã nghỉ việc."));
            }
            seat.AssignedEmployeeId = request.AssignedEmployeeId;
        }
        else if (targetEmployeeId.HasValue)
        {
            assignedEmployee = await employeeLookup.GetByIdAsync(targetEmployeeId.Value, ct);
        }

        // Bước 4: Ghi đa giác mới, reset trạng thái bàn về EMPTY để AI đo lại từ đầu và xóa cờ debounce
        seat.ZoneType = targetZoneType;
        seat.PolygonPointsJson = JsonSerializer.Serialize(request.PolygonPoints, JsonOptions);
        seat.CurrentState = SeatStateMachine.StateEmpty;
        seat.AwayStartedAt = null;
        seat.StateUpdatedAt = DateTimeOffset.UtcNow;
        SeatProlongedAlertEmitted[seat.Id] = false;

        await dbContext.SaveChangesAsync(ct);

        return Result.Success(MapSeatResponse(seat, request.PolygonPoints, assignedEmployee));
    }

    /// <summary>
    /// Lấy danh sách bàn làm việc trên sơ đồ (hỗ trợ lọc theo phòng ban, camera, nhân viên và tìm kiếm theo mã/tên bàn hoặc mã/tên NV),
    /// đồng thời tính toán trạng thái tạm dừng cảnh báo giờ nghỉ trưa (Lunchtime Mute) theo ca của từng nhân viên.
    /// </summary>
    public async Task<IReadOnlyList<SeatResponse>> GetSeatsAsync(
        Guid? departmentId = null,
        Guid? cameraId = null,
        Guid? employeeId = null,
        string? search = null,
        CancellationToken ct = default)
    {
        // Bước 1: Lọc bàn trong DB theo các tiêu chí phòng ban / camera / nhân viên (nếu có)
        var query = dbContext.Seats.AsQueryable();
        if (departmentId.HasValue)
        {
            query = query.Where(s => s.DepartmentId == departmentId.Value);
        }

        if (cameraId.HasValue)
        {
            query = query.Where(s => s.CameraId == cameraId.Value);
        }

        if (employeeId.HasValue)
        {
            query = query.Where(s => s.AssignedEmployeeId == employeeId.Value);
        }

        var normalizedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var seats = await query.OrderBy(s => s.SeatCode).ToListAsync(ct);
        var results = new List<SeatResponse>(seats.Count);

        // Bước 2: Chuẩn bị khung giờ nghỉ trưa mặc định và bộ đệm cache theo EmployeeId để tránh gọi lặp sang module Attendance
        var nowUtc = DateTimeOffset.UtcNow;
        var defaultLunchWindow = await workScheduleLookup.GetEmployeeLunchWindowAsync(null, ct);
        var lunchWindowCache = new Dictionary<Guid, (bool HasShift, TimeOnly? LunchStart, TimeOnly? LunchEnd)>();

        // Bước 3: Duyệt từng bàn -> nạp thông tin nhân viên, lọc từ khóa tìm kiếm, tính trạng thái nghỉ trưa và giải mã đa giác
        foreach (var seat in seats)
        {
            EmployeeContractDto? emp = null;
            if (seat.AssignedEmployeeId.HasValue)
            {
                emp = await employeeLookup.GetByIdAsync(seat.AssignedEmployeeId.Value, ct);
            }

            // Lọc từ khóa tìm kiếm trên cả mã/tên bàn và mã/tên nhân viên (không phân biệt hoa/thường)
            if (normalizedSearch is not null)
            {
                bool matches =
                    seat.SeatCode.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                    seat.SeatName.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                    (emp?.EmployeeCode.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (emp?.FullName.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!matches)
                {
                    continue;
                }
            }

            // Tra cứu khung giờ nghỉ trưa riêng của nhân viên (có cache trong phạm vi request)
            (bool HasShift, TimeOnly? LunchStart, TimeOnly? LunchEnd) lunchWindow = defaultLunchWindow;
            if (seat.AssignedEmployeeId.HasValue)
            {
                if (!lunchWindowCache.TryGetValue(seat.AssignedEmployeeId.Value, out lunchWindow))
                {
                    lunchWindow = await workScheduleLookup.GetEmployeeLunchWindowAsync(seat.AssignedEmployeeId.Value, ct);
                    lunchWindowCache[seat.AssignedEmployeeId.Value] = lunchWindow;
                }
            }

            // Xác định hiện tại có đang nằm trong giờ nghỉ trưa để Frontend hiển thị badge "Đang nghỉ trưa"
            var (hasLunchBreak, lunchStartStr, lunchEndStr, isLunchMuted) = ComputeLunchStatus(
                lunchWindow.HasShift,
                lunchWindow.LunchStart,
                lunchWindow.LunchEnd,
                nowUtc);

            var points = DeserializePolygon(seat.PolygonPointsJson);
            results.Add(MapSeatResponse(seat, points, emp, hasLunchBreak, lunchStartStr, lunchEndStr, isLunchMuted));
        }

        return results;
    }

    /// <summary>
    /// Cung cấp gói cấu hình vùng bàn (tọa độ đa giác chuẩn hóa [0.0, 1.0] và nguồn stream) cho AI Worker khi khởi động theo mã camera.
    /// </summary>
    public async Task<Result<CameraZoneConfigResponse>> GetCameraZoneConfigAsync(
        string cameraCode,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra mã camera và tìm camera tương ứng trong DB
        if (string.IsNullOrWhiteSpace(cameraCode))
        {
            return Result.Failure<CameraZoneConfigResponse>(
                new Error("INVALID_CAMERA_CODE", "Mã camera không được để trống."));
        }

        var normalizedCode = cameraCode.Trim().ToUpperInvariant();
        var camera = await dbContext.Cameras
            .FirstOrDefaultAsync(c => c.CameraCode == normalizedCode, ct);

        if (camera is null)
        {
            return Result.Failure<CameraZoneConfigResponse>(
                new Error("CAMERA_NOT_FOUND", $"Không tìm thấy cấu hình cho camera '{normalizedCode}'."));
        }

        // Bước 2: Tải toàn bộ vùng bàn thuộc camera và giải mã tọa độ đa giác JSON sang danh sách PolygonPointDto
        var seats = await dbContext.Seats
            .Where(s => s.CameraId == camera.Id)
            .OrderBy(s => s.SeatCode)
            .ToListAsync(ct);

        var zones = seats.Select(s => new CameraZoneItemDto(
            s.Id,
            s.SeatCode,
            s.SeatName,
            s.ZoneType,
            s.DepartmentId,
            s.AssignedEmployeeId,
            DeserializePolygon(s.PolygonPointsJson))).ToList();

        return Result.Success(new CameraZoneConfigResponse(
            camera.Id,
            camera.CameraCode,
            camera.CameraName,
            camera.StreamSource,
            camera.IsOnline,
            zones));
    }

    /// <summary>
    /// Hàm lõi đồng bộ trạng thái hiện diện chỗ ngồi theo thời gian thực từ AI Worker (YOLO + Face/Tracking):
    /// - Duyệt từng quan sát bàn (<c>Observations</c>), kiểm tra đơn nghỉ phép miễn trừ, khung giờ nghỉ trưa và đưa qua Máy trạng thái FSM (<see cref="SeatStateMachine.Evaluate"/>).
    /// - Phát hiện và sinh sự kiện cho: Rời chỗ quá lâu (<c>PROLONGED_ABSENCE</c> có debounce), Ngồi nhầm chỗ (<c>WRONG_SEAT</c>),
    ///   Chế độ Trực đêm Night Guard (Mức 1 OT / Mức 2 không OT / Mức 3 người lạ), Ban ngày chưa check-in / ngoài ca chưa OT, và Ngồi vào bàn khi chủ bàn đang nghỉ phép.
    /// - Commit toàn bộ thay đổi trạng thái &amp; log xuống DB trước rồi mới phát hàng loạt Integration Events để đảm bảo nhất quán dữ liệu.
    /// </summary>
    public async Task<Result<OccupancyStateSyncResponse>> SyncOccupancyStateAsync(
        OccupancyStateSyncRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra payload hợp lệ (phải có mã camera và ít nhất 1 quan sát chỗ ngồi)
        if (string.IsNullOrWhiteSpace(request.CameraCode))
        {
            return Result.Failure<OccupancyStateSyncResponse>(
                new Error("INVALID_CAMERA_CODE", "Payload đồng bộ thiếu mã camera (cameraCode)."));
        }

        if (request.Observations is null || request.Observations.Count == 0)
        {
            return Result.Failure<OccupancyStateSyncResponse>(
                new Error("EMPTY_OBSERVATIONS", "Danh sách trạng thái quan sát (observations) không được để trống."));
        }

        // Bước 2: Tìm camera theo mã chuẩn hóa
        var normalizedCamCode = request.CameraCode.Trim().ToUpperInvariant();
        var camera = await dbContext.Cameras
            .FirstOrDefaultAsync(c => c.CameraCode == normalizedCamCode, ct);

        if (camera is null)
        {
            return Result.Failure<OccupancyStateSyncResponse>(
                new Error("CAMERA_NOT_FOUND", $"Camera '{normalizedCamCode}' chưa được đăng ký trong hệ thống."));
        }

        // Bước 3: Cập nhật bộ đệm ảnh chụp mới nhất của Camera (dùng làm bằng chứng dự phòng khi có sự cố)
        if (!string.IsNullOrWhiteSpace(request.SnapshotBase64))
        {
            LatestCameraSnapshots[camera.Id] = request.SnapshotBase64;
        }

        // Bước 4: Nạp toàn bộ bàn thuộc camera vào Dictionary (tra cứu O(1) theo SeatCode) và khởi tạo các hàng đợi sự kiện chờ phát
        var capturedAtUtc = request.CapturedAtUtc ?? VietnamDateTime.Now;
        var seatsOnCamera = await dbContext.Seats
            .Where(s => s.CameraId == camera.Id)
            .ToDictionaryAsync(s => s.SeatCode, StringComparer.OrdinalIgnoreCase, ct);

        var transitionResults = new List<SeatStateTransitionResultDto>(request.Observations.Count);
        var pendingStateEvents = new List<SeatStateChangedIntegrationEvent>();
        var pendingProlongedEvents = new List<ProlongedAbsenceDetectedIntegrationEvent>();
        var pendingWrongSeatEvents = new List<WrongSeatDetectedIntegrationEvent>();
        var pendingSecurityEvents = new List<SecurityIncidentDetectedIntegrationEvent>();
        var pendingUnauthorizedOnLeaveEvents = new List<UnauthorizedSeatAccessDetectedIntegrationEvent>();
        var pendingAbsenceReturnedEvents = new List<SeatAbsenceReturnedIntegrationEvent>();
        int transitionsCount = 0;

        // Bước 5: Xử lý lần lượt từng quan sát chỗ ngồi (obs) do AI Worker gửi lên
        foreach (var obs in request.Observations)
        {
            if (string.IsNullOrWhiteSpace(obs.SeatCode) ||
                !seatsOnCamera.TryGetValue(obs.SeatCode.Trim(), out var seat))
            {
                return Result.Failure<OccupancyStateSyncResponse>(
                    new Error("SEAT_NOT_FOUND", $"Không tìm thấy vị trí bàn '{obs.SeatCode}' thuộc camera '{normalizedCamCode}'."));
            }

            // Bước 5.1: Kiểm tra xem chủ bàn có đơn nghỉ phép đã duyệt tại thời điểm này hay không (miễn trừ cảnh báo rời chỗ)
            bool hasApprovedExemption = false;
            bool isPaidExemption = false;
            string? exemptionLeaveType = null;

            if (seat.AssignedEmployeeId.HasValue && leaveLookup is not null)
            {
                var leaveCheck = await leaveLookup.CheckApprovedLeaveAsync(seat.AssignedEmployeeId.Value, capturedAtUtc, ct);
                if (leaveCheck.HasApprovedLeave)
                {
                    hasApprovedExemption = true;
                    isPaidExemption = leaveCheck.IsPaid;
                    exemptionLeaveType = leaveCheck.LeaveType;
                }
            }

            // Bước 5.2: Chuẩn hóa trạng thái đầu vào cho FSM (xử lý bàn EMPTY vừa reset hoặc vừa mới rời đi)
            var effectiveThreshold = request.ProlongedAbsenceThresholdSeconds ?? SeatStateMachine.DefaultProlongedAbsenceSeconds;
            var effectiveCurrentState = seat.CurrentState;
            if (!obs.IsOccupied && obs.UnoccupiedContinuousSeconds == 0 && obs.UnoccupiedContinuousFrames == 0)
            {
                // AI Service báo bàn đang ở trạng thái EMPTY gốc (chưa có phiên ngồi hoặc vừa reset) -> xóa cờ debounce
                effectiveCurrentState = SeatStateMachine.StateEmpty;
                seat.CurrentState = SeatStateMachine.StateEmpty;
                seat.AwayStartedAt = null;
                SeatProlongedAlertEmitted[seat.Id] = false;
            }
            else if (string.Equals(effectiveCurrentState, SeatStateMachine.StateEmpty, StringComparison.OrdinalIgnoreCase) &&
                     !obs.IsOccupied &&
                     obs.UnoccupiedContinuousSeconds > 0)
            {
                // Đã có bộ đếm rời chỗ từ AI nhưng DB đang là EMPTY -> đưa tạm sang TEMP_AWAY để FSM đánh giá ngưỡng vắng mặt
                effectiveCurrentState = SeatStateMachine.StateTempAway;
            }

            // Nếu đã có người ngồi lại hoặc thời gian rời chỗ chưa chạm ngưỡng -> reset cờ debounce cho phiên rời chỗ tiếp theo
            if (obs.IsOccupied || (obs.UnoccupiedContinuousSeconds > 0 && obs.UnoccupiedContinuousSeconds < effectiveThreshold))
            {
                SeatProlongedAlertEmitted[seat.Id] = false;
            }

            // Bước 5.3: Lấy khung giờ nghỉ trưa của nhân viên gán tại bàn (nếu ca không có nghỉ trưa thì hasLunchBreak = false)
            var (hasShift, lunchStart, lunchEnd) = await workScheduleLookup.GetEmployeeLunchWindowAsync(
                seat.AssignedEmployeeId,
                ct);
            bool hasLunchBreak = !hasShift || (lunchStart.HasValue && lunchEnd.HasValue);

            // Bước 5.4: Đóng gói ngữ cảnh đầu vào và chạy Máy trạng thái hữu hạn (SeatStateMachine.Evaluate)
            var evalContext = new SeatStateMachine.StateEvaluationContext(
                CurrentState: effectiveCurrentState,
                StateUpdatedAtUtc: seat.StateUpdatedAt,
                CurrentActiveSecondsToday: seat.ActiveSecondsToday,
                AssignedEmployeeId: seat.AssignedEmployeeId,
                IsOccupied: obs.IsOccupied,
                UnoccupiedContinuousFrames: obs.UnoccupiedContinuousFrames,
                UnoccupiedContinuousSeconds: obs.UnoccupiedContinuousSeconds,
                DetectedEmployeeId: obs.DetectedEmployeeId,
                CapturedAtUtc: capturedAtUtc,
                ProlongedAbsenceThresholdSeconds: request.ProlongedAbsenceThresholdSeconds ?? SeatStateMachine.DefaultProlongedAbsenceSeconds,
                LunchStart: lunchStart,
                LunchEnd: lunchEnd,
                HasApprovedExemption: hasApprovedExemption,
                IsPaidExemption: isPaidExemption,
                ExemptionLeaveType: exemptionLeaveType,
                HasLunchBreak: hasLunchBreak,
                CurrentTotalAwaySecondsToday: seat.TotalAwaySecondsToday,
                AwayStartedAtUtc: seat.AwayStartedAt);

            var outcome = SeatStateMachine.Evaluate(evalContext);

            // Bỏ qua gói tin đến trễ (out-of-order); nếu hợp lệ thì cộng dồn ActiveSecondsToday, TotalAwaySecondsToday và cập nhật mốc thời gian
            if (!outcome.IsIgnoredOutOfOrder)
            {
                seat.ActiveSecondsToday = outcome.UpdatedActiveSecondsToday;
                seat.TotalAwaySecondsToday = outcome.UpdatedTotalAwaySecondsToday;
                seat.AwayStartedAt = outcome.UpdatedAwayStartedAtUtc;
                seat.StateUpdatedAt = outcome.UpdatedStateTimestampUtc;
            }

            // Bước 5.5: Nếu trạng thái bàn thực sự thay đổi -> ghi SeatOccupancyLog và xếp hàng các Integration Events tương ứng
            if (outcome.StateChanged)
            {
                transitionsCount++;
                seat.CurrentState = outcome.NewState;

                var logEntry = new SeatOccupancyLog
                {
                    SeatId = seat.Id,
                    DetectedEmployeeId = obs.DetectedEmployeeId ?? seat.AssignedEmployeeId,
                    PreviousState = outcome.PreviousState,
                    NewState = outcome.NewState,
                    DurationSeconds = outcome.PreviousStateDurationSeconds,
                    RecordedAt = capturedAtUtc
                };
                dbContext.SeatOccupancyLogs.Add(logEntry);

                // Sự kiện cập nhật sơ đồ ghế real-time qua SignalR và đồng bộ Reporting
                pendingStateEvents.Add(new SeatStateChangedIntegrationEvent(
                    Guid.NewGuid(),
                    capturedAtUtc,
                    seat.Id,
                    seat.SeatCode,
                    seat.CameraId,
                    seat.DepartmentId,
                    seat.AssignedEmployeeId,
                    obs.DetectedEmployeeId,
                    outcome.PreviousState,
                    outcome.NewState,
                    outcome.PreviousStateDurationSeconds,
                    seat.ActiveSecondsToday,
                    outcome.IsLunchMuted,
                    hasLunchBreak ? (lunchStart ?? SeatStateMachine.DefaultLunchStart).ToString("HH:mm") : null,
                    hasLunchBreak ? (lunchEnd ?? SeatStateMachine.DefaultLunchEnd).ToString("HH:mm") : null,
                    seat.TotalAwaySecondsToday));

                // Nếu nhân viên vừa quay lại bàn sau khi rời chỗ -> phát sự kiện cập nhật thẻ sự cố & tổng thời gian rời chỗ
                if (outcome.ReturnedFromAbsence)
                {
                    pendingAbsenceReturnedEvents.Add(new SeatAbsenceReturnedIntegrationEvent(
                        Guid.NewGuid(),
                        capturedAtUtc,
                        seat.Id,
                        seat.SeatCode,
                        seat.CameraId,
                        seat.DepartmentId,
                        seat.AssignedEmployeeId ?? obs.DetectedEmployeeId,
                        outcome.ReturnedAwayDurationSeconds,
                        seat.TotalAwaySecondsToday,
                        outcome.WasProlongedAbsence));
                }

                // Nếu nhân viên đang ở PRESENT hoặc mới TEMP_AWAY -> Reset cờ đã báo vắng mặt cho bàn này
                if (outcome.NewState == SeatStateMachine.StatePresent || outcome.NewState == SeatStateMachine.StateTempAway)
                {
                    SeatProlongedAlertEmitted[seat.Id] = false;
                }

                // Kịch bản A: Rời chỗ quá thời gian quy định (PROLONGED_AWAY)
                if (outcome.ProlongedAbsenceAlertTriggered)
                {
                    // Debounce: Mỗi phiên rời bàn chỉ phát đúng 1 cảnh báo cho đến khi nhân viên quay lại bàn
                    bool alreadyEmitted = SeatProlongedAlertEmitted.TryGetValue(seat.Id, out var emitted) && emitted;
                    if (!alreadyEmitted)
                    {
                        SeatProlongedAlertEmitted[seat.Id] = true;

                        var targetEmployeeId = seat.AssignedEmployeeId ?? obs.DetectedEmployeeId;
                        if (!targetEmployeeId.HasValue)
                        {
                            var activeEmployees = await employeeLookup.GetAllActiveAsync(ct);
                            targetEmployeeId = activeEmployees.FirstOrDefault()?.EmployeeId;
                        }

                        pendingProlongedEvents.Add(new ProlongedAbsenceDetectedIntegrationEvent(
                            Guid.NewGuid(),
                            capturedAtUtc,
                            seat.Id,
                            seat.SeatCode,
                            seat.DepartmentId,
                            targetEmployeeId,
                            outcome.PreviousStateDurationSeconds));

                        // Đồng thời tạo sự cố an ninh (PROLONGED_ABSENCE - Mức 2) kèm ảnh chụp hiện trường gửi về SOC
                        var incidentId = Guid.NewGuid();
                        var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                            ? request.SnapshotBase64
                            : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                        string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);
                        var actionSummary = $"Cảnh báo ra khỏi chỗ quá thời gian: Nhân viên rời vị trí tại bàn {seat.SeatCode} quá thời gian quy định ({outcome.PreviousStateDurationSeconds:F0}s >= {effectiveThreshold}s).";

                        pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                            Guid.NewGuid(),
                            capturedAtUtc,
                            incidentId,
                            camera.Id,
                            seat.DepartmentId,
                            targetEmployeeId,
                            "LEVEL_2_UNAUTH",
                            snapshotObjectKey,
                            IncidentType: "PROLONGED_ABSENCE",
                            SeatCode: seat.SeatCode,
                            ActionSummary: actionSummary,
                            AwayDurationSeconds: outcome.PreviousStateDurationSeconds));
                    }
                }

                // Kịch bản B: Phát hiện nhân viên khác ngồi nhầm vào bàn đã gán cố định (WRONG_SEAT)
                if (outcome.WrongSeatAlertTriggered &&
                    seat.AssignedEmployeeId.HasValue &&
                    obs.DetectedEmployeeId.HasValue)
                {
                    pendingWrongSeatEvents.Add(new WrongSeatDetectedIntegrationEvent(
                        Guid.NewGuid(),
                        capturedAtUtc,
                        seat.Id,
                        seat.SeatCode,
                        seat.DepartmentId,
                        seat.AssignedEmployeeId.Value,
                        obs.DetectedEmployeeId.Value));
                }

                // Kịch bản C: Kiểm tra Cảnh báo An ninh Chỗ ngồi khi bàn vừa chuyển sang trạng thái PRESENT (có người ngồi)
                if (outcome.NewState == SeatStateMachine.StatePresent && !hasApprovedExemption)
                {
                    // Kiểm tra xem thời điểm hiện tại có đang trong chế độ Trực đêm (19:00-06:30 UTC+7, cuối tuần, ngày lễ)
                    bool isNightGuard = nightGuardLookup is not null &&
                                        await nightGuardLookup.IsNightGuardActiveAsync(capturedAtUtc, ct);

                    if (isNightGuard)
                    {
                        // Nhánh C1 (Night Guard đang BẬT):
                        // - Nhận diện được nhân viên -> kiểm tra OT: có OT -> Mức 1 (im lặng), không OT -> Mức 2 (cảnh báo)
                        // - Không nhận diện được khuôn mặt -> Mức 3 (đột nhập / người lạ khẩn cấp)
                        if (obs.DetectedEmployeeId.HasValue)
                        {
                            var detectedEmpId = obs.DetectedEmployeeId.Value;
                            var scheduleCheck = await workScheduleLookup.ValidateEmployeePresenceTimeAsync(
                                detectedEmpId,
                                capturedAtUtc,
                                gracePeriodMinutes: 20,
                                ct);

                            if (scheduleCheck.IsWithinApprovedOt)
                            {
                                var incidentId = Guid.NewGuid();
                                var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                                    ? request.SnapshotBase64
                                    : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                                string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);

                                pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                                    Guid.NewGuid(),
                                    capturedAtUtc,
                                    incidentId,
                                    camera.Id,
                                    seat.DepartmentId,
                                    detectedEmpId,
                                    "LEVEL_1_OT",
                                    snapshotObjectKey,
                                    IncidentType: "APPROVED_OT_PRESENCE",
                                    SeatCode: seat.SeatCode,
                                    ActionSummary: $"[NIGHT GUARD] Nhân viên làm việc tại bàn {seat.SeatCode} trong khung giờ trực đêm với đơn OT đã được duyệt."));
                            }
                            else if (!scheduleCheck.IsAuthorizedToWork)
                            {
                                var actionSummary = $"[NIGHT GUARD] Cảnh báo Mức 2: Nhân viên hiện diện tại bàn {seat.SeatCode} ngoài giờ/cuối tuần/ngày lễ nhưng chưa có đơn OT được duyệt.";
                                var incidentId = Guid.NewGuid();
                                var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                                    ? request.SnapshotBase64
                                    : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                                string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);

                                pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                                    Guid.NewGuid(),
                                    capturedAtUtc,
                                    incidentId,
                                    camera.Id,
                                    seat.DepartmentId,
                                    detectedEmpId,
                                    "LEVEL_2_UNAUTH",
                                    snapshotObjectKey,
                                    IncidentType: "UNREGISTERED_AFTER_HOURS_PRESENCE",
                                    SeatCode: seat.SeatCode,
                                    ActionSummary: actionSummary));
                            }
                        }
                        else if (outcome.StateChanged)
                        {
                            var actionSummary = $"[NIGHT GUARD] Cảnh báo Mức 3: Phát hiện người lạ không xác định danh tính tại bàn {seat.SeatCode} trong giờ trực đêm.";
                            var incidentId = Guid.NewGuid();
                            var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                                ? request.SnapshotBase64
                                : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                            string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);

                            pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                                Guid.NewGuid(),
                                capturedAtUtc,
                                incidentId,
                                camera.Id,
                                seat.DepartmentId,
                                seat.AssignedEmployeeId,
                                "LEVEL_3_BREACH",
                                snapshotObjectKey,
                                IncidentType: seat.AssignedEmployeeId.HasValue ? "STRANGER_AT_UNCHECKED_DESK" : "SECURITY_BREACH",
                                SeatCode: seat.SeatCode,
                                ActionSummary: actionSummary));
                        }
                    }
                    else if (seat.AssignedEmployeeId.HasValue)
                    {
                        // Nhánh C2 (Ban ngày - giờ hành chính): đối chiếu chéo với dữ liệu chấm công (Attendance)
                        var localTime = capturedAtUtc.ToOffset(TimeSpan.FromHours(7));
                        var workDate = DateOnly.FromDateTime(localTime.DateTime);
                        bool hasCheckedIn = await workScheduleLookup.HasEmployeeCheckedInTodayAsync(
                            seat.AssignedEmployeeId.Value,
                            workDate,
                            ct);

                        if (!hasCheckedIn)
                        {
                            // Kịch bản 1: Chủ bàn chưa chấm công vào cổng nhưng đã có người ngồi tại bàn -> Cảnh báo Mức 3 (người lạ chiếm chỗ)
                            var actionSummary = $"Phát hiện người lạ/chưa check-in chiếm chỗ tại bàn {seat.SeatCode} trong khi nhân viên chưa check-in vào công ty.";
                            var incidentId = Guid.NewGuid();
                            var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                                ? request.SnapshotBase64
                                : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                            string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);

                            pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                                Guid.NewGuid(),
                                capturedAtUtc,
                                incidentId,
                                camera.Id,
                                seat.DepartmentId,
                                seat.AssignedEmployeeId,
                                "LEVEL_3_BREACH",
                                snapshotObjectKey,
                                IncidentType: "STRANGER_AT_UNCHECKED_DESK",
                                SeatCode: seat.SeatCode,
                                ActionSummary: actionSummary));
                        }
                        else
                        {
                            // Kịch bản 2: Nhân viên ĐÃ CHẤM CÔNG -> Kiểm tra xem thời điểm ngồi có nằm trong ca hành chính (+20p ân hạn) hoặc đơn OT không
                            var scheduleCheck = await workScheduleLookup.ValidateEmployeePresenceTimeAsync(
                                seat.AssignedEmployeeId.Value,
                                capturedAtUtc,
                                gracePeriodMinutes: 20,
                                ct);

                            // Nếu ngoài ca hành chính VÀ chưa có đơn OT được duyệt -> Báo Mức 2 (Hiện diện ngoài giờ chưa duyệt OT)
                            if (!scheduleCheck.IsAuthorizedToWork)
                            {
                                var actionSummary = $"Cảnh báo hiện diện ngoài giờ chưa có đơn OT được duyệt: Nhân viên ngồi tại bàn {seat.SeatCode} ngoài ca hành chính (+20p ân hạn) và chưa có đơn OT phê duyệt.";
                                var incidentId = Guid.NewGuid();
                                var snapshotToSave = !string.IsNullOrWhiteSpace(request.SnapshotBase64)
                                    ? request.SnapshotBase64
                                    : LatestCameraSnapshots.GetValueOrDefault(camera.Id);
                                string snapshotObjectKey = await TrySaveDeskSnapshotAsync(incidentId, capturedAtUtc, snapshotToSave, ct);

                                pendingSecurityEvents.Add(new SecurityIncidentDetectedIntegrationEvent(
                                    Guid.NewGuid(),
                                    capturedAtUtc,
                                    incidentId,
                                    camera.Id,
                                    seat.DepartmentId,
                                    seat.AssignedEmployeeId,
                                    "LEVEL_2_UNAUTH",
                                    snapshotObjectKey,
                                    IncidentType: "UNREGISTERED_AFTER_HOURS_PRESENCE",
                                    SeatCode: seat.SeatCode,
                                    ActionSummary: actionSummary));
                            }
                        }
                    }
                }

                // Kịch bản D: Phát hiện có người ngồi vào bàn trong khi chủ bàn đang có đơn nghỉ phép đã duyệt
                if (outcome.UnauthorizedAccessOnLeaveTriggered &&
                    seat.AssignedEmployeeId.HasValue)
                {
                    pendingUnauthorizedOnLeaveEvents.Add(new UnauthorizedSeatAccessDetectedIntegrationEvent(
                        Guid.NewGuid(),
                        capturedAtUtc,
                        seat.Id,
                        seat.SeatCode,
                        seat.CameraId,
                        seat.DepartmentId,
                        seat.AssignedEmployeeId.Value,
                        obs.DetectedEmployeeId,
                        exemptionLeaveType));
                }
            }

            // Ghi nhận kết quả đánh giá từng bàn để trả về trong response cho AI Worker
            transitionResults.Add(new SeatStateTransitionResultDto(
                seat.Id,
                seat.SeatCode,
                outcome.PreviousState,
                outcome.NewState,
                outcome.StateChanged,
                outcome.PreviousStateDurationSeconds,
                seat.ActiveSecondsToday,
                outcome.IsLunchMuted,
                outcome.ProlongedAbsenceAlertTriggered,
                outcome.WrongSeatAlertTriggered,
                outcome.Message,
                seat.TotalAwaySecondsToday,
                outcome.ReturnedFromAbsence,
                outcome.ReturnedAwayDurationSeconds));
        }

        // Bước 6: Lưu toàn bộ thay đổi trạng thái bàn & log vào DB trước (dùng CancellationToken.None để tránh ngắt ngang khi client timeout)
        await dbContext.SaveChangesAsync(CancellationToken.None);

        // Bước 7: Phát toàn bộ Integration Events sau khi dữ liệu đã commit thành công xuống DB (đảm bảo mẫu Transactional-like safety)
        foreach (var stateEvt in pendingStateEvents)
        {
            await eventBus.PublishAsync(stateEvt, CancellationToken.None);
        }

        foreach (var prolongedEvt in pendingProlongedEvents)
        {
            await eventBus.PublishAsync(prolongedEvt, CancellationToken.None);
        }

        foreach (var wrongSeatEvt in pendingWrongSeatEvents)
        {
            await eventBus.PublishAsync(wrongSeatEvt, CancellationToken.None);
        }

        foreach (var unauthSeatEvt in pendingUnauthorizedOnLeaveEvents)
        {
            await eventBus.PublishAsync(unauthSeatEvt, ct);
        }

        foreach (var secEvt in pendingSecurityEvents)
        {
            await eventBus.PublishAsync(secEvt, CancellationToken.None);
        }

        foreach (var returnEvt in pendingAbsenceReturnedEvents)
        {
            await eventBus.PublishAsync(returnEvt, CancellationToken.None);
        }

        return Result.Success(new OccupancyStateSyncResponse(
            normalizedCamCode,
            capturedAtUtc,
            transitionResults.Count,
            transitionsCount,
            transitionResults));
    }

    /// <summary>
    /// Lấy nhật ký lịch sử chuyển trạng thái chỗ ngồi gần nhất (mặc định 50 bản ghi, giới hạn [1..500]),
    /// có hỗ trợ lọc theo từng vị trí bàn (<paramref name="seatId"/>).
    /// </summary>
    public async Task<IReadOnlyList<SeatOccupancyLogResponse>> GetOccupancyLogsAsync(
        Guid? seatId = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        // Giới hạn số lượng bản ghi trả về trong [1, 500] và join với bảng Seats để lấy SeatCode
        var clampedLimit = Math.Clamp(limit, 1, 500);
        var query = from log in dbContext.SeatOccupancyLogs
                    join seat in dbContext.Seats on log.SeatId equals seat.Id
                    select new { Log = log, seat.SeatCode };

        if (seatId.HasValue)
        {
            query = query.Where(x => x.Log.SeatId == seatId.Value);
        }

        var items = await query
            .OrderByDescending(x => x.Log.RecordedAt)
            .Take(clampedLimit)
            .ToListAsync(ct);

        return items.Select(x => new SeatOccupancyLogResponse(
            x.Log.Id,
            x.Log.SeatId,
            x.SeatCode,
            x.Log.DetectedEmployeeId,
            x.Log.PreviousState,
            x.Log.NewState,
            x.Log.DurationSeconds,
            x.Log.RecordedAt)).ToList();
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="Camera"/> sang DTO <see cref="CameraResponse"/>
    /// và ký Presigned URL 15 phút cho ảnh khung hình hiệu chuẩn (nếu đã tải lên).
    /// </summary>
    private async Task<CameraResponse> MapCameraResponseAsync(Camera camera, CancellationToken ct)
    {
        string? presignedUrl = null;
        if (!string.IsNullOrWhiteSpace(camera.CalibrationFrameKey))
        {
            presignedUrl = await objectStorage.GetPresignedUrlAsync(camera.CalibrationFrameKey, 15, ct);
        }

        return new CameraResponse(
            camera.Id,
            camera.CameraCode,
            camera.CameraName,
            camera.CameraType,
            camera.DepartmentId,
            camera.StreamSource,
            camera.CalibrationFrameKey,
            presignedUrl,
            camera.IsOnline,
            camera.CreatedAt);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: tính toán thông tin khung giờ nghỉ trưa của bàn và xác định thời điểm hiện tại (giờ VN UTC+7)
    /// có đang nằm trong giờ nghỉ trưa (<c>IsLunchMuted = true</c>) hay không (hỗ trợ cả khung giờ vắt qua nửa đêm).
    /// </summary>
    private static (bool HasLunchBreak, string? LunchStart, string? LunchEnd, bool IsLunchMuted) ComputeLunchStatus(
        bool hasShift,
        TimeOnly? lunchStart,
        TimeOnly? lunchEnd,
        DateTimeOffset nowUtc)
    {
        // Nếu nhân viên có ca làm việc riêng nhưng ca đó không cấu hình giờ nghỉ trưa -> không bật Lunchtime Mute
        bool hasLunchBreak = !hasShift || (lunchStart.HasValue && lunchEnd.HasValue);
        if (!hasLunchBreak)
        {
            return (false, null, null, false);
        }

        // Lấy khung giờ nghỉ trưa của ca hoặc rơi về mặc định hệ thống (12:00 - 13:30)
        var effStart = lunchStart ?? SeatStateMachine.DefaultLunchStart;
        var effEnd = lunchEnd ?? SeatStateMachine.DefaultLunchEnd;
        var currentTime = VietnamDateTime.ToVietnamTimeOnly(nowUtc);

        // Kiểm tra currentTime có nằm trong [effStart, effEnd] (hỗ trợ cả trường hợp effStart > effEnd qua nửa đêm)
        bool isLunch = effStart <= effEnd
            ? currentTime >= effStart && currentTime <= effEnd
            : currentTime >= effStart || currentTime <= effEnd;

        return (true, effStart.ToString("HH:mm"), effEnd.ToString("HH:mm"), isLunch);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="Seat"/>, danh sách đỉnh đa giác, thông tin nhân viên và trạng thái nghỉ trưa sang <see cref="SeatResponse"/>.
    /// </summary>
    private static SeatResponse MapSeatResponse(
        Seat seat,
        IReadOnlyList<PolygonPointDto> points,
        EmployeeContractDto? assignedEmployee,
        bool hasLunchBreak = true,
        string? lunchStart = null,
        string? lunchEnd = null,
        bool isLunchMuted = false)
    {
        return new SeatResponse(
            seat.Id,
            seat.SeatCode,
            seat.SeatName,
            seat.ZoneType,
            seat.CameraId,
            seat.DepartmentId,
            seat.AssignedEmployeeId,
            assignedEmployee?.EmployeeCode,
            assignedEmployee?.FullName,
            points,
            seat.CurrentState,
            seat.ActiveSecondsToday,
            seat.StateUpdatedAt,
            hasLunchBreak,
            lunchStart,
            lunchEnd,
            isLunchMuted,
            seat.TotalAwaySecondsToday,
            seat.AwayStartedAt);
    }

    /// <summary>
    /// Đưa toàn bộ bàn làm việc thuộc một Camera về trạng thái <c>EMPTY</c>, ghi log chuyển trạng thái,
    /// xóa cờ debounce và phát sự kiện SignalR (thường gọi khi AI Worker khởi động lại hoặc dừng stream camera).
    /// </summary>
    public async Task<Result<int>> ResetCameraSeatsAsync(string cameraCode, CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra mã camera và tra cứu camera (AsNoTracking vì chỉ cần Id)
        if (string.IsNullOrWhiteSpace(cameraCode))
        {
            return Result.Failure<int>(new Error("INVALID_CAMERA_CODE", "Mã camera không được để trống."));
        }

        var normalizedCamCode = cameraCode.Trim().ToUpperInvariant();
        var camera = await dbContext.Cameras
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CameraCode == normalizedCamCode, ct);

        if (camera is null)
        {
            return Result.Failure<int>(new Error("CAMERA_NOT_FOUND", $"Không tìm thấy camera '{normalizedCamCode}'."));
        }

        // Bước 2: Lấy tất cả các bàn thuộc camera này
        var seats = await dbContext.Seats
            .Where(s => s.CameraId == camera.Id)
            .ToListAsync(ct);

        if (seats.Count == 0)
        {
            return Result.Success(0);
        }

        // Bước 3: Reset cờ debounce và đưa mọi bàn chưa EMPTY về EMPTY kèm ghi log + chuẩn bị sự kiện
        var now = DateTimeOffset.UtcNow;
        int resetCount = 0;
        var pendingEvents = new List<SeatStateChangedIntegrationEvent>();

        foreach (var seat in seats)
        {
            SeatProlongedAlertEmitted[seat.Id] = false;
            var prevState = seat.CurrentState;
            if (prevState != SeatStateMachine.StateEmpty)
            {
                seat.CurrentState = SeatStateMachine.StateEmpty;
                seat.AwayStartedAt = null;
                seat.StateUpdatedAt = now;
                resetCount++;

                var logEntry = new SeatOccupancyLog
                {
                    SeatId = seat.Id,
                    DetectedEmployeeId = seat.AssignedEmployeeId,
                    PreviousState = prevState,
                    NewState = SeatStateMachine.StateEmpty,
                    DurationSeconds = 0,
                    RecordedAt = now
                };
                dbContext.SeatOccupancyLogs.Add(logEntry);

                pendingEvents.Add(new SeatStateChangedIntegrationEvent(
                    Guid.NewGuid(),
                    now,
                    seat.Id,
                    seat.SeatCode,
                    seat.CameraId,
                    seat.DepartmentId,
                    seat.AssignedEmployeeId,
                    null,
                    prevState,
                    SeatStateMachine.StateEmpty,
                    0,
                    seat.ActiveSecondsToday));
            }
        }

        // Bước 4: Chỉ ghi DB và bắn sự kiện nếu thực sự có ít nhất 1 bàn thay đổi trạng thái
        if (resetCount > 0)
        {
            await dbContext.SaveChangesAsync(ct);
            foreach (var evt in pendingEvents)
            {
                await eventBus.PublishAsync(evt, ct);
            }
        }

        return Result.Success(resetCount);
    }

    /// <summary>
    /// Thực hiện thao tác quản trị hàng loạt trên danh sách nhiều bàn làm việc cùng lúc:
    /// <c>SET_STATE</c> (ép đổi trạng thái + ghi log + phát event), <c>UNASSIGN_EMPLOYEE</c> (gỡ nhân viên khỏi bàn),
    /// <c>CHANGE_ZONE_TYPE</c> (đổi loại vùng) hoặc <c>DELETE</c> (xóa hàng loạt).
    /// </summary>
    public async Task<Result<BatchSeatActionResult>> BatchUpdateSeatsAsync(
        BatchSeatActionRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra danh sách SeatIds đầu vào không rỗng và tồn tại trong DB
        if (request.SeatIds is null || request.SeatIds.Count == 0)
        {
            return Result.Failure<BatchSeatActionResult>(
                new Error("EMPTY_SEAT_IDS", "Danh sách bàn cần thao tác không được để trống."));
        }

        var seats = await dbContext.Seats
            .Where(s => request.SeatIds.Contains(s.Id))
            .ToListAsync(ct);

        if (seats.Count == 0)
        {
            return Result.Failure<BatchSeatActionResult>(
                new Error("SEATS_NOT_FOUND", "Không tìm thấy bàn làm việc nào tương ứng."));
        }

        var now = DateTimeOffset.UtcNow;
        var pendingEvents = new List<SeatStateChangedIntegrationEvent>();
        var action = request.Action?.Trim().ToUpperInvariant() ?? "SET_STATE";
        int processedCount = 0;

        // Bước 2: Phân nhánh xử lý theo mã hành động (action)
        switch (action)
        {
            case "SET_STATE":
                // Ép chuyển trạng thái các bàn đang khác targetState, ghi log và xếp hàng sự kiện SignalR
                var targetState = request.NewState?.Trim().ToUpperInvariant() ?? SeatStateMachine.StateEmpty;
                foreach (var seat in seats)
                {
                    if (seat.CurrentState != targetState)
                    {
                        var prevState = seat.CurrentState;
                        seat.CurrentState = targetState;
                        seat.StateUpdatedAt = now;
                        processedCount++;

                        dbContext.SeatOccupancyLogs.Add(new SeatOccupancyLog
                        {
                            SeatId = seat.Id,
                            DetectedEmployeeId = seat.AssignedEmployeeId,
                            PreviousState = prevState,
                            NewState = targetState,
                            DurationSeconds = 0,
                            RecordedAt = now
                        });

                        pendingEvents.Add(new SeatStateChangedIntegrationEvent(
                            Guid.NewGuid(),
                            now,
                            seat.Id,
                            seat.SeatCode,
                            seat.CameraId,
                            seat.DepartmentId,
                            seat.AssignedEmployeeId,
                            null,
                            prevState,
                            targetState,
                            0,
                            seat.ActiveSecondsToday));
                    }
                }
                break;

            case "UNASSIGN_EMPLOYEE":
                // Gỡ liên kết nhân viên khỏi tất cả các bàn được chọn
                foreach (var seat in seats)
                {
                    if (seat.AssignedEmployeeId.HasValue)
                    {
                        seat.AssignedEmployeeId = null;
                        processedCount++;
                    }
                }
                break;

            case "CHANGE_ZONE_TYPE":
                // Đổi loại vùng (WORK_DESK / RESTRICTED_ZONE...) cho tất cả các bàn được chọn
                var zoneType = request.ZoneType?.Trim().ToUpperInvariant() ?? "WORK_DESK";
                foreach (var seat in seats)
                {
                    seat.ZoneType = zoneType;
                    processedCount++;
                }
                break;

            case "DELETE":
                // Xóa toàn bộ các bàn được chọn khỏi DB
                dbContext.Seats.RemoveRange(seats);
                processedCount = seats.Count;
                break;

            default:
                return Result.Failure<BatchSeatActionResult>(
                    new Error("INVALID_ACTION", $"Hành động '{action}' không hợp lệ."));
        }

        // Bước 3: Lưu DB và phát các sự kiện thay đổi trạng thái (nếu có)
        await dbContext.SaveChangesAsync(ct);

        foreach (var evt in pendingEvents)
        {
            await eventBus.PublishAsync(evt, ct);
        }

        return Result.Success(new BatchSeatActionResult(
            processedCount,
            action,
            $"Thao tác '{action}' thành công trên {processedCount}/{seats.Count} bàn làm việc."));
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: giải mã chuỗi JSON lưu danh sách đỉnh đa giác bàn làm việc sang <see cref="PolygonPointDto"/>.
    /// Trả về danh sách rỗng nếu JSON rỗng hoặc bị lỗi định dạng thay vì ném ngoại lệ.
    /// </summary>
    private static IReadOnlyList<PolygonPointDto> DeserializePolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<PolygonPointDto>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: giải mã ảnh hiện trường dạng Base64 từ AI Worker, lưu ngay xuống đĩa cục bộ Backend
    /// và đẩy bất đồng bộ lên Object Storage (R2/MinIO) trên luồng nền (<c>Task.Run</c>) để không làm chậm vòng lặp xử lý nhiều bàn.
    /// </summary>
    private async Task<string> TrySaveDeskSnapshotAsync(
        Guid incidentId,
        DateTimeOffset capturedAtUtc,
        string? snapshotBase64,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(snapshotBase64))
        {
            return string.Empty;
        }

        try
        {
            // Bước 1: Tạo đường dẫn lưu trữ theo ngày và mã sự cố
            var dateFolder = capturedAtUtc.ToString("yyyy-MM-dd");
            var objectKey = $"security_evidence/{dateFolder}/incident_{incidentId:N}_snapshot.jpg";

            // Bước 2: Cắt bỏ tiền tố Data URI (ví dụ "data:image/jpeg;base64,") nếu có rồi giải mã sang byte[]
            var cleanBase64 = snapshotBase64.Trim();
            var commaIdx = cleanBase64.IndexOf(',');
            if (commaIdx >= 0)
            {
                cleanBase64 = cleanBase64.Substring(commaIdx + 1);
            }

            var fileBytes = Convert.FromBase64String(cleanBase64);

            // Bước 3: Lưu bản sao cục bộ trước để đảm bảo ảnh sẵn sàng xem ngay lập tức
            var localFilePath = Path.Combine(AppContext.BaseDirectory, "storage", objectKey.Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(localFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllBytesAsync(localFilePath, fileBytes, CancellationToken.None);

            // Bước 4: Đẩy ảnh lên Object Storage (Cloudflare R2/MinIO) trên luồng nền (fire-and-forget an toàn có try/catch)
            _ = Task.Run(async () =>
            {
                try
                {
                    using var uploadStream = new MemoryStream(fileBytes);
                    await objectStorage.UploadFileAsync(objectKey, uploadStream, "image/jpeg", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SNAPSHOT-STORAGE-WARN] Chưa đồng bộ lên S3/R2 ({ex.Message}), sự cố sử dụng file local: {localFilePath}");
                }
            });

            return objectKey;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SNAPSHOT-SAVE-ERROR] Lỗi giải mã Base64 hoặc lưu snapshot: {ex.Message}");
            return string.Empty;
        }
    }
}

