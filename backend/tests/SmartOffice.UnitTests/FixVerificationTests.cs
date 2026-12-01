using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartOffice.Infrastructure;
using SmartOffice.Infrastructure.Storage;
using SmartOffice.Modules.Attendance.Application.DTOs;
using SmartOffice.Modules.Attendance.Application.Services;
using SmartOffice.Modules.Attendance.Infrastructure;
using SmartOffice.Modules.Biometrics.Application.DTOs;
using SmartOffice.Modules.Biometrics.Application.Services;
using SmartOffice.Modules.Biometrics.Infrastructure;
using SmartOffice.Modules.Occupancy.Application.DTOs;
using SmartOffice.Modules.Occupancy.Application.Handlers;
using SmartOffice.Modules.Occupancy.Application.Services;
using SmartOffice.Modules.Occupancy.Domain;
using SmartOffice.Modules.Occupancy.Infrastructure;
using SmartOffice.Modules.Reporting.Application.DTOs;
using SmartOffice.Modules.Reporting.Application.Handlers;
using SmartOffice.Modules.Reporting.Application.Services;
using SmartOffice.Modules.Reporting.Infrastructure;
using SmartOffice.Modules.Security.Application.DTOs;
using SmartOffice.Modules.Security.Application.Handlers;
using SmartOffice.Modules.Security.Application.Services;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;
using SmartOffice.SharedKernel.Storage;

namespace SmartOffice.UnitTests;

public class FixVerificationTests
{
    private static ServiceProvider BuildProvider(string dbName)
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
        services.AddScoped<IAttendanceService, AttendanceService>();
        services.AddScoped<ILeaveLookupContract, AttendanceService>();
        services.AddScoped<IWorkScheduleLookupContract, AttendanceService>();
        services.AddScoped<IOccupancyService, OccupancyService>();
        services.AddScoped<IOtService, OtService>();
        services.AddScoped<IOvertimeLookupContract, OtService>();
        services.AddScoped<ISecurityIncidentService, SecurityIncidentService>();
        services.AddScoped<IHolidayLookupContract, SecurityIncidentService>();
        services.AddScoped<INightGuardLookupContract, SecurityIncidentService>();
        services.AddScoped<IReportingService, ReportingService>();
        services.AddScoped<IUserLookupContract, ReportingService>();

        services.AddScoped<IIntegrationEventHandler<EmployeeRegisteredIntegrationEvent>, EmployeeRegisteredEventHandler>();
        services.AddScoped<IIntegrationEventHandler<AttendanceCheckedIntegrationEvent>, AttendanceCheckedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<AttendanceAbsentMarkedIntegrationEvent>, AttendanceAbsentMarkedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<LeaveRequestCreatedIntegrationEvent>, LeaveRequestCreatedRealtimeHandler>();
        services.AddScoped<IIntegrationEventHandler<ProlongedAbsenceDetectedIntegrationEvent>, ProlongedAbsenceDetectedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<UnauthorizedSeatAccessDetectedIntegrationEvent>, UnauthorizedSeatAccessEventHandler>();
        services.AddScoped<IIntegrationEventHandler<SecurityIncidentDetectedIntegrationEvent>, SecurityIncidentDetectedIntegrationEventHandler>();
        services.AddScoped<IIntegrationEventHandler<SecurityIncidentDetectedIntegrationEvent>, SecurityIncidentDetectedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<SeatStateChangedIntegrationEvent>, SeatStateChangedRealtimeHandler>();
        services.AddScoped<IIntegrationEventHandler<WrongSeatDetectedIntegrationEvent>, WrongSeatRealtimeHandler>();

