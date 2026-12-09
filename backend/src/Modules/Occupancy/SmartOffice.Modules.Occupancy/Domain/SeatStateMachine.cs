using SmartOffice.SharedKernel.Common;

namespace SmartOffice.Modules.Occupancy.Domain;

/// <summary>
/// Máy trạng thái hữu hạn chỗ ngồi (4-State FSM + WRONG_SEAT) theo đặc tả FR-OCC-02..05:
/// - EMPTY: Bàn trống chưa phân bổ hoặc chưa bắt đầu phiên làm việc.
/// - PRESENT: Có người ngồi đúng vị trí -> cộng dồn thời gian làm việc tích cực (ActiveSecondsToday).
/// - TEMP_AWAY: Rời bàn liên tục >= 3s (15 frames) và < 15 phút (900s).
/// - PROLONGED_AWAY: Rời bàn liên tục >= 15 phút (900s) ngoài khung giờ nghỉ trưa (12:00 - 13:30).
/// - WRONG_SEAT: Phát hiện nhân viên ngồi nhầm bàn đã phân bổ cho nhân viên khác.
/// </summary>
public static class SeatStateMachine
{
    public const string StateEmpty = "EMPTY";
    public const string StatePresent = "PRESENT";
    public const string StateTempAway = "TEMP_AWAY";
    public const string StateProlongedAway = "PROLONGED_AWAY";
    public const string StateWrongSeat = "WRONG_SEAT";

    public const int AntiFlickerMinFrames = 15;
    public const int AntiFlickerMinSeconds = 3;
    public const int DefaultProlongedAbsenceSeconds = 15; // Rời chỗ >= 15 giây là cảnh báo & gửi mail

    public static readonly TimeOnly DefaultLunchStart = new(12, 0);
    public static readonly TimeOnly DefaultLunchEnd = new(13, 30);

    public sealed record StateEvaluationContext(
        string CurrentState,
        DateTimeOffset StateUpdatedAtUtc,
        int CurrentActiveSecondsToday,
        Guid? AssignedEmployeeId,
        bool IsOccupied,
        int UnoccupiedContinuousFrames,
        int UnoccupiedContinuousSeconds,
        Guid? DetectedEmployeeId,
        DateTimeOffset CapturedAtUtc,
        int ProlongedAbsenceThresholdSeconds = DefaultProlongedAbsenceSeconds,
        TimeOnly? LunchStart = null,
        TimeOnly? LunchEnd = null,
        bool HasApprovedExemption = false,
        bool IsPaidExemption = false,
        string? ExemptionLeaveType = null,
        bool? HasLunchBreak = null,
        int CurrentTotalAwaySecondsToday = 0,
        DateTimeOffset? AwayStartedAtUtc = null);

    public sealed record StateEvaluationOutcome(
        string PreviousState,
        string NewState,
        bool StateChanged,
        bool IsIgnoredOutOfOrder,
        int PreviousStateDurationSeconds,
        int UpdatedActiveSecondsToday,
        DateTimeOffset UpdatedStateTimestampUtc,
        bool IsLunchMuted,
        bool ProlongedAbsenceAlertTriggered,
        bool WrongSeatAlertTriggered,
        string Message,
        bool UnauthorizedAccessOnLeaveTriggered = false,
        int UpdatedTotalAwaySecondsToday = 0,
        DateTimeOffset? UpdatedAwayStartedAtUtc = null,
        bool ReturnedFromAbsence = false,
        int ReturnedAwayDurationSeconds = 0,
        bool WasProlongedAbsence = false);

