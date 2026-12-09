using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartOffice.Infrastructure;
using SmartOffice.Modules.Attendance.Application.DTOs;
using SmartOffice.Modules.Attendance.Application.Services;
using SmartOffice.Modules.Attendance.Infrastructure;
using SmartOffice.Modules.Biometrics.Application.DTOs;
using SmartOffice.Modules.Biometrics.Application.Services;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.Modules.Occupancy.Application.DTOs;
using SmartOffice.Modules.Occupancy.Application.Services;
using SmartOffice.Modules.Occupancy.Domain;
using SmartOffice.Modules.Occupancy.Infrastructure;
using SmartOffice.Modules.Reporting.Infrastructure;
using SmartOffice.Modules.Security.Application.Handlers;
using SmartOffice.Modules.Security.Application.Services;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;

namespace SmartOffice.UnitTests;

public class AbsenceReturnAndShiftCheckoutTests
{
    private static ServiceProvider BuildFullProvider(string dbName)
    {
        var services = new ServiceCollection();
        services.AddSharedInfrastructure();

        services.AddDbContext<BiometricsDbContext>(o => o.UseInMemoryDatabase($"{dbName}_bio"));
        services.AddDbContext<AttendanceDbContext>(o => o.UseInMemoryDatabase($"{dbName}_att"));
        services.AddDbContext<OccupancyDbContext>(o => o.UseInMemoryDatabase($"{dbName}_occ"));
        services.AddDbContext<SecurityDbContext>(o => o.UseInMemoryDatabase($"{dbName}_sec"));
        services.AddDbContext<ReportingDbContext>(o => o.UseInMemoryDatabase($"{dbName}_rep"));

        services.AddScoped<IBiometricsService, BiometricsService>();
        services.AddScoped<IEmployeeLookupContract, BiometricsEmployeeLookupService>();
        services.AddScoped<IOtService, OtService>();
        services.AddScoped<IOvertimeLookupContract, OtService>();
        services.AddScoped<IAttendanceService, AttendanceService>();
        services.AddScoped<IWorkScheduleLookupContract, AttendanceService>();
        services.AddScoped<ILeaveLookupContract, AttendanceService>();
        services.AddScoped<ISecurityIncidentService, SecurityIncidentService>();
        services.AddScoped<IHolidayLookupContract, SecurityIncidentService>();
        services.AddScoped<INightGuardLookupContract, SecurityIncidentService>();
        services.AddScoped<IOccupancyService, OccupancyService>();

        services.AddScoped<IIntegrationEventHandler<SecurityIncidentDetectedIntegrationEvent>, SecurityIncidentDetectedIntegrationEventHandler>();
        services.AddScoped<IIntegrationEventHandler<SeatAbsenceReturnedIntegrationEvent>, SeatAbsenceReturnedIntegrationEventHandler>();

        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<PolygonPointDto> SamplePolygon =>
    [
        new(0.1, 0.1),
        new(0.4, 0.1),
        new(0.4, 0.4),
        new(0.1, 0.4)
    ];

    // =========================================================================
    // PHẦN 1: TỔNG THỜI GIAN RỜI CHỖ & CẬP NHẬT THẺ SỰ CỐ KHI QUAY LẠI
    // =========================================================================

    [Fact]
    public async Task Seat_ProlongedAbsence_Then_Return_Should_Accumulate_TotalAway_And_Update_IncidentCard()
    {
        using var provider = BuildFullProvider(nameof(Seat_ProlongedAbsence_Then_Return_Should_Accumulate_TotalAway_And_Update_IncidentCard));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();
        var occ = scope.ServiceProvider.GetRequiredService<IOccupancyService>();
        var sec = scope.ServiceProvider.GetRequiredService<ISecurityIncidentService>();
        var secDb = scope.ServiceProvider.GetRequiredService<SecurityDbContext>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("DEPT_OCC", "Phòng Occupancy", null))).Value;
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest(
            "CA_HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, new TimeOnly(12, 0), new TimeOnly(13, 30), true, 60))).Value;
        var emp = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_OCC_01", "Nguyễn Văn An", "an@test.com", null, dept.Id, shift.Id, null))).Value;

        // Check-in sáng 08:00 giờ VN (01:00 UTC)
        var tCheckIn = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.FromHours(7));
        Assert.True((await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(emp.Id, null, 0.95f, null, tCheckIn))).IsSuccess);

        var cam = (await occ.CreateCameraAsync(new CreateCameraRequest("CAM_RET_01", "Cam Phòng 1", "rtsp://test/1", "DESK", dept.Id))).Value;
        var seat = (await occ.CreateSeatAsync(new CreateSeatRequest("DESK_01", "Bàn 01", cam.Id, dept.Id, emp.Id, SamplePolygon))).Value;

        // 09:00:00 — Nhân viên ngồi vào bàn (PRESENT)
        var t0 = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.FromHours(7));
        var s0 = (await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(
            cam.CameraCode, t0, 1, [new SeatObservationInput(seat.SeatCode, true, 0, 0, emp.Id)], 15))).Value;
        Assert.Equal(SeatStateMachine.StatePresent, s0.Results[0].NewState);

        // 09:00:05 — Tạm rời chỗ 5s (TEMP_AWAY -> chưa tạo sự cố)
        var t1 = t0.AddSeconds(5);
        var s1 = (await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(
            cam.CameraCode, t1, 2, [new SeatObservationInput(seat.SeatCode, false, 20, 5, null)], 15))).Value;
        Assert.Equal(SeatStateMachine.StateTempAway, s1.Results[0].NewState);
        Assert.Empty(await secDb.SecurityIncidents.Where(x => x.IncidentType == "PROLONGED_ABSENCE").ToListAsync());

        // 09:00:20 — Rời chỗ 20s (>= 15s) -> PROLONGED_AWAY & tạo đúng 1 sự cố PROLONGED_ABSENCE
        var t2 = t0.AddSeconds(20);
        var s2 = (await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(
            cam.CameraCode, t2, 3, [new SeatObservationInput(seat.SeatCode, false, 60, 20, null)], 15))).Value;
        Assert.Equal(SeatStateMachine.StateProlongedAway, s2.Results[0].NewState);
        Assert.True(s2.Results[0].ProlongedAbsenceAlertTriggered);

        var incidentsBeforeReturn = await sec.GetIncidentsAsync(incidentType: "PROLONGED_ABSENCE");
        Assert.Single(incidentsBeforeReturn);
        Assert.Null(incidentsBeforeReturn[0].ReturnedAt);

        // 09:02:00 — Nhân viên quay lại bàn sau đúng 120 giây rời chỗ (từ 09:00:00 -> 09:02:00)
        var t3 = t0.AddSeconds(120);
        var s3 = (await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(
            cam.CameraCode, t3, 4, [new SeatObservationInput(seat.SeatCode, true, 0, 0, emp.Id)], 15))).Value;
        Assert.Equal(SeatStateMachine.StatePresent, s3.Results[0].NewState);
        Assert.True(s3.Results[0].ReturnedFromAbsence);
        Assert.Equal(120, s3.Results[0].ReturnedAwayDurationSeconds);
        Assert.Equal(120, s3.Results[0].TotalAwaySecondsToday);

        // Kiểm tra thẻ sự cố PROLONGED_ABSENCE đã được cập nhật thời gian rời chỗ & giờ quay lại (không tạo trùng thẻ thứ 2)
        var incidentsAfterReturn = await sec.GetIncidentsAsync(incidentType: "PROLONGED_ABSENCE");
        Assert.Single(incidentsAfterReturn);
        var updatedCard = incidentsAfterReturn[0];
        Assert.Equal(120, updatedCard.AwayDurationSeconds);
        Assert.Equal(t3, updatedCard.ReturnedAt);
        Assert.Contains("2 phút 0 giây", updatedCard.ActionSummary);
        Assert.Contains("Nguyễn Văn An", updatedCard.ActionSummary);
    }

    [Fact]
    public async Task Seat_ShortTempAway_Then_Return_Should_Accumulate_TotalAway_Without_Creating_Incident()
    {
        using var provider = BuildFullProvider(nameof(Seat_ShortTempAway_Then_Return_Should_Accumulate_TotalAway_Without_Creating_Incident));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();
        var occ = scope.ServiceProvider.GetRequiredService<IOccupancyService>();
        var secDb = scope.ServiceProvider.GetRequiredService<SecurityDbContext>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("DEPT_SHORT", "Phòng Short", null))).Value;
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest(
            "CA_HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, new TimeOnly(12, 0), new TimeOnly(13, 30), true, 60))).Value;
        var emp = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_SHORT", "Trần Bình", "binh@test.com", null, dept.Id, shift.Id, null))).Value;

        var tCheckIn = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.FromHours(7));
        await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(emp.Id, null, 0.95f, null, tCheckIn));

        var cam = (await occ.CreateCameraAsync(new CreateCameraRequest("CAM_SHORT", "Cam Short", "rtsp://test/2", "DESK", dept.Id))).Value;
        var seat = (await occ.CreateSeatAsync(new CreateSeatRequest("DESK_SHORT", "Bàn Short", cam.Id, dept.Id, emp.Id, SamplePolygon))).Value;

        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(7));
        await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(cam.CameraCode, t0, 1, [new SeatObservationInput(seat.SeatCode, true, 0, 0, emp.Id)], 60));

        // Rời chỗ 10s (< ngưỡng 60s) -> TEMP_AWAY
        var t1 = t0.AddSeconds(10);
        await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(cam.CameraCode, t1, 2, [new SeatObservationInput(seat.SeatCode, false, 30, 10, null)], 60));

        // Quay lại ở giây thứ 25 (vẫn < 60s)
        var t2 = t0.AddSeconds(25);
        var res = (await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest(cam.CameraCode, t2, 3, [new SeatObservationInput(seat.SeatCode, true, 0, 0, emp.Id)], 60))).Value;

        Assert.Equal(SeatStateMachine.StatePresent, res.Results[0].NewState);
        Assert.True(res.Results[0].ReturnedFromAbsence);
        Assert.Equal(25, res.Results[0].TotalAwaySecondsToday);

        // Chưa vượt ngưỡng quy định -> KHÔNG tạo sự cố báo cáo
        Assert.Empty(await secDb.SecurityIncidents.ToListAsync());
    }

    // =========================================================================
    // PHẦN 2: LOGIC CHẤM CÔNG VÀO / RA THEO CẤU HÌNH CA LÀM VIỆC
    // =========================================================================

    [Fact]
    public async Task Attendance_SecondScan_Before_CheckoutWindow_Should_Not_Mark_CheckOut()
    {
        using var provider = BuildFullProvider(nameof(Attendance_SecondScan_Before_CheckoutWindow_Should_Not_Mark_CheckOut));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("DEPT_ATT", "Phòng IT", null))).Value;
        // Ca 08:00 - 17:30, ân hạn 15p, mở check-out trước 60p (từ 16:30)
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest(
            "CA_HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, new TimeOnly(12, 0), new TimeOnly(13, 30), true, 60))).Value;
        Assert.Equal(60, shift.EarlyCheckoutWindowMinutes);

        var emp = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_ATT_01", "Lê Minh", "minh@test.com", null, dept.Id, shift.Id, null))).Value;

        // 1. Lần 1 lúc 08:05 -> Vào ca đúng giờ (CHECK_IN)
        var r1 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 8, 5, 0, TimeSpan.FromHours(7))))).Value;
        Assert.False(r1.IsDebounced);
        Assert.Equal("ON_TIME", r1.Status);
        Assert.Equal("CHECK_IN", r1.ScanAction);
        Assert.NotNull(r1.CheckInTime);
        Assert.Null(r1.CheckOutTime);

        // 2. Quét lại ngay sau 2 phút (08:07) -> Báo đã chấm công rồi (debounce 5p)
        var r2 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 8, 7, 0, TimeSpan.FromHours(7))))).Value;
        Assert.True(r2.IsDebounced);
        Assert.Equal("ALREADY_CHECKED_IN", r2.ScanAction);
        Assert.Null(r2.CheckOutTime);

        // 3. Quét lại sau 20 phút (08:25) & giữa ca (14:00) -> Vẫn TRƯỚC 16:30 -> KHÔNG được tính ra về!
        var r3 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 8, 25, 0, TimeSpan.FromHours(7))))).Value;
        Assert.True(r3.IsDebounced);
        Assert.Equal("ALREADY_CHECKED_IN", r3.ScanAction);
        Assert.Equal("ON_TIME", r3.Status);
        Assert.Null(r3.CheckOutTime);
        Assert.Contains("16:30", r3.Message);

        var r4 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 14, 0, 0, TimeSpan.FromHours(7))))).Value;
        Assert.True(r4.IsDebounced);
        Assert.Equal("ALREADY_CHECKED_IN", r4.ScanAction);
        Assert.Null(r4.CheckOutTime);

        // 4. Quét lúc 16:45 (trong cửa sổ mở check-out 16:30..17:29) -> Bắt đầu tính ra về sớm 45 phút!
        var r5 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 16, 45, 0, TimeSpan.FromHours(7))))).Value;
        Assert.False(r5.IsDebounced);
        Assert.Equal("EARLY_LEAVE", r5.Status);
        Assert.Equal(45, r5.EarlyLeaveMinutes);
        Assert.Equal("CHECK_OUT_EARLY", r5.ScanAction);
        Assert.NotNull(r5.CheckOutTime);

        // 5. Quét lại lúc 17:35 (sau giờ tan ca) -> Cập nhật ra ca đúng giờ, xóa lỗi về sớm!
        var r6 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.96f, null, new DateTimeOffset(2026, 12, 9, 17, 35, 0, TimeSpan.FromHours(7))))).Value;
        Assert.False(r6.IsDebounced);
        Assert.Equal("ON_TIME", r6.Status);
        Assert.Equal(0, r6.EarlyLeaveMinutes);
        Assert.Equal("CHECK_OUT_ON_TIME", r6.ScanAction);
    }

    [Fact]
    public async Task Attendance_LateCheckIn_Inside_CheckoutWindow_Then_ImmediateRescan_Still_Debounced()
    {
        using var provider = BuildFullProvider(nameof(Attendance_LateCheckIn_Inside_CheckoutWindow_Then_ImmediateRescan_Still_Debounced));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("DEPT_LATE", "Phòng Late", null))).Value;
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest(
            "CA_HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, new TimeOnly(12, 0), new TimeOnly(13, 30), true, 60))).Value;
        var emp = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_LATE_01", "Phạm Hùng", "hung@test.com", null, dept.Id, shift.Id, null))).Value;

        // Đến rất muộn lúc 16:40 (nằm trong cửa sổ check-out 16:30..17:30)
        var r1 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 16, 40, 0, TimeSpan.FromHours(7))))).Value;
        Assert.Equal("CHECK_IN", r1.ScanAction);
        Assert.Equal("LATE", r1.Status);
        Assert.Null(r1.CheckOutTime);

        // Quét lại sau 2 phút (16:42) -> Phải báo đã chấm công, KHÔNG tính check-out ngay!
        var r2 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 16, 42, 0, TimeSpan.FromHours(7))))).Value;
        Assert.True(r2.IsDebounced);
        Assert.Equal("ALREADY_CHECKED_IN", r2.ScanAction);
        Assert.Null(r2.CheckOutTime);
    }

    [Fact]
    public async Task Attendance_HalfDayAfternoonLeave_Should_Adjust_CheckoutWindow_To_MorningEnd()
    {
        using var provider = BuildFullProvider(nameof(Attendance_HalfDayAfternoonLeave_Should_Adjust_CheckoutWindow_To_MorningEnd));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("DEPT_HALF", "Phòng Half", null))).Value;
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest(
            "CA_HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, new TimeOnly(12, 0), new TimeOnly(13, 30), true, 60))).Value;
        var emp = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_HALF", "Hoàng Mai", "mai@test.com", null, dept.Id, shift.Id, null))).Value;

        // Tạo đơn nghỉ buổi chiều 12:00 - 17:30 -> effectiveEndTime co về 12:00, cửa sổ check-out mở từ 11:00
        var workDate = new DateOnly(2026, 12, 9);
        var leaveRes = await att.CreateLeaveRequestAsync(new CreateLeaveRequestDto(
            emp.Id, workDate, workDate, "ANNUAL_LEAVE", "Nghỉ buổi chiều", new TimeOnly(12, 0), new TimeOnly(17, 30)));
        Assert.True(leaveRes.IsSuccess);

        // 08:00 Check-in
        var r1 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.FromHours(7))))).Value;
        Assert.Equal("CHECK_IN", r1.ScanAction);

        // 10:00 quét lại -> chưa tới 11:00 -> báo đã chấm công
        var r2 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(7))))).Value;
        Assert.True(r2.IsDebounced);
        Assert.Equal("ALREADY_CHECKED_IN", r2.ScanAction);
        Assert.Null(r2.CheckOutTime);

        // 11:30 quét lại -> nằm trong cửa sổ 11:00..12:00 -> về sớm 30 phút
        var r3 = (await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 11, 30, 0, TimeSpan.FromHours(7))))).Value;
        Assert.False(r3.IsDebounced);
        Assert.Equal("EARLY_LEAVE", r3.Status);
        Assert.Equal(30, r3.EarlyLeaveMinutes);
        Assert.Equal("CHECK_OUT_EARLY", r3.ScanAction);

        // 11:59:59 quét vẫn sớm; giả sử đơn nghỉ từ 13:30 thì 13:30 mới bị chặn, còn 12:00 là bắt đầu nghỉ phép nên 12:05 sẽ bị chặn bởi EMPLOYEE_ON_LEAVE
        var r4 = await att.ProcessCheckInOutAsync(new CheckAttendanceRequest(
            emp.Id, null, 0.95f, null, new DateTimeOffset(2026, 12, 9, 12, 5, 0, TimeSpan.FromHours(7))));
        Assert.True(r4.IsFailure);
        Assert.Equal("EMPLOYEE_ON_LEAVE", r4.Error.Code);
    }
}