        return services.BuildServiceProvider();
    }

    [Fact]
    public void SeatStateMachine_UtcToVietnam_And_HasLunchBreak_False_Should_Behave_Correctly()
    {
        var empId = Guid.NewGuid();
        // 05:30 UTC == 12:30 UTC+7 (VN Lunch window 12:00-13:30)
        var lunchUtc = new DateTimeOffset(2026, 11, 10, 5, 30, 0, TimeSpan.Zero);

        var mutedOutcome = SeatStateMachine.Evaluate(new SeatStateMachine.StateEvaluationContext(
            CurrentState: SeatStateMachine.StateTempAway,
            StateUpdatedAtUtc: lunchUtc.AddSeconds(-20),
            CurrentActiveSecondsToday: 100,
            AssignedEmployeeId: empId,
            IsOccupied: false,
            UnoccupiedContinuousFrames: 100,
            UnoccupiedContinuousSeconds: 20,
            DetectedEmployeeId: null,
            CapturedAtUtc: lunchUtc,
            ProlongedAbsenceThresholdSeconds: 15,
            LunchStart: new TimeOnly(12, 0),
            LunchEnd: new TimeOnly(13, 30),
            HasLunchBreak: true));

        Assert.True(mutedOutcome.IsLunchMuted);
        Assert.Equal(SeatStateMachine.StateTempAway, mutedOutcome.NewState);
        Assert.False(mutedOutcome.ProlongedAbsenceAlertTriggered);

        // Shift explicitly has no lunch break -> HasLunchBreak == false
        var noBreakOutcome = SeatStateMachine.Evaluate(new SeatStateMachine.StateEvaluationContext(
            CurrentState: SeatStateMachine.StateTempAway,
            StateUpdatedAtUtc: lunchUtc.AddSeconds(-20),
            CurrentActiveSecondsToday: 100,
            AssignedEmployeeId: empId,
            IsOccupied: false,
            UnoccupiedContinuousFrames: 100,
            UnoccupiedContinuousSeconds: 20,
            DetectedEmployeeId: null,
            CapturedAtUtc: lunchUtc,
            ProlongedAbsenceThresholdSeconds: 15,
            LunchStart: null,
            LunchEnd: null,
            HasLunchBreak: false));

        Assert.False(noBreakOutcome.IsLunchMuted);
        Assert.Equal(SeatStateMachine.StateProlongedAway, noBreakOutcome.NewState);
        Assert.True(noBreakOutcome.ProlongedAbsenceAlertTriggered);
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("AccessDenied")
            });
        }
    }

    [Fact]
    public async Task S3ObjectStorage_WhenRemotePutFails_Should_Throw_ObjectStorageUploadException()
    {
        var opts = new ObjectStorageOptions
        {
            Provider = "CloudflareR2",
            UseRemoteS3Put = true,
            Endpoint = "https://r2.example.invalid",
            BucketName = "test-bucket",
            AccessKey = "test-access",
            SecretKey = "test-secret"
        };
        using var http = new HttpClient(new FailingHttpHandler());
        var storage = new S3ObjectStorageService(opts, http);
        await using var ms = new MemoryStream(new byte[] { 1, 2, 3, 4 });

        var ex = await Assert.ThrowsAsync<ObjectStorageUploadException>(() =>
            storage.UploadFileAsync("biometrics/test/avatar.jpg", ms, "image/jpeg"));
        Assert.Equal(403, ex.RemoteStatusCode);
    }

    [Fact]
    public async Task Occupancy_SeatSearch_And_Biometrics_Samples_Should_Work()
    {
        using var provider = BuildProvider(nameof(Occupancy_SeatSearch_And_Biometrics_Samples_Should_Work));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var occ = scope.ServiceProvider.GetRequiredService<IOccupancyService>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("IT", "Phòng IT", null))).Value;
        var emp1 = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV010", "Nguyễn Minh Hoàng", null, null, dept.Id, null, null))).Value;
        var emp2 = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV020", "Trần Thu Hà", null, null, dept.Id, null, null))).Value;

        var cam = (await occ.CreateCameraAsync(new CreateCameraRequest("CAM_SEARCH", "Camera Search", "rtsp://local/1", "DESK", dept.Id))).Value;
        var poly = new List<PolygonPointDto> { new(0.1, 0.1), new(0.4, 0.1), new(0.4, 0.4), new(0.1, 0.4) };
        await occ.CreateSeatAsync(new CreateSeatRequest("IT-A01", "Bàn Hoàng", cam.Id, dept.Id, emp1.Id, poly));
        await occ.CreateSeatAsync(new CreateSeatRequest("IT-B02", "Bàn Hà", cam.Id, dept.Id, emp2.Id, poly));

        var byEmpCode = await occ.GetSeatsAsync(search: "NV010");
        Assert.Single(byEmpCode);
        Assert.Equal("IT-A01", byEmpCode[0].SeatCode);

        var byName = await occ.GetSeatsAsync(search: "Thu Hà");
        Assert.Single(byName);
        Assert.Equal("IT-B02", byName[0].SeatCode);

        var vec = new float[512];
        vec[0] = 1.0f;
        await bio.RegisterBiometricSampleAsync(emp1.Id, new RegisterBiometricVectorRequest(vec, "biometrics/nv010/samples/frontal.jpg", 130f, "FRONTAL"));

        var samples = await bio.GetEmployeeBiometricSamplesAsync(emp1.Id);
        Assert.True(samples.IsSuccess);
        Assert.Single(samples.Value);
        Assert.Equal("FRONTAL", samples.Value[0].PoseLabel);
        Assert.False(string.IsNullOrWhiteSpace(samples.Value[0].SampleImagePresignedUrl));
    }

    [Fact]
    public async Task Security_Holidays_NightGuard_And_ResolvedByName_Feedback_Should_Work()
    {
        using var provider = BuildProvider(nameof(Security_Holidays_NightGuard_And_ResolvedByName_Feedback_Should_Work));
        using var scope = provider.CreateScope();

        var bio = scope.ServiceProvider.GetRequiredService<IBiometricsService>();
        var att = scope.ServiceProvider.GetRequiredService<IAttendanceService>();
        var scheduleLookup = scope.ServiceProvider.GetRequiredService<IWorkScheduleLookupContract>();
        var occ = scope.ServiceProvider.GetRequiredService<IOccupancyService>();
        var ot = scope.ServiceProvider.GetRequiredService<IOtService>();
        var sec = scope.ServiceProvider.GetRequiredService<ISecurityIncidentService>();
        var rep = scope.ServiceProvider.GetRequiredService<IReportingService>();
        var secDb = scope.ServiceProvider.GetRequiredService<SecurityDbContext>();
        var repDb = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();

        var dept = (await bio.CreateDepartmentAsync(new CreateDepartmentRequest("SEC", "An ninh", null))).Value;
        var shift = (await att.CreateShiftAsync(new CreateShiftRequest("HC", "Hành chính", new TimeOnly(8, 0), new TimeOnly(17, 30), 15, IsDefault: true))).Value;
        var empOt = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_OT", "NV Có OT", null, null, dept.Id, shift.Id, null))).Value;
        var empNoOt = (await bio.CreateEmployeeAsync(new CreateEmployeeRequest("NV_NOOT", "NV Không OT", null, null, dept.Id, shift.Id, null))).Value;
        var secUser = (await rep.CreateUserAsync(new CreateAppUserRequest("sec_officer", "Pass@1234", "Nguyễn Bảo Vệ", "SECURITY", null))).Value;

        // 2026-11-11 is Wednesday; create a public holiday for it
        var holidayDate = new DateOnly(2026, 11, 11);
        var createdHoliday = await sec.CreateHolidayAsync(new CreatePublicHolidayRequest(holidayDate, "Ngày nghỉ thử nghiệm", false, "Test"));
        Assert.True(createdHoliday.IsSuccess);

        // 10:00 VN (03:00 UTC) on holidayDate -> Night Guard active because it's a holiday!
        var holidayDaytimeUtc = new DateTimeOffset(2026, 11, 11, 3, 0, 0, TimeSpan.Zero);
        var ngStatus = await sec.CheckNightGuardStatusAsync(holidayDaytimeUtc);
        Assert.True(ngStatus.IsNightGuardActive);

        // Non-holiday weekday 02:00 UTC = 09:00 UTC+7 -> Night Guard OFF
        var regularMorningUtc = new DateTimeOffset(2026, 11, 12, 2, 0, 0, TimeSpan.Zero);
        var regStatus = await sec.CheckNightGuardStatusAsync(regularMorningUtc);
        Assert.False(regStatus.IsNightGuardActive);

        // On holiday, regular shift without OT is NOT authorized
        var validationNoOt = await scheduleLookup.ValidateEmployeePresenceTimeAsync(empNoOt.Id, holidayDaytimeUtc);
        Assert.False(validationNoOt.IsAuthorizedToWork);

        // Approve OT for empOt on holidayDate
        await ot.CreateOtRegistrationAsync(new CreateOtRegistrationRequest(empOt.Id, holidayDate, new TimeOnly(8, 0), new TimeOnly(17, 0), "Trực ngày lễ", "APPROVED"));

        var cam = (await occ.CreateCameraAsync(new CreateCameraRequest("CAM_HOL", "Cam Holiday", "rtsp://local/2", "DESK", dept.Id))).Value;
        var poly = new List<PolygonPointDto> { new(0.1, 0.1), new(0.8, 0.1), new(0.8, 0.8), new(0.1, 0.8) };
        await occ.CreateSeatAsync(new CreateSeatRequest("SEAT_H1", "Bàn Lễ 1", cam.Id, dept.Id, empOt.Id, poly));
        await occ.CreateSeatAsync(new CreateSeatRequest("SEAT_H2", "Bàn Lễ 2", cam.Id, dept.Id, empNoOt.Id, poly));

        // Night Guard Desk sync:
        // 1) empOt present with OT -> LEVEL_1_OT, ACKNOWLEDGED, repeated frame within 30m is debounced, Reporting SecurityAlertsCount stays 0!
        await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest("CAM_HOL", holidayDaytimeUtc, 1, [new SeatObservationInput("SEAT_H1", true, DetectedEmployeeId: empOt.Id)]));
        await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest("CAM_HOL", holidayDaytimeUtc.AddMinutes(5), 2, [new SeatObservationInput("SEAT_H1", true, DetectedEmployeeId: empOt.Id)]));

        var level1Incidents = await secDb.SecurityIncidents.Where(x => x.AlertLevel == "LEVEL_1_OT").ToListAsync();
        Assert.Single(level1Incidents);
        Assert.Equal("ACKNOWLEDGED", level1Incidents[0].TicketStatus);

        // 2) Unknown stranger at SEAT_H2 -> LEVEL_3_BREACH
        await occ.SyncOccupancyStateAsync(new OccupancyStateSyncRequest("CAM_HOL", holidayDaytimeUtc.AddMinutes(1), 3, [new SeatObservationInput("SEAT_H2", true, DetectedEmployeeId: null)]));
        var breach = await secDb.SecurityIncidents.FirstOrDefaultAsync(x => x.AlertLevel == "LEVEL_3_BREACH");
        Assert.NotNull(breach);

        var summary = await repDb.DailyDepartmentSummaries
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.DepartmentId == dept.Id && x.SummaryDate == holidayDate);
        Assert.NotNull(summary);
        Assert.Equal(1, summary.SecurityAlertsCount); // Only LEVEL_3_BREACH counted, LEVEL_1_OT excluded!

        // 3) Resolve breach as FALSE_ALARM by secUser -> ResolvedByName populated & feedback uploaded
        var resolved = await sec.ResolveIncidentTicketAsync(
            breach.Id,
            new ResolveSecurityIncidentRequest("FALSE_ALARM", "Báo động nhầm khi test", secUser.Id));
        Assert.True(resolved.IsSuccess);
        Assert.Equal("Nguyễn Bảo Vệ", resolved.Value.ResolvedByName);
    }
}
