using Microsoft.EntityFrameworkCore;
using SmartOffice.Infrastructure;
using SmartOffice.Modules.Attendance;
using SmartOffice.Modules.Attendance.Domain;
using SmartOffice.Modules.Attendance.Infrastructure;
using SmartOffice.Modules.Biometrics;
using SmartOffice.Modules.Biometrics.Domain;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.Modules.Occupancy;
using SmartOffice.Modules.Occupancy.Domain;
using SmartOffice.Modules.Occupancy.Endpoints;
using SmartOffice.Modules.Occupancy.Infrastructure;
using SmartOffice.Modules.Reporting;
using SmartOffice.Modules.Reporting.Application.Services;
using SmartOffice.Modules.Reporting.Domain;
using SmartOffice.Modules.Reporting.Infrastructure;
using SmartOffice.Modules.Security;
using SmartOffice.Modules.Security.Domain;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.WebApi.Middleware;
using SmartOffice.WebApi.Swagger;

var builder = WebApplication.CreateBuilder(args);

// 1. Đăng ký Controllers, API Explorer (Swagger/OpenAPI) và SignalR Real-time Hub
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSignalR();

// 2. Đăng ký Hạ tầng dùng chung (In-Memory Event Bus, Object Storage S3/R2/MinIO...)
builder.Services.AddSharedInfrastructure(builder.Configuration);

// 3. Đăng ký 5 Module Nghiệp vụ độc lập (Mỗi Module sở hữu DbContext & Schema riêng)
builder.Services
    .AddBiometricsModule(builder.Configuration)
    .AddAttendanceModule(builder.Configuration)
    .AddOccupancyModule(builder.Configuration)
    .AddSecurityModule(builder.Configuration)
    .AddReportingModule(builder.Configuration);

// 4. Cấu hình CORS cho giao diện Web React
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

var app = builder.Build();

// Khởi tạo dữ liệu mẫu (Seed Data) phục vụ kiểm thử Swagger
await SeedInitialDemoDataAsync(app.Services);

// Middleware xử lý ngoại lệ tập trung
app.UseMiddleware<GlobalExceptionMiddleware>();

app.UseCors("AllowFrontend");
app.UseMiddleware<JwtAuthenticationMiddleware>();
app.UseAuthorization();

// 5. Map Swagger UI (/swagger) và OpenAPI JSON (/swagger/v1/swagger.json)
app.MapSmartOfficeSwagger();

app.MapControllers();

// 6. Map SignalR Hub cho Live Seat Map & Cảnh báo hiện diện thời gian thực (W2-4)
app.MapHub<OccupancyHub>("/hubs/occupancy");

// Endpoint kiểm tra trạng thái kiến trúc Modular Monolith và 5 Schema độc lập
app.MapGet("/api/health", () => Results.Ok(new
{
    system = "Smart Office Computer Vision Backend (Modular Monolith)",
    status = "Healthy",
    swaggerUrl = "/swagger",
    openApiSpecUrl = "/swagger/v1/swagger.json",
    modules = new[]
    {
        new { module = "Biometrics", schema = "biometrics", dbContext = "BiometricsDbContext" },
        new { module = "Attendance", schema = "attendance", dbContext = "AttendanceDbContext" },
        new { module = "Occupancy",  schema = "occupancy",  dbContext = "OccupancyDbContext" },
        new { module = "Security",   schema = "security",   dbContext = "SecurityDbContext" },
        new { module = "Reporting",  schema = "reporting",  dbContext = "ReportingDbContext" }
    },
    hubs = new[] { "/hubs/occupancy" },
    timestamp = DateTimeOffset.UtcNow
}));

app.Run();

