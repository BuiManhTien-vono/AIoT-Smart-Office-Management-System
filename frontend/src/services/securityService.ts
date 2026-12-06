/**
 * @file securityService.ts
 * @description Dịch vụ giao tiếp với Trung tâm điều hành an ninh (SOC - Security Module `/api/v1/security/*`).
 *
 * Bao gồm 4 mảng nghiệp vụ chính:
 * 1. **Trực đêm tự động (Night Guard)**: Theo dõi trạng thái kích hoạt giám sát ngoài giờ hành chính và ngày lễ.
 * 2. **Xử lý sự cố xâm nhập (Incident Tickets)**: Truy vấn cảnh báo phát hiện người trái phép theo mức độ / loại sự cố và đóng phiếu (`ACKNOWLEDGED` / `FALSE_ALARM`).
 * 3. **Đăng ký & Phê duyệt làm thêm giờ (OT Whitelist)**: Quản lý danh sách nhân sự được phép ở lại văn phòng ngoài giờ để AI không phát cảnh báo giả.
 * 4. **Danh mục Ngày nghỉ lễ (`PublicHoliday`)**: Quản lý lịch nghỉ lễ toàn công ty để Night Guard kích hoạt giám sát xuyên ngày.
 */

import { apiBase, apiRequest } from './apiClient'
import type {
  SecurityIncident,
  NightGuardStatus,
  ResolveIncidentRequest,
  OtRegistration,
  CreateOtRequest,
  UpdateOtApprovalRequest,
  PublicHoliday,
  CreatePublicHolidayRequest,
} from '../types/security.types'

/**
 * Lấy trạng thái giám sát trực đêm (Night Guard) thời gian thực
 */
export async function getNightGuardStatus(
  token: string,
  signal?: AbortSignal
): Promise<NightGuardStatus> {
  return apiRequest<NightGuardStatus>('/security/night-guard/status', {
    method: 'GET',
    token,
    signal,
  })
}

/**
 * Lấy danh sách các sự cố / cảnh báo an ninh ngoài giờ
 */
export async function listSecurityIncidents(
  token: string,
  filters?: {
    ticketStatus?: string
    alertLevel?: string
    incidentType?: string
    limit?: number
  },
  signal?: AbortSignal
): Promise<SecurityIncident[]> {
  const params = new URLSearchParams()
  if (filters?.ticketStatus && filters.ticketStatus !== 'ALL') {
    params.set('ticketStatus', filters.ticketStatus)
  }
  if (filters?.alertLevel && filters.alertLevel !== 'ALL') {
    params.set('alertLevel', filters.alertLevel)
  }
  if (filters?.incidentType && filters.incidentType !== 'ALL') {
    params.set('incidentType', filters.incidentType)
  }
  if (filters?.limit) {
    params.set('limit', filters.limit.toString())
  }

  const query = params.toString() ? `?${params.toString()}` : ''
  return apiRequest<SecurityIncident[]>(`/security/incidents${query}`, {
    method: 'GET',
    token,
    signal,
  })
}

/**
 * Đóng ticket sự cố: Xác nhận xử lý (ACKNOWLEDGED) hoặc Báo động giả (FALSE_ALARM)
 */
export async function resolveSecurityIncident(
  token: string,
  incidentId: string,
  body: ResolveIncidentRequest,
  signal?: AbortSignal
): Promise<SecurityIncident> {
  return apiRequest<SecurityIncident>(`/security/incidents/${incidentId}/resolve`, {
    method: 'PUT',
    token,
    body: JSON.stringify(body),
    signal,
  })
}

/**
 * Lấy danh sách đăng ký làm thêm giờ (OT)
 */
export async function listOtRegistrations(
  token: string,
  filters?: {
    date?: string
    employeeId?: string
  },
  signal?: AbortSignal
): Promise<OtRegistration[]> {
  const params = new URLSearchParams()
  if (filters?.date) {
    params.set('date', filters.date)
  }
  if (filters?.employeeId) {
    params.set('employeeId', filters.employeeId)
  }

  const query = params.toString() ? `?${params.toString()}` : ''
  return apiRequest<OtRegistration[]>(`/security/ot-registrations${query}`, {
    method: 'GET',
    token,
    signal,
  })
}

/**
 * Đăng ký ca làm thêm ngoài giờ (OT)
 */
export async function createOtRegistration(
  token: string,
  body: CreateOtRequest,
  signal?: AbortSignal
): Promise<OtRegistration> {
  return apiRequest<OtRegistration>('/security/ot-registrations', {
    method: 'POST',
    token,
    body: JSON.stringify(body),
    signal,
  })
}

/**
 * Cập nhật trạng thái duyệt ca OT (APPROVED / REJECTED)
 */
export async function updateOtApprovalStatus(
  token: string,
  id: string,
  body: UpdateOtApprovalRequest,
  signal?: AbortSignal
): Promise<OtRegistration> {
  return apiRequest<OtRegistration>(`/security/ot-registrations/${id}/status`, {
    method: 'PUT',
    token,
    body: JSON.stringify(body),
    signal,
  })
}

/**
 * Trả về endpoint tải trực tiếp ảnh bằng chứng sự cố từ Backend .NET (dùng làm fallback khi thiếu Presigned URL từ kho đối tượng).
 */
export function getIncidentSnapshotFallbackUrl(incidentId: string): string {
  return `${apiBase}/security/incidents/${incidentId}/snapshot`
}

/**
 * Chuẩn hóa URL ảnh snapshot để trình duyệt hiển thị đúng (tránh hostname nội bộ container)
 * kèm cơ chế fallback về Backend .NET nếu presigned url trống.
 */
export function formatMediaUrl(url?: string | null, incidentId?: string): string | undefined {
  if (!url) {
    return incidentId ? getIncidentSnapshotFallbackUrl(incidentId) : undefined
  }
  if (url.includes('http://minio:9000')) {
    return url.replace('http://minio:9000', 'http://localhost:9000')
  }
  return url
}

/** Lấy danh sách các ngày nghỉ lễ được khai báo trong hệ thống an ninh & chấm công. */
export async function listPublicHolidays(
  token: string,
  signal?: AbortSignal
): Promise<PublicHoliday[]> {
  return apiRequest<PublicHoliday[]>('/security/holidays', {
    method: 'GET',
    token,
    signal,
  })
}

/** Khai báo thêm một ngày nghỉ lễ mới (dương lịch / nghỉ bù) để kích hoạt chế độ giám sát ngoài giờ cả ngày. */
export async function createPublicHoliday(
  token: string,
  body: CreatePublicHolidayRequest,
  signal?: AbortSignal
): Promise<PublicHoliday> {
  return apiRequest<PublicHoliday>('/security/holidays', {
    method: 'POST',
    token,
    body: JSON.stringify(body),
    signal,
  })
}

/** Xóa một ngày nghỉ lễ khỏi danh mục cấu hình. */
export async function deletePublicHoliday(
  token: string,
  holidayId: string,
  signal?: AbortSignal
): Promise<void> {
  await apiRequest<void>(`/security/holidays/${holidayId}`, {
    method: 'DELETE',
    token,
    signal,
  })
}
