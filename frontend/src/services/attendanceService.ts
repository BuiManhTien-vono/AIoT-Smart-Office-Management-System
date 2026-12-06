/**
 * @file attendanceService.ts
 * @description Dịch vụ giao tiếp với module Attendance của Backend .NET (`/api/v1/attendance/*`).
 *
 * Chức năng nghiệp vụ:
 * - Quản lý cấu hình ca làm việc (`listShifts`, `createShift`, `updateShift`, `deleteShift`).
 * - Truy vấn, bổ sung thủ công, điều chỉnh hoặc hủy bản ghi chấm công kèm lịch sử kiểm toán (`listAttendanceAudits`) và kiểm tra quyền theo tuần (`evaluateAttendanceEditPermission`).
 * - Quản lý đơn xin nghỉ phép (`listLeaves`, `createLeave`, `cancelLeave`, `replaceLeave`) và chốt vắng mặt cuối ngày (`markDailyAbsent`).
 */

import { apiRequest } from './apiClient';
import type { Session } from '../types/auth.types';
import type {
  Shift,
  CreateShiftInput,
  AttendanceRecord,
  AdjustAttendanceInput,
  ManualAttendanceInput,
  CancelAttendanceInput,
  CancelAttendanceResponse,
  AttendanceAdjustmentAudit,
  LeaveRequest,
  CreateLeaveInput,
  DailyAbsentResponse,
} from '../types/attendance.types';

/** Lấy danh sách toàn bộ ca làm việc đang được khai báo trong hệ thống. */
export async function listShifts(token: string, signal?: AbortSignal): Promise<Shift[]> {
  return apiRequest<Shift[]>('/attendance/shifts', {
    method: 'GET',
    token,
    signal,
  });
}