static async Task SeedInitialDemoDataAsync(IServiceProvider rootProvider)
{
    using var scope = rootProvider.CreateScope();
    var bioDb = scope.ServiceProvider.GetRequiredService<BiometricsDbContext>();
    var attDb = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
    var occDb = scope.ServiceProvider.GetRequiredService<OccupancyDbContext>();
    var secDb = scope.ServiceProvider.GetRequiredService<SecurityDbContext>();
    var repDb = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();

    try
    {
        // Vá schema cộng thêm (idempotent) cho DB đã tạo trước khi bổ sung các cột mới
        if (bioDb.Database.IsRelational())
        {
            await bioDb.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE biometrics.employees ADD COLUMN IF NOT EXISTS telegram_chat_id VARCHAR(32);
                ALTER TABLE security.ot_registrations ADD COLUMN IF NOT EXISTS project_name VARCHAR(150);
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS incident_type VARCHAR(50) NOT NULL DEFAULT 'SECURITY_BREACH';
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS seat_code VARCHAR(50);
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS severity VARCHAR(20) NOT NULL DEFAULT 'MEDIUM';
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS away_duration_seconds INT;
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS returned_at TIMESTAMPTZ;
                ALTER TABLE security.security_incidents ADD COLUMN IF NOT EXISTS action_summary VARCHAR(500);
                ALTER TABLE IF EXISTS occupancy.seats ADD COLUMN IF NOT EXISTS total_away_seconds_today INT NOT NULL DEFAULT 0;
                ALTER TABLE IF EXISTS occupancy.seats ADD COLUMN IF NOT EXISTS away_started_at TIMESTAMPTZ;
                """);
        }

        if (attDb.Database.IsRelational())
        {
            await attDb.Database.ExecuteSqlRawAsync("""
                ALTER TABLE IF EXISTS attendance.leave_requests
                    ADD COLUMN IF NOT EXISTS start_time TIME NOT NULL DEFAULT '08:00:00',
                    ADD COLUMN IF NOT EXISTS end_time TIME NOT NULL DEFAULT '17:30:00',
                    ADD COLUMN IF NOT EXISTS is_paid BOOLEAN NOT NULL DEFAULT TRUE;

                ALTER TABLE IF EXISTS attendance.attendance_logs
                    ADD COLUMN IF NOT EXISTS is_manually_adjusted BOOLEAN NOT NULL DEFAULT FALSE,
                    ADD COLUMN IF NOT EXISTS adjustment_reason VARCHAR(500),
                    ADD COLUMN IF NOT EXISTS adjusted_by_user_id UUID,
                    ADD COLUMN IF NOT EXISTS adjusted_by_name VARCHAR(100),
                    ADD COLUMN IF NOT EXISTS adjusted_at TIMESTAMPTZ;

                CREATE TABLE IF NOT EXISTS attendance.attendance_adjustment_audits (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    attendance_log_id UUID NOT NULL,
                    employee_id UUID NOT NULL,
                    employee_code VARCHAR(20) NOT NULL,
                    employee_full_name VARCHAR(100) NOT NULL,
                    department_id UUID NOT NULL,
                    work_date DATE NOT NULL,
                    action_type VARCHAR(30) NOT NULL,
                    previous_status VARCHAR(20),
                    new_status VARCHAR(20),
                    previous_check_in_time TIMESTAMPTZ,
                    new_check_in_time TIMESTAMPTZ,
                    previous_check_out_time TIMESTAMPTZ,
                    new_check_out_time TIMESTAMPTZ,
                    previous_late_minutes INT NOT NULL DEFAULT 0,
                    new_late_minutes INT NOT NULL DEFAULT 0,
                    previous_early_leave_minutes INT NOT NULL DEFAULT 0,
                    new_early_leave_minutes INT NOT NULL DEFAULT 0,
                    previous_snapshot_key VARCHAR(255),
                    is_status_overridden BOOLEAN NOT NULL DEFAULT FALSE,
                    reason VARCHAR(500) NOT NULL,
                    source_screen VARCHAR(50),
                    adjusted_by_user_id UUID NOT NULL,
                    adjusted_by_username VARCHAR(50) NOT NULL,
                    adjusted_by_name VARCHAR(100) NOT NULL,
                    adjusted_by_role VARCHAR(20) NOT NULL,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE INDEX IF NOT EXISTS idx_attendance_audits_date
                    ON attendance.attendance_adjustment_audits(work_date DESC, created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_attendance_audits_employee
                    ON attendance.attendance_adjustment_audits(employee_id, work_date DESC);

                ALTER TABLE IF EXISTS attendance.shifts
                    ALTER COLUMN lunch_start DROP NOT NULL,
                    ALTER COLUMN lunch_end DROP NOT NULL;

                ALTER TABLE IF EXISTS attendance.shifts
                    ADD COLUMN IF NOT EXISTS early_checkout_window_minutes INT NOT NULL DEFAULT 60;
                """);
        }

        if (repDb.Database.IsRelational())
        {
            await repDb.Database.ExecuteSqlRawAsync("""
                ALTER TABLE IF EXISTS reporting.daily_department_summaries
                    ADD COLUMN IF NOT EXISTS revoked_count INT NOT NULL DEFAULT 0;
                """);
        }

        if (secDb.Database.IsRelational())
        {
            await secDb.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS security.public_holidays (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    holiday_date DATE NOT NULL,
                    name VARCHAR(150) NOT NULL,
                    is_recurring BOOLEAN NOT NULL DEFAULT FALSE,
                    note VARCHAR(255),
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE INDEX IF NOT EXISTS idx_public_holidays_date
                    ON security.public_holidays(holiday_date);
                """);
        }

        if (!await secDb.PublicHolidays.AnyAsync())
        {
            secDb.PublicHolidays.AddRange(
                new PublicHoliday
                {
                    Id = Guid.Parse("55555555-5555-5555-5555-555555550001"),
                    HolidayDate = new DateOnly(2026, 1, 1),
                    Name = "Tết Dương lịch",
                    IsRecurring = true,
                    Note = "Ngày nghỉ lễ quốc gia hàng năm"
                },
                new PublicHoliday
                {
                    Id = Guid.Parse("55555555-5555-5555-5555-555555550002"),
                    HolidayDate = new DateOnly(2026, 4, 30),
                    Name = "Ngày Giải phóng miền Nam",
                    IsRecurring = true,
                    Note = "Ngày nghỉ lễ quốc gia hàng năm"
                },
                new PublicHoliday
                {
                    Id = Guid.Parse("55555555-5555-5555-5555-555555550003"),
                    HolidayDate = new DateOnly(2026, 5, 1),
                    Name = "Ngày Quốc tế Lao động",
                    IsRecurring = true,
                    Note = "Ngày nghỉ lễ quốc gia hàng năm"
                },
                new PublicHoliday
                {
                    Id = Guid.Parse("55555555-5555-5555-5555-555555550004"),
                    HolidayDate = new DateOnly(2026, 9, 2),
                    Name = "Ngày Quốc khánh Việt Nam",
                    IsRecurring = true,
                    Note = "Ngày nghỉ lễ quốc gia hàng năm"
                });
            await secDb.SaveChangesAsync();
        }

        var deptItId = Guid.Parse("11111111-1111-1111-1111-111111111101");
        var deptHrId = Guid.Parse("11111111-1111-1111-1111-111111111102");
        var shiftHcId = Guid.Parse("22222222-2222-2222-2222-222222222201");
        var camGateId = Guid.Parse("33333333-3333-3333-3333-333333333301");
        var camDeskId = Guid.Parse("33333333-3333-3333-3333-333333333302");

        if (!await bioDb.Departments.AnyAsync())
        {
            bioDb.Departments.AddRange(
                new Department
                {
                    Id = deptItId,
                    DepartmentCode = "DEPT_IT",
                    DepartmentName = "Phòng Kỹ thuật Phần mềm & AI",
                    Description = "Phát triển hệ thống và vận hành hạ tầng"
                },
                new Department
                {
                    Id = deptHrId,
                    DepartmentCode = "DEPT_HR",
                    DepartmentName = "Phòng Hành chính Nhân sự",
                    Description = "Quản trị nhân sự và tổng hợp bảng công"
                });
            await bioDb.SaveChangesAsync();
        }

        if (!await attDb.Shifts.AnyAsync())
        {
            attDb.Shifts.Add(new Shift
            {
                Id = shiftHcId,
                ShiftCode = "SHIFT_HC",
                ShiftName = "Ca Hành chính Tiêu chuẩn",
                StartTime = new TimeOnly(8, 0),
                EndTime = new TimeOnly(17, 30),
                GraceMinutes = 15,
                LunchStart = new TimeOnly(12, 0),
                LunchEnd = new TimeOnly(13, 30),
                IsDefault = true
            });
            await attDb.SaveChangesAsync();
        }

        if (!await occDb.Cameras.AnyAsync())
        {
            occDb.Cameras.AddRange(
                new Camera
                {
                    Id = camGateId,
                    CameraCode = "CAM_GATE_01",
                    CameraName = "Camera Cửa Sảnh Chính",
                    CameraType = "GATE",
                    DepartmentId = deptItId,
                    StreamSource = "rtsp://localhost:8554/gate01",
                    IsOnline = true
                },
                new Camera
                {
                    Id = camDeskId,
                    CameraCode = "CAM_DESK_IT",
                    CameraName = "Camera Phòng Kỹ thuật",
                    CameraType = "DESK",
                    DepartmentId = deptItId,
                    StreamSource = "rtsp://localhost:8554/desk_it",
                    IsOnline = true
                });
            await occDb.SaveChangesAsync();
        }

        var existingUsernames = await repDb.Users.Select(u => u.Username).ToListAsync();
        var usersToSeed = new List<AppUser>();

        if (!existingUsernames.Contains("admin_smartoffice"))
        {
            usersToSeed.Add(new AppUser
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111110001"),
                Username = "admin_smartoffice",
                PasswordHash = ReportingService.HashPassword("Admin@123"),
                FullName = "Quản trị viên Hệ thống",
                Role = "ADMIN",
                IsActive = true
            });
        }

        if (!existingUsernames.Contains("hr_demo"))
        {
            usersToSeed.Add(new AppUser
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111110002"),
                Username = "hr_demo",
                PasswordHash = ReportingService.HashPassword("Hr@123"),
                FullName = "Chuyên viên Nhân sự",
                Role = "HR",
                DepartmentId = deptHrId,
                IsActive = true
            });
        }

        if (!existingUsernames.Contains("manager_demo"))
        {
            usersToSeed.Add(new AppUser
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111110003"),
                Username = "manager_demo",
                PasswordHash = ReportingService.HashPassword("Manager@123"),
                FullName = "Trưởng phòng Kỹ thuật",
                Role = "DEPT_LEAD",
                DepartmentId = deptItId,
                IsActive = true
            });
        }

        if (!existingUsernames.Contains("security_demo"))
        {
            usersToSeed.Add(new AppUser
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111110004"),
                Username = "security_demo",
                PasswordHash = ReportingService.HashPassword("Security@123"),
                FullName = "Nhân viên An ninh",
                Role = "SECURITY",
                IsActive = true
            });
        }

        if (usersToSeed.Count > 0)
        {
            repDb.Users.AddRange(usersToSeed);
            await repDb.SaveChangesAsync();
        }
    }
    catch
    {
        // Bỏ qua nếu kết nối PostgreSQL ngoài chưa khởi tạo schema
    }
}
