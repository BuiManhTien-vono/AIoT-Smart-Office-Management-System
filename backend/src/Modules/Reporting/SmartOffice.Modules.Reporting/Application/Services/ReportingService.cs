using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartOffice.Modules.Reporting.Application.DTOs;
using SmartOffice.Modules.Reporting.Domain;
using SmartOffice.Modules.Reporting.Infrastructure;
using SmartOffice.SharedKernel.Common;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Security;

namespace SmartOffice.Modules.Reporting.Application.Services;

/// <summary>
/// Dịch vụ xử lý nghiệp vụ của Module 5 (Reporting &amp; Admin RBAC):
/// - Quản lý tài khoản vận hành và phân quyền 4 vai trò (ADMIN, HR, DEPT_LEAD, SECURITY - US-REP-01).
/// - Bảo mật mật khẩu bằng PBKDF2-SHA256 (100.000 vòng lặp + muối ngẫu nhiên 16 byte) và phát hành JWT Token đăng nhập.
/// - Cô lập dữ liệu theo phòng ban đối với vai trò DEPT_LEAD (chỉ xem được dữ liệu phòng ban của mình).
/// - Tổng hợp báo cáo chuyên cần, hiện diện chỗ ngồi, sự cố an ninh theo ngày / tuần / tháng và kết xuất tệp CSV UTF-8 BOM (US-REP-02, FR-ADM-03).
/// - Triển khai hợp đồng <see cref="IUserLookupContract"/> để các module khác (Attendance Audit, Security Ticket) tra cứu tên cán bộ thao tác.
/// </summary>
public sealed class ReportingService(ReportingDbContext dbContext) : IReportingService, IUserLookupContract
{
    /// <summary>Danh sách 4 vai trò RBAC hợp lệ trong hệ thống (không phân biệt hoa/thường).</summary>
    public static readonly HashSet<string> AllowedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADMIN",
        "HR",
        "DEPT_LEAD",
        "SECURITY"
    };

    /// <summary>Thời gian sống mặc định của JWT Token (tính bằng giây) lấy từ cấu hình dùng chung.</summary>
    private const int TokenExpirySeconds = JwtTokenHelper.DefaultExpirySeconds;

    /// <summary>Khóa bí mật ký chữ ký HMAC cho JWT Token.</summary>
    private const string JwtSigningKey = JwtTokenHelper.DefaultSigningKey;

    /// <summary>
    /// Tạo tài khoản vận hành mới với vai trò RBAC hợp lệ (ADMIN, HR, DEPT_LEAD, SECURITY).
    /// Bắt buộc gán phòng ban nếu là Trưởng bộ phận (DEPT_LEAD) và băm mật khẩu bằng PBKDF2-SHA256 trước khi lưu DB.
    /// </summary>
    public async Task<Result<AppUserResponse>> CreateUserAsync(
        CreateAppUserRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra độ dài tối thiểu của tên đăng nhập (>= 3 ký tự) và mật khẩu (>= 6 ký tự)
        if (string.IsNullOrWhiteSpace(request.Username) || request.Username.Trim().Length < 3)
        {
            return Result.Failure<AppUserResponse>(
                new Error("INVALID_USERNAME", "Tên đăng nhập phải có tối thiểu 3 ký tự."));
        }

        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 6)
        {
            return Result.Failure<AppUserResponse>(
                new Error("INVALID_PASSWORD", "Mật khẩu phải có tối thiểu 6 ký tự."));
        }

        // Bước 2: Chuẩn hóa vai trò (mặc định "HR" nếu không truyền) và kiểm tra thuộc tập AllowedRoles
        var role = string.IsNullOrWhiteSpace(request.Role)
            ? "HR"
            : request.Role.Trim().ToUpperInvariant();

        if (!AllowedRoles.Contains(role))
        {
            return Result.Failure<AppUserResponse>(
                new Error("INVALID_ROLE", $"Vai trò '{role}' không hợp lệ. Chỉ chấp nhận ADMIN, HR, DEPT_LEAD, SECURITY."));
        }

        // Bước 3: Ràng buộc nghiệp vụ phân quyền: tài khoản DEPT_LEAD bắt buộc gắn với 1 phòng ban cụ thể để cô lập dữ liệu
        if (role == "DEPT_LEAD" && !request.DepartmentId.HasValue)
        {
            return Result.Failure<AppUserResponse>(
                new Error("DEPARTMENT_REQUIRED_FOR_LEAD", "Tài khoản Trưởng bộ phận (DEPT_LEAD) bắt buộc phải gắn với một phòng ban (departmentId)."));
        }

        // Bước 4: Chuẩn hóa username về chữ thường và kiểm tra trùng lặp trong DB
        var username = request.Username.Trim().ToLowerInvariant();
        if (await dbContext.Users.AnyAsync(u => u.Username == username, ct))
        {
            return Result.Failure<AppUserResponse>(
                new Error("USERNAME_EXISTS", $"Tên đăng nhập '{username}' đã tồn tại."));
        }

        // Bước 5: Tạo entity AppUser với mật khẩu đã băm (không bao giờ lưu mật khẩu dạng plaintext) và lưu DB
        var user = new AppUser
        {
            Username = username,
            PasswordHash = HashPassword(request.Password),
            FullName = request.FullName.Trim(),
            Role = role,
            DepartmentId = request.DepartmentId,
            IsActive = true
        };

        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync(ct);

        return Result.Success(MapUser(user));
    }

    /// <summary>
    /// Xác thực đăng nhập theo username/password và phát hành JWT Bearer Token chứa thông tin UserId, Role và DepartmentId.
    /// </summary>
    public async Task<Result<LoginResponse>> AuthenticateAsync(
        LoginRequest request,
        CancellationToken ct = default)
    {
        // Bước 1: Kiểm tra đầu vào không rỗng
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Result.Failure<LoginResponse>(
                new Error("INVALID_CREDENTIALS", "Tên đăng nhập hoặc mật khẩu không được để trống."));
        }

        // Bước 2: Tìm tài khoản theo username (chữ thường)
        var username = request.Username.Trim().ToLowerInvariant();
        var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Username == username, ct);

        // Bước 3: Xác minh tài khoản tồn tại, đang hoạt động (IsActive = true) và mật khẩu khớp chuỗi băm PBKDF2.
        // Trả về cùng 1 thông báo lỗi chung để tránh kẻ tấn công dò xem username có tồn tại hay không.
        if (user is null || !user.IsActive || !VerifyPassword(request.Password, user.PasswordHash))
        {
            return Result.Failure<LoginResponse>(
                new Error("INVALID_CREDENTIALS", "Tên đăng nhập hoặc mật khẩu không chính xác."));
        }

        // Bước 4: Sinh JWT Token và trả về kèm thời gian hết hạn + thông tin tài khoản
        var token = GenerateJwtToken(user);
        return Result.Success(new LoginResponse(
            token,
            "Bearer",
            TokenExpirySeconds,
            MapUser(user)));
    }

    /// <summary>
    /// Lấy danh sách toàn bộ tài khoản vận hành (có hỗ trợ lọc tùy chọn theo vai trò RBAC), sắp xếp theo username.
    /// </summary>
    public async Task<IReadOnlyList<AppUserResponse>> GetUsersAsync(
        string? role = null,
        CancellationToken ct = default)
    {
        var query = dbContext.Users.AsQueryable();

        // Lọc theo vai trò nếu client truyền tham số role (chuẩn hóa về chữ hoa)
        if (!string.IsNullOrWhiteSpace(role))
        {
            var normalizedRole = role.Trim().ToUpperInvariant();
            query = query.Where(u => u.Role == normalizedRole);
        }

        var users = await query.OrderBy(u => u.Username).ToListAsync(ct);
        return users.Select(MapUser).ToList();
    }

    /// <summary>
    /// Lấy bảng tổng hợp chuyên cần &amp; an ninh theo từng phòng ban trong một ngày cụ thể (mặc định là ngày UTC hôm nay).
    /// Hỗ trợ truyền <paramref name="departmentId"/> để cô lập dữ liệu cho tài khoản Trưởng phòng (DEPT_LEAD).
    /// </summary>
    public async Task<IReadOnlyList<DailyDepartmentSummaryDto>> GetDailySummariesAsync(
        DateOnly? date = null,
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        // Mặc định lấy ngày hôm nay nếu người dùng không chọn ngày
        var targetDate = date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var query = dbContext.DailyDepartmentSummaries.Where(x => x.SummaryDate == targetDate);

        // Áp dụng bộ lọc cô lập phòng ban nếu có departmentId
        if (departmentId.HasValue)
        {
            query = query.Where(x => x.DepartmentId == departmentId.Value);
        }

        var items = await query.OrderBy(x => x.DepartmentCode).ToListAsync(ct);
        return items.Select(MapSummary).ToList();
    }

    /// <summary>
    /// Tổng hợp báo cáo chuyên cần và an ninh theo tháng (công có mặt, đi muộn, vắng mặt, công bị hủy, rời chỗ lâu, cảnh báo an ninh).
    /// Dữ liệu được cộng dồn từ bảng đọc (Read Model) <c>DailyDepartmentSummaries</c>.
    /// </summary>
    public async Task<MonthlyDepartmentReportDto> GetMonthlyReportAsync(
        int year,
        int month,
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        // Bước 1: Chuẩn hóa tháng trong [1, 12] và xác định ngày đầu/cuối tháng cần tổng hợp
        var clampedMonth = Math.Clamp(month, 1, 12);
        var startDate = new DateOnly(year, clampedMonth, 1);
        var endDate = startDate.AddMonths(1).AddDays(-1);

        // Bước 2: Truy vấn bảng tổng hợp ngày (được cập nhật bất đồng bộ qua Event Bus từ các module khác)
        var query = dbContext.DailyDepartmentSummaries
            .Where(x => x.SummaryDate >= startDate && x.SummaryDate <= endDate);

        // Cô lập dữ liệu theo phòng ban nếu có departmentId (phục vụ phân quyền DEPT_LEAD)
        if (departmentId.HasValue)
        {
            query = query.Where(x => x.DepartmentId == departmentId.Value);
        }

        var items = await query
            .OrderBy(x => x.SummaryDate)
            .ThenBy(x => x.DepartmentCode)
            .ToListAsync(ct);

        var dtos = items.Select(MapSummary).ToList();

        // Bước 3: Cộng dồn các chỉ số công, đi muộn, vắng, công bị hủy, rời chỗ và cảnh báo an ninh (Mức 2 + Mức 3) trong tháng
        return new MonthlyDepartmentReportDto(
            year,
            clampedMonth,
            departmentId,
            TotalDaysRecorded: dtos.Select(x => x.SummaryDate).Distinct().Count(),
            TotalPresentManDays: dtos.Sum(x => x.PresentCount),
            TotalLateEvents: dtos.Sum(x => x.LateCount),
            TotalAbsentManDays: dtos.Sum(x => x.AbsentCount),
            TotalProlongedAwayEvents: dtos.Sum(x => x.ProlongedAwayEvents),
            TotalSecurityAlerts: dtos.Sum(x => x.SecurityAlertsCount),
            DailyBreakdown: dtos,
            TotalRevokedManDays: dtos.Sum(x => x.RevokedCount));
    }

    /// <summary>
    /// Tổng hợp báo cáo chuyên cần &amp; an ninh theo tuần chuẩn ISO (từ Thứ Hai đến Chủ Nhật của tuần chứa <paramref name="date"/>).
    /// </summary>
    public async Task<WeeklyDepartmentReportDto> GetWeeklyReportAsync(
        DateOnly? date = null,
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        // Bước 1: Tính ngày đầu tuần (Thứ 2) và cuối tuần (Chủ Nhật) chứa ngày targetDate
        var targetDate = date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var dayOfWeek = (int)targetDate.DayOfWeek;
        // Trong C#, Sunday = 0, Monday = 1..Saturday = 6 -> quy đổi số ngày cần lùi về Thứ 2 gần nhất
        var daysFromMonday = dayOfWeek == 0 ? 6 : dayOfWeek - 1;
        var startDate = targetDate.AddDays(-daysFromMonday);
        var endDate = startDate.AddDays(6);

        // Bước 2: Lấy số thứ tự tuần và năm theo chuẩn ISO 8601 (ISOWeek) để hiển thị trên tiêu đề báo cáo
        var weekNumber = System.Globalization.ISOWeek.GetWeekOfYear(startDate.ToDateTime(TimeOnly.MinValue));
        var weekYear = System.Globalization.ISOWeek.GetYear(startDate.ToDateTime(TimeOnly.MinValue));

        // Bước 3: Truy vấn các bản ghi tổng hợp trong khoảng [startDate, endDate] (có lọc phòng ban nếu cần)
        var query = dbContext.DailyDepartmentSummaries
            .Where(x => x.SummaryDate >= startDate && x.SummaryDate <= endDate);

        if (departmentId.HasValue)
        {
            query = query.Where(x => x.DepartmentId == departmentId.Value);
        }

        var items = await query
            .OrderBy(x => x.SummaryDate)
            .ThenBy(x => x.DepartmentCode)
            .ToListAsync(ct);

        var dtos = items.Select(MapSummary).ToList();

        // Bước 4: Cộng dồn số liệu tuần và trả về kèm chi tiết từng ngày (DailyBreakdown)
        return new WeeklyDepartmentReportDto(
            StartDate: startDate,
            EndDate: endDate,
            WeekNumber: weekNumber,
            Year: weekYear,
            DepartmentId: departmentId,
            TotalDaysRecorded: dtos.Select(x => x.SummaryDate).Distinct().Count(),
            TotalPresentManDays: dtos.Sum(x => x.PresentCount),
            TotalLateEvents: dtos.Sum(x => x.LateCount),
            TotalAbsentManDays: dtos.Sum(x => x.AbsentCount),
            TotalProlongedAwayEvents: dtos.Sum(x => x.ProlongedAwayEvents),
            TotalSecurityAlerts: dtos.Sum(x => x.SecurityAlertsCount),
            DailyBreakdown: dtos,
            TotalRevokedManDays: dtos.Sum(x => x.RevokedCount));
    }

    /// <summary>
    /// Kết xuất báo cáo tháng ra mảng byte tệp CSV có gắn đầu tệp UTF-8 BOM (EF BB BF)
    /// để Microsoft Excel tự động nhận diện bảng mã tiếng Việt mà không bị lỗi font chữ.
    /// </summary>
    public async Task<byte[]> ExportMonthlyReportCsvAsync(
        int year,
        int month,
        Guid? departmentId = null,
        CancellationToken ct = default)
    {
        // Bước 1: Tái sử dụng dữ liệu báo cáo tháng từ GetMonthlyReportAsync
        var report = await GetMonthlyReportAsync(year, month, departmentId, ct);

        // Bước 2: Xây dựng nội dung CSV gồm dòng tiêu đề cột và từng dòng chi tiết ngày/phòng ban
        var sb = new StringBuilder();
        sb.AppendLine("SummaryDate,DepartmentCode,TotalEmployees,PresentCount,LateCount,AbsentCount,RevokedCount,ProlongedAwayEvents,SecurityAlertsCount,AttendanceRatePercent");

        foreach (var row in report.DailyBreakdown)
        {
            sb.AppendLine(
                $"{row.SummaryDate:yyyy-MM-dd},{row.DepartmentCode},{row.TotalEmployees},{row.PresentCount},{row.LateCount},{row.AbsentCount},{row.RevokedCount},{row.ProlongedAwayEvents},{row.SecurityAlertsCount},{row.AttendanceRatePercent:F1}");
        }

        // Bước 3: Ghép UTF-8 BOM (preamble) vào đầu mảng byte nội dung để Excel mở đúng định dạng UTF-8
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    /// <summary>
    /// Băm mật khẩu an toàn bằng thuật toán PBKDF2-SHA256 (100.000 vòng lặp, salt ngẫu nhiên 16 byte, đầu ra 32 byte).
    /// Định dạng chuỗi lưu trữ: <c>$PBKDF2-SHA256$100000$&lt;saltBase64&gt;$&lt;hashBase64&gt;</c>.
    /// </summary>
    public static string HashPassword(string password)
    {
        // Sinh muối (salt) ngẫu nhiên mật mã học 16 byte (128-bit) cho mỗi tài khoản để chống tấn công Rainbow Table
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations: 100_000,
            HashAlgorithmName.SHA256,
            outputLength: 32);

        return $"$PBKDF2-SHA256$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Xác thực mật khẩu người dùng nhập vào có khớp với chuỗi băm PBKDF2-SHA256 lưu trong DB hay không.
    /// Sử dụng <see cref="CryptographicOperations.FixedTimeEquals"/> để chống tấn công đo thời gian (Timing Attack).
    /// </summary>
    public static bool VerifyPassword(string password, string storedHash)
    {
        // Bước 1: Tách chuỗi lưu trữ theo ký tự '$' -> phải đúng 4 phần: [Thuật toán, Số vòng lặp, Salt, Hash]
        var parts = storedHash.Split('$', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || parts[0] != "PBKDF2-SHA256")
        {
            return false;
        }

        if (!int.TryParse(parts[1], out int iterations))
        {
            return false;
        }

        // Bước 2: Giải mã salt & hash gốc từ Base64 và băm lại mật khẩu người dùng nhập với đúng cùng salt & iterations
        byte[] salt = Convert.FromBase64String(parts[2]);
        byte[] expectedHash = Convert.FromBase64String(parts[3]);
        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        // Bước 3: So sánh hai mảng byte trong thời gian hằng số để chống Timing Attack
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: sinh chuỗi JWT Token mang các claim định danh (UserId, Username, FullName, Role, DepartmentId).
    /// </summary>
    private static string GenerateJwtToken(AppUser user)
    {
        return JwtTokenHelper.GenerateToken(
            user.Id,
            user.Username,
            user.FullName,
            user.Role,
            user.DepartmentId,
            JwtSigningKey,
            TokenExpirySeconds);
    }

    /// <summary>
    /// Thực thi hợp đồng <see cref="IUserLookupContract"/>: tra cứu họ tên hiển thị của tài khoản hệ thống theo UserId
    /// (được Attendance &amp; Security gọi khi hiển thị tên người duyệt/chỉnh sửa).
    /// </summary>
    public async Task<string?> GetUserFullNameAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await dbContext.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="AppUser"/> sang DTO <see cref="AppUserResponse"/> (loại bỏ trường PasswordHash nhạy cảm).
    /// </summary>
    private static AppUserResponse MapUser(AppUser user)
    {
        return new AppUserResponse(
            user.Id,
            user.Username,
            user.FullName,
            user.Role,
            user.DepartmentId,
            user.IsActive,
            user.CreatedAt);
    }

    /// <summary>
    /// Hàm hỗ trợ nội bộ: ánh xạ entity <see cref="DailyDepartmentSummary"/> sang DTO và tính tỷ lệ chuyên cần (%) làm tròn 1 chữ số thập phân.
    /// </summary>
    private static DailyDepartmentSummaryDto MapSummary(DailyDepartmentSummary s)
    {
        // Tính tỷ lệ chuyên cần = (Số có mặt / Tổng nhân sự phòng ban) * 100%; tránh chia cho 0 khi phòng ban chưa có nhân viên
        double rate = s.TotalEmployees > 0
            ? Math.Round((double)s.PresentCount * 100.0 / s.TotalEmployees, 1)
            : 0.0;

        return new DailyDepartmentSummaryDto(
            s.Id,
            s.SummaryDate,
            s.DepartmentId,
            s.DepartmentCode,
            s.TotalEmployees,
            s.PresentCount,
            s.LateCount,
            s.AbsentCount,
            s.ProlongedAwayEvents,
            s.SecurityAlertsCount,
            rate,
            s.UpdatedAt ?? DateTimeOffset.UtcNow,
            s.RevokedCount);
    }
}

