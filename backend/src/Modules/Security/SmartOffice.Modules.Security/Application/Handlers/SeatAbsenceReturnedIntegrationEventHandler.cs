using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartOffice.Modules.Security.Application.Services;
using SmartOffice.Modules.Security.Infrastructure;
using SmartOffice.SharedKernel.Contracts;
using SmartOffice.SharedKernel.Events;

namespace SmartOffice.Modules.Security.Application.Handlers;

/// <summary>
/// Lắng nghe sự kiện nhân viên quay lại chỗ ngồi sau khi rời bàn quá thời gian quy định (PROLONGED_ABSENCE).
/// Cập nhật trực tiếp tổng thời gian đã rời chỗ (AwayDurationSeconds), mốc thời gian quay lại (ReturnedAt)
/// và tóm tắt chi tiết (ActionSummary) ngay trên thẻ sự cố PROLONGED_ABSENCE tương ứng.
/// </summary>
public sealed class SeatAbsenceReturnedIntegrationEventHandler(
    SecurityDbContext dbContext,
    IEmployeeLookupContract employeeLookup,
    ILogger<SeatAbsenceReturnedIntegrationEventHandler>? logger = null)
    : IIntegrationEventHandler<SeatAbsenceReturnedIntegrationEvent>
{
    public async Task HandleAsync(
        SeatAbsenceReturnedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        // Chỉ cập nhật vào thẻ sự cố khi phiên rời chỗ đã vượt ngưỡng quy định (PROLONGED_ABSENCE)
        if (!integrationEvent.WasProlongedAbsence || string.IsNullOrWhiteSpace(integrationEvent.SeatCode))
        {
            return;
        }

        var lookbackCutoff = integrationEvent.OccurredOnUtc.AddHours(-24);
        var incident = await dbContext.SecurityIncidents
            .Where(x => x.IncidentType == SecurityIncidentService.TypeProlongedAbsence &&
                        x.SeatCode == integrationEvent.SeatCode &&
                        x.ReturnedAt == null &&
                        x.DetectedAt >= lookbackCutoff)
            .OrderByDescending(x => x.DetectedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (incident is null)
        {
            return;
        }

        string empLabel = "Nhân viên";
        var empId = integrationEvent.AssignedEmployeeId ?? incident.DetectedEmployeeId;
        if (empId.HasValue)
        {
            var emp = await employeeLookup.GetByIdAsync(empId.Value, cancellationToken);
            if (emp is not null)
            {
                empLabel = $"{emp.FullName} ({emp.EmployeeCode})";
            }
        }

        var sessionText = FormatDuration(integrationEvent.AwayDurationSeconds);
        var totalTodayText = FormatDuration(integrationEvent.TotalAwaySecondsToday);

        incident.AwayDurationSeconds = integrationEvent.AwayDurationSeconds;
        incident.ReturnedAt = integrationEvent.OccurredOnUtc;
        incident.ActionSummary =
            $"{empLabel} đã rời vị trí bàn {integrationEvent.SeatCode} trong {sessionText} và đã quay lại chỗ ngồi (Tổng thời gian ra khỏi chỗ hôm nay: {totalTodayText}).";

        await dbContext.SaveChangesAsync(cancellationToken);

        logger?.LogInformation(
            "[SECURITY-RETURN] Đã cập nhật sự cố PROLONGED_ABSENCE ({IncidentId}) tại bàn {Seat}: rời chỗ {Duration}s, tổng hôm nay {Total}s.",
            incident.Id,
            integrationEvent.SeatCode,
            integrationEvent.AwayDurationSeconds,
            integrationEvent.TotalAwaySecondsToday);
    }

    internal static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0) return "0 giây";
        int hours = totalSeconds / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        int seconds = totalSeconds % 60;

        if (hours > 0)
        {
            return $"{hours} giờ {minutes} phút {seconds} giây";
        }
        if (minutes > 0)
        {
            return $"{minutes} phút {seconds} giây";
        }
        return $"{seconds} giây";
    }
}