/** Tạo mới một ca làm việc (giờ vào ca, giờ tan ca, thời gian ân hạn đi muộn, giờ nghỉ trưa). */
export async function createShift(
  token: string,
  input: CreateShiftInput,
  signal?: AbortSignal
): Promise<Shift> {
  return apiRequest<Shift>('/attendance/shifts', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Cập nhật cấu hình khung giờ, thời gian ân hạn hoặc cờ mặc định của một ca làm việc hiện có. */
export async function updateShift(
  token: string,
  shiftId: string,
  input: CreateShiftInput,
  signal?: AbortSignal
): Promise<Shift> {
  return apiRequest<Shift>(`/attendance/shifts/${shiftId}`, {
    method: 'PUT',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Xóa một ca làm việc chưa phát sinh ràng buộc lịch sử khỏi hệ thống. */
export async function deleteShift(
  token: string,
  shiftId: string,
  signal?: AbortSignal
): Promise<void> {
  await apiRequest<void>(`/attendance/shifts/${shiftId}`, {
    method: 'DELETE',
    token,
    signal,
  });
}

/**
 * Tra cứu nhật ký vào/ra ca của nhân viên.
 * Ưu tiên lọc theo khoảng thời gian `range` (`fromDate`..`toDate`) nếu được truyền vào (dùng cho Báo cáo tuần/tháng);
 * ngược lại lọc theo một ngày cụ thể `date` (`YYYY-MM-DD`).
 */
export async function listAttendanceLogs(
  token: string,
  date?: string,
  signal?: AbortSignal,
  range?: { fromDate: string; toDate: string }
): Promise<AttendanceRecord[]> {
  const params = new URLSearchParams();
  if (range) {
    params.set('fromDate', range.fromDate);
    params.set('toDate', range.toDate);
  } else if (date) {
    params.set('date', date);
  }
  const query = params.toString() ? `?${params.toString()}` : '';
  return apiRequest<AttendanceRecord[]>(`/attendance/logs${query}`, {
    method: 'GET',
    token,
    signal,
  });
}

/** Lấy danh sách đơn nghỉ phép; nếu truyền `date` sẽ lọc các đơn có hiệu lực bao phủ ngày đó. */
export async function listLeaves(
  token: string,
  date?: string,
  signal?: AbortSignal
): Promise<LeaveRequest[]> {
  const query = date ? `?date=${encodeURIComponent(date)}` : '';
  return apiRequest<LeaveRequest[]>(`/attendance/leaves${query}`, {
    method: 'GET',
    token,
    signal,
  });
}

/** Gửi yêu cầu đăng ký nghỉ phép mới cho nhân viên (nghỉ phép năm, nghỉ ốm, công tác...). */
export async function createLeave(
  token: string,
  input: CreateLeaveInput,
  signal?: AbortSignal
): Promise<LeaveRequest> {
  return apiRequest<LeaveRequest>('/attendance/leaves', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Hủy một đơn nghỉ phép đang còn hiệu lực (`PATCH /attendance/leaves/{id}/cancel`). */
export async function cancelLeave(
  token: string,
  leaveId: string,
  signal?: AbortSignal
): Promise<LeaveRequest> {
  return apiRequest<LeaveRequest>(`/attendance/leaves/${encodeURIComponent(leaveId)}/cancel`, {
    method: 'PATCH',
    token,
    signal,
  });
}

/** Hủy đơn nghỉ phép cũ và tạo đơn nghỉ phép mới thay thế trong một giao dịch nguyên tử (`POST /replace`). */
export async function replaceLeave(
  token: string,
  leaveId: string,
  input: CreateLeaveInput,
  signal?: AbortSignal
): Promise<LeaveRequest> {
  return apiRequest<LeaveRequest>(`/attendance/leaves/${encodeURIComponent(leaveId)}/replace`, {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/**
 * Kích hoạt quy trình đối soát cuối ngày: tự động đánh dấu `ABSENT` (hoặc `ON_LEAVE` nếu có đơn duyệt)
 * cho các nhân sự đang hoạt động chưa phát sinh lượt check-in nào trong ngày chỉ định.
 */
export async function markDailyAbsent(
  token: string,
  date?: string,
  signal?: AbortSignal
): Promise<DailyAbsentResponse> {
  const query = date ? `?date=${encodeURIComponent(date)}` : '';
  return apiRequest<DailyAbsentResponse>(`/attendance/mark-absent${query}`, {
    method: 'POST',
    token,
    signal,
  });
}

/** Điều chỉnh giờ vào/ra, ca làm hoặc trạng thái của một bản ghi chấm công đã tồn tại (bắt buộc kèm lý do kiểm toán). */
export async function adjustAttendanceLog(
  token: string,
  logId: string,
  input: AdjustAttendanceInput,
  signal?: AbortSignal
): Promise<AttendanceRecord> {
  return apiRequest<AttendanceRecord>(`/attendance/logs/${encodeURIComponent(logId)}`, {
    method: 'PUT',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Tạo mới bản ghi chấm công bổ sung thủ công (khi nhân viên quên quét mặt hoặc sự cố thiết bị cổng). */
export async function createManualAttendanceLog(
  token: string,
  input: ManualAttendanceInput,
  signal?: AbortSignal
): Promise<AttendanceRecord> {
  return apiRequest<AttendanceRecord>('/attendance/logs/manual', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Hủy hoặc chuyển trạng thái bản ghi chấm công bị ghi nhận nhầm kèm lý do lưu vết audit. */
export async function cancelAttendanceLog(
  token: string,
  logId: string,
  input: CancelAttendanceInput,
  signal?: AbortSignal
): Promise<CancelAttendanceResponse> {
  return apiRequest<CancelAttendanceResponse>(`/attendance/logs/${encodeURIComponent(logId)}/cancel`, {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Truy vấn nhật ký kiểm toán (Audit Trail) ghi lại mọi thao tác thêm/sửa/hủy công thủ công. */
export async function listAttendanceAudits(
  token: string,
  params?: { employeeId?: string; fromDate?: string; toDate?: string },
  signal?: AbortSignal
): Promise<AttendanceAdjustmentAudit[]> {
  const qs = new URLSearchParams();
  if (params?.employeeId) qs.set('employeeId', params.employeeId);
  if (params?.fromDate) qs.set('fromDate', params.fromDate);
  if (params?.toDate) qs.set('toDate', params.toDate);
  const suffix = qs.toString() ? `?${qs.toString()}` : '';
  return apiRequest<AttendanceAdjustmentAudit[]>(`/attendance/audits${suffix}`, {
    method: 'GET',
    token,
    signal,
  });
}

export function getVietnamTodayIso(): string {
  const parts = new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Asia/Ho_Chi_Minh',
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
  }).formatToParts(new Date());
  const pick = (t: string) => parts.find((p) => p.type === t)?.value ?? '';
  return `${pick('year')}-${pick('month')}-${pick('day')}`;
}

export function getCurrentWeekStartIso(todayIso = getVietnamTodayIso()): string {
  const [y, m, d] = todayIso.split('-').map(Number);
  const dt = new Date(Date.UTC(y || 2026, (m || 1) - 1, d || 1));
  const dow = dt.getUTCDay();
  const daysFromMonday = dow === 0 ? 6 : dow - 1;
  dt.setUTCDate(dt.getUTCDate() - daysFromMonday);
  const yy = dt.getUTCFullYear();
  const mm = String(dt.getUTCMonth() + 1).padStart(2, '0');
  const dd = String(dt.getUTCDate()).padStart(2, '0');
  return `${yy}-${mm}-${dd}`;
}

export interface AttendanceEditPermission {
  allowed: boolean;
  reason?: string;
}

/**
 * Đánh giá quyền chỉnh sửa / bổ sung công phía giao diện theo quy tắc nghiệp vụ:
 * - Chỉ cho phép `ADMIN`, `HR`, `DEPT_LEAD` (riêng `DEPT_LEAD` chỉ sửa được nhân sự thuộc phòng mình).
 * - Cấm chỉnh sửa ngày trong tương lai; dữ liệu thuộc các tuần trước tuần hiện tại chỉ `ADMIN` được phép can thiệp.
 */
export function evaluateAttendanceEditPermission(
  session: Session,
  workDate: string,
  targetDepartmentId?: string | null
): AttendanceEditPermission {
  const role = (session.user.role || '').toUpperCase();
  if (role !== 'ADMIN' && role !== 'HR' && role !== 'DEPT_LEAD') {
    return {
      allowed: false,
      reason: 'Chỉ Quản trị viên (ADMIN), Nhân sự (HR) hoặc Trưởng phòng (DEPT_LEAD) mới có quyền điều chỉnh công.',
    };
  }

  if (role === 'DEPT_LEAD') {
    if (!session.user.departmentId) {
      return {
        allowed: false,
        reason: 'Tài khoản Trưởng phòng chưa được gán phòng ban.',
      };
    }
    if (targetDepartmentId && targetDepartmentId !== session.user.departmentId) {
      return {
        allowed: false,
        reason: 'Trưởng phòng chỉ được chỉnh sửa hoặc hủy công cho nhân sự thuộc phòng ban của mình.',
      };
    }
  }

  const today = getVietnamTodayIso();
  if (workDate && workDate > today) {
    return {
      allowed: false,
      reason: 'Không thể điều chỉnh hoặc bổ sung công cho ngày trong tương lai.',
    };
  }

  const weekStart = getCurrentWeekStartIso(today);
  if (workDate && workDate < weekStart && role !== 'ADMIN') {
    const [wy, wm, wd] = weekStart.split('-');
    return {
      allowed: false,
      reason: `Dữ liệu công từ tuần trước trở về trước (trước ${wd}/${wm}/${wy}) chỉ Quản trị viên (ADMIN) mới được chỉnh sửa hoặc hủy.`,
    };
  }

  return { allowed: true };
}