    public static StateEvaluationOutcome Evaluate(StateEvaluationContext ctx)
    {
        var prevState = string.IsNullOrWhiteSpace(ctx.CurrentState)
            ? StateEmpty
            : ctx.CurrentState.Trim().ToUpperInvariant();

        // 1. Bảo vệ chống sự kiện đến trễ / out-of-order (khi bàn đã bắt đầu phiên theo dõi)
        var elapsedSecondsRaw = (ctx.CapturedAtUtc - ctx.StateUpdatedAtUtc).TotalSeconds;
        if (elapsedSecondsRaw < 0 && prevState != StateEmpty)
        {
            return new StateEvaluationOutcome(
                PreviousState: prevState,
                NewState: prevState,
                StateChanged: false,
                IsIgnoredOutOfOrder: true,
                PreviousStateDurationSeconds: 0,
                UpdatedActiveSecondsToday: ctx.CurrentActiveSecondsToday,
                UpdatedStateTimestampUtc: ctx.StateUpdatedAtUtc,
                IsLunchMuted: false,
                ProlongedAbsenceAlertTriggered: false,
                WrongSeatAlertTriggered: false,
                Message: "Bỏ qua sự kiện đến trễ (capturedAtUtc < stateUpdatedAt).",
                UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                UpdatedAwayStartedAtUtc: ctx.AwayStartedAtUtc);
        }

        var elapsedSeconds = Math.Max(0, (int)Math.Floor(elapsedSecondsRaw));
        var currentTimeOfDay = VietnamDateTime.ToVietnamTimeOnly(ctx.CapturedAtUtc);
        bool isLunchWindow = false;
        if (ctx.HasLunchBreak != false)
        {
            var lunchStart = ctx.LunchStart ?? DefaultLunchStart;
            var lunchEnd = ctx.LunchEnd ?? DefaultLunchEnd;
            isLunchWindow = lunchStart <= lunchEnd
                ? currentTimeOfDay >= lunchStart && currentTimeOfDay <= lunchEnd
                : currentTimeOfDay >= lunchStart || currentTimeOfDay <= lunchEnd;
        }

        // 2. Trường hợp CÓ NGƯỜI NGỒI TẠI BÀN (IsOccupied == true)
        if (ctx.IsOccupied)
        {
            if (ctx.HasApprovedExemption)
            {
                bool isUnauthorizedOrWrongPerson = !ctx.DetectedEmployeeId.HasValue ||
                                                   (ctx.AssignedEmployeeId.HasValue &&
                                                    ctx.DetectedEmployeeId.Value != ctx.AssignedEmployeeId.Value);

                if (isUnauthorizedOrWrongPerson)
                {
                    bool changedToWrongSeat = prevState != StateWrongSeat;
                    return new StateEvaluationOutcome(
                        PreviousState: prevState,
                        NewState: StateWrongSeat,
                        StateChanged: changedToWrongSeat,
                        IsIgnoredOutOfOrder: false,
                        PreviousStateDurationSeconds: elapsedSeconds,
                        UpdatedActiveSecondsToday: ctx.CurrentActiveSecondsToday,
                        UpdatedStateTimestampUtc: ctx.CapturedAtUtc,
                        IsLunchMuted: isLunchWindow,
                        ProlongedAbsenceAlertTriggered: false,
                        WrongSeatAlertTriggered: changedToWrongSeat,
                        Message: $"Cảnh báo xâm nhập vị trí bàn của nhân viên đang nghỉ phép ({ctx.ExemptionLeaveType ?? "APPROVED_LEAVE"}).",
                        UnauthorizedAccessOnLeaveTriggered: changedToWrongSeat,
                        UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                        UpdatedAwayStartedAtUtc: null);
                }

                // Nếu là công vụ (OFFICIAL_DUTY) và chính chủ quay lại bàn -> ghi nhận PRESENT bình thường
                if (!string.Equals(ctx.ExemptionLeaveType, "OFFICIAL_DUTY", StringComparison.OrdinalIgnoreCase))
                {
                    // Chính chủ bàn ngồi lại bàn trong thời gian đã duyệt nghỉ phép: không ghi nhận PRESENT, không cộng ActiveSecondsToday
                    bool changedToLeaveHold = prevState != StateTempAway;
                    return new StateEvaluationOutcome(
                        PreviousState: prevState,
                        NewState: StateTempAway,
                        StateChanged: changedToLeaveHold,
                        IsIgnoredOutOfOrder: false,
                        PreviousStateDurationSeconds: elapsedSeconds,
                        UpdatedActiveSecondsToday: ctx.CurrentActiveSecondsToday,
                        UpdatedStateTimestampUtc: ctx.CapturedAtUtc,
                        IsLunchMuted: isLunchWindow,
                        ProlongedAbsenceAlertTriggered: false,
                        WrongSeatAlertTriggered: false,
                        Message: $"Không ghi nhận có mặt (PRESENT): Chủ bàn đang trong khung giờ nghỉ phép ({ctx.ExemptionLeaveType ?? "APPROVED_LEAVE"}).",
                        UnauthorizedAccessOnLeaveTriggered: false,
                        UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                        UpdatedAwayStartedAtUtc: null);
                }
            }

            bool isWrongSeat = ctx.AssignedEmployeeId.HasValue &&
                               ctx.DetectedEmployeeId.HasValue &&
                               ctx.DetectedEmployeeId.Value != ctx.AssignedEmployeeId.Value;

            var targetOccupiedState = isWrongSeat ? StateWrongSeat : StatePresent;
            bool changed = !string.Equals(prevState, targetOccupiedState, StringComparison.OrdinalIgnoreCase);

            // Cộng dồn thời gian làm việc tích cực nếu đang ở PRESENT và tiếp tục PRESENT
            int updatedActiveSeconds = ctx.CurrentActiveSecondsToday;
            if (prevState == StatePresent && targetOccupiedState == StatePresent && elapsedSeconds > 0)
            {
                updatedActiveSeconds += elapsedSeconds;
            }

            // Nếu nhân viên vừa quay lại bàn (TEMP_AWAY / PROLONGED_AWAY -> PRESENT) -> tính tổng thời gian phiên rời chỗ và cộng dồn vào TotalAwaySecondsToday
            int updatedTotalAwaySeconds = ctx.CurrentTotalAwaySecondsToday;
            bool returnedFromAbsence = false;
            int returnedAwayDurationSeconds = 0;
            bool wasProlongedAbsence = false;
            if (targetOccupiedState == StatePresent && (prevState == StateTempAway || prevState == StateProlongedAway))
            {
                var rawSessionAway = ctx.AwayStartedAtUtc.HasValue
                    ? (int)Math.Floor((ctx.CapturedAtUtc - ctx.AwayStartedAtUtc.Value).TotalSeconds)
                    : elapsedSeconds;
                var sessionAwaySeconds = Math.Max(elapsedSeconds, Math.Max(0, rawSessionAway));
                if (sessionAwaySeconds > 0)
                {
                    updatedTotalAwaySeconds += sessionAwaySeconds;
                    returnedFromAbsence = true;
                    returnedAwayDurationSeconds = sessionAwaySeconds;
                    wasProlongedAbsence = prevState == StateProlongedAway;
                }
            }

            bool triggerWrongSeatAlert = isWrongSeat && prevState != StateWrongSeat;

            return new StateEvaluationOutcome(
                PreviousState: prevState,
                NewState: targetOccupiedState,
                StateChanged: changed,
                IsIgnoredOutOfOrder: false,
                PreviousStateDurationSeconds: returnedFromAbsence ? returnedAwayDurationSeconds : elapsedSeconds,
                UpdatedActiveSecondsToday: updatedActiveSeconds,
                UpdatedStateTimestampUtc: ctx.CapturedAtUtc,
                IsLunchMuted: isLunchWindow,
                ProlongedAbsenceAlertTriggered: false,
                WrongSeatAlertTriggered: triggerWrongSeatAlert,
                Message: isWrongSeat
                    ? "Cảnh báo ngồi sai vị trí đã phân bổ (WRONG_SEAT)."
                    : returnedFromAbsence
                        ? $"Nhân viên đã quay lại bàn sau {returnedAwayDurationSeconds} giây rời chỗ (PRESENT)."
                        : "Ghi nhận nhân viên đang hiện diện tại bàn (PRESENT).",
                UpdatedTotalAwaySecondsToday: updatedTotalAwaySeconds,
                UpdatedAwayStartedAtUtc: null,
                ReturnedFromAbsence: returnedFromAbsence,
                ReturnedAwayDurationSeconds: returnedAwayDurationSeconds,
                WasProlongedAbsence: wasProlongedAbsence);
        }

        // 3. Trường hợp KHÔNG CÓ NGƯỜI TẠI BÀN (IsOccupied == false)
        // 3.1. Nếu bàn đang EMPTY (chưa có ai ngồi vào bàn trong phiên này) -> Giữ nguyên EMPTY
        if (prevState == StateEmpty)
        {
            return new StateEvaluationOutcome(
                PreviousState: StateEmpty,
                NewState: StateEmpty,
                StateChanged: false,
                IsIgnoredOutOfOrder: false,
                PreviousStateDurationSeconds: 0,
                UpdatedActiveSecondsToday: ctx.CurrentActiveSecondsToday,
                UpdatedStateTimestampUtc: ctx.CapturedAtUtc,
                IsLunchMuted: isLunchWindow,
                ProlongedAbsenceAlertTriggered: false,
                WrongSeatAlertTriggered: false,
                Message: ctx.AssignedEmployeeId.HasValue
                    ? "Bàn làm việc đang trống, nhân viên chưa vào bàn (EMPTY)."
                    : "Bàn trống chưa phân bổ nhân viên (EMPTY).",
                UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                UpdatedAwayStartedAtUtc: null);
        }

        // Tính tổng thời gian vắng mặt liên tục (ưu tiên số giây thực tế do AI Service đo, fallback sang elapsedSeconds nếu AI không truyền)
        int awaySeconds = ctx.UnoccupiedContinuousSeconds > 0 ? ctx.UnoccupiedContinuousSeconds : elapsedSeconds;
        int awayFrames = ctx.UnoccupiedContinuousFrames;

        // 3.2. Bộ lọc chống nhấp nháy Anti-Flicker (FR-OCC-03):
        // Nếu đang ở PRESENT hoặc WRONG_SEAT mà mới mất tín hiệu < 3 giây VÀ < 15 frames -> Giữ nguyên trạng thái
        if ((prevState == StatePresent || prevState == StateWrongSeat) &&
            awaySeconds < AntiFlickerMinSeconds &&
            awayFrames < AntiFlickerMinFrames)
        {
            return new StateEvaluationOutcome(
                PreviousState: prevState,
                NewState: prevState,
                StateChanged: false,
                IsIgnoredOutOfOrder: false,
                PreviousStateDurationSeconds: awaySeconds,
                UpdatedActiveSecondsToday: ctx.CurrentActiveSecondsToday,
                UpdatedStateTimestampUtc: ctx.StateUpdatedAtUtc,
                IsLunchMuted: isLunchWindow,
                ProlongedAbsenceAlertTriggered: false,
                WrongSeatAlertTriggered: false,
                Message: $"Bộ lọc Anti-Flicker giữ nguyên trạng thái {prevState} (vắng {awaySeconds}s / {awayFrames} frames < ngưỡng 3s / 15 frames).",
                UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                UpdatedAwayStartedAtUtc: ctx.AwayStartedAtUtc);
        }

        // Nếu vừa rời khỏi trạng thái PRESENT hoặc đang trong thời gian công vụ/nghỉ có lương (OFFICIAL_DUTY...),
        // cộng dồn thời gian làm việc tích cực hợp lệ (chỉ tính khi bàn đã bắt đầu phiên theo dõi != EMPTY)
        int activeSecondsAfterLeaving = ctx.CurrentActiveSecondsToday;
        if (ctx.HasApprovedExemption && ctx.IsPaidExemption && elapsedSeconds > 0 && prevState != StateEmpty)
        {
            activeSecondsAfterLeaving += elapsedSeconds;
        }

        // 3.3. Kiểm tra ngưỡng vắng mặt quá hạn >= 15 phút (900s), Miễn trừ đơn phép/công vụ & Mute giờ nghỉ trưa (FR-OCC-04)
        var threshold = ctx.ProlongedAbsenceThresholdSeconds > 0
            ? ctx.ProlongedAbsenceThresholdSeconds
            : DefaultProlongedAbsenceSeconds;

        if (awaySeconds >= threshold)
        {
            if (ctx.HasApprovedExemption)
            {
                bool changedToTempInExemption = prevState != StateTempAway;
                var leaveLabel = string.IsNullOrWhiteSpace(ctx.ExemptionLeaveType)
                    ? "APPROVED_LEAVE"
                    : ctx.ExemptionLeaveType;
                var paidLabel = ctx.IsPaidExemption ? "có lương" : "không lương";

                return new StateEvaluationOutcome(
                    PreviousState: prevState,
                    NewState: StateTempAway,
                    StateChanged: changedToTempInExemption,
                    IsIgnoredOutOfOrder: false,
                    PreviousStateDurationSeconds: awaySeconds,
                    UpdatedActiveSecondsToday: activeSecondsAfterLeaving,
                    UpdatedStateTimestampUtc: (ctx.IsPaidExemption || changedToTempInExemption)
                        ? ctx.CapturedAtUtc
                        : ctx.StateUpdatedAtUtc,
                    IsLunchMuted: isLunchWindow,
                    ProlongedAbsenceAlertTriggered: false,
                    WrongSeatAlertTriggered: false,
                    Message: $"Nhân viên đang vắng mặt có phép ({leaveLabel} - {paidLabel}): Tạm ngắt cảnh báo vắng mặt quá hạn.",
                    UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                    UpdatedAwayStartedAtUtc: null);
            }

            if (isLunchWindow)
            {
                // Trong giờ nghỉ trưa: tạm ngắt chuyển sang PROLONGED_AWAY, giữ ở TEMP_AWAY
                bool changedToTempInLunch = prevState != StateTempAway;
                var effectiveLunchStart = ctx.LunchStart ?? DefaultLunchStart;
                var effectiveLunchEnd = ctx.LunchEnd ?? DefaultLunchEnd;
                return new StateEvaluationOutcome(
                    PreviousState: prevState,
                    NewState: StateTempAway,
                    StateChanged: changedToTempInLunch,
                    IsIgnoredOutOfOrder: false,
                    PreviousStateDurationSeconds: awaySeconds,
                    UpdatedActiveSecondsToday: activeSecondsAfterLeaving,
                    UpdatedStateTimestampUtc: changedToTempInLunch ? ctx.CapturedAtUtc : ctx.StateUpdatedAtUtc,
                    IsLunchMuted: true,
                    ProlongedAbsenceAlertTriggered: false,
                    WrongSeatAlertTriggered: false,
                    Message: $"Đang trong khung giờ nghỉ trưa ({effectiveLunchStart:HH:mm} - {effectiveLunchEnd:HH:mm}): Tạm ngắt cảnh báo vắng mặt quá hạn (Lunchtime Mute).",
                    UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                    UpdatedAwayStartedAtUtc: null);
            }

            bool changedToProlonged = prevState != StateProlongedAway;
            var prolongedAwayStart = ctx.AwayStartedAtUtc ?? ctx.CapturedAtUtc.AddSeconds(-awaySeconds);
            return new StateEvaluationOutcome(
                PreviousState: prevState,
                NewState: StateProlongedAway,
                StateChanged: changedToProlonged,
                IsIgnoredOutOfOrder: false,
                PreviousStateDurationSeconds: awaySeconds,
                UpdatedActiveSecondsToday: activeSecondsAfterLeaving,
                UpdatedStateTimestampUtc: changedToProlonged ? ctx.CapturedAtUtc : ctx.StateUpdatedAtUtc,
                IsLunchMuted: false,
                ProlongedAbsenceAlertTriggered: changedToProlonged,
                WrongSeatAlertTriggered: false,
                Message: $"Cảnh báo vắng mặt quá hạn ({awaySeconds} giây >= {threshold} giây).",
                UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
                UpdatedAwayStartedAtUtc: prolongedAwayStart);
        }

        // 3.4. Vắng mặt tạm thời (>= 3s/15 frames và < 15 phút) -> TEMP_AWAY
        bool changedToTemp = prevState != StateTempAway;
        DateTimeOffset? tempAwayStart = (ctx.HasApprovedExemption || isLunchWindow)
            ? null
            : (ctx.AwayStartedAtUtc ?? ctx.CapturedAtUtc.AddSeconds(-awaySeconds));
        return new StateEvaluationOutcome(
            PreviousState: prevState,
            NewState: StateTempAway,
            StateChanged: changedToTemp,
            IsIgnoredOutOfOrder: false,
            PreviousStateDurationSeconds: awaySeconds,
            UpdatedActiveSecondsToday: activeSecondsAfterLeaving,
            UpdatedStateTimestampUtc: (changedToTemp || (ctx.HasApprovedExemption && ctx.IsPaidExemption))
                ? ctx.CapturedAtUtc
                : ctx.StateUpdatedAtUtc,
            IsLunchMuted: isLunchWindow,
            ProlongedAbsenceAlertTriggered: false,
            WrongSeatAlertTriggered: false,
            Message: ctx.HasApprovedExemption
                ? $"Nhân viên đang vắng mặt có phép ({ctx.ExemptionLeaveType ?? "APPROVED_LEAVE"} - {(ctx.IsPaidExemption ? "có lương" : "không lương")})."
                : $"Nhân viên tạm rời vị trí làm việc ({awaySeconds} giây < {threshold} giây).",
            UpdatedTotalAwaySecondsToday: ctx.CurrentTotalAwaySecondsToday,
            UpdatedAwayStartedAtUtc: tempAwayStart);
    }
}

