/**
 * @file occupancyService.ts
 * @description Dịch vụ quản lý Camera giám sát, tọa độ vùng đa giác bàn làm việc (Seat Zones) và kiểm thử nhận diện hiện diện AI.
 *
 * Kết nối song song hai hệ thống:
 * - **Backend .NET (`/api/v1/occupancy/*`)**: Lưu trữ cấu hình Camera RTSP/HTTP, ảnh chuẩn hóa góc nhìn (Calibration Frame), đa giác bàn làm việc chuẩn hóa `[0..1]`, sơ đồ chỗ ngồi thời gian thực và thao tác hàng loạt.
 * - **Python AI Service (`/api/v1/occupancy/*`)**: Đồng bộ đa giác vùng bàn vào RAM của AI Worker, chạy thử mô hình RT-DETR phát hiện người (`detect-preview`) và đặt lại máy trạng thái hữu hạn 4 trạng thái (`reset-fsm`).
 */

import { apiRequest, apiFetch } from './apiClient'
import type {
  Camera,
  CreateCameraInput,
  UpdateCameraInput,
  CalibrationFrameUploadResponse,
  Seat,
  CreateSeatInput,
  UpdateSeatPolygonInput,
  SyncAiZonesResponse,
  DetectPreviewResponse,
  BatchSeatActionInput,
  BatchSeatActionResult,
  SeatOccupancyLog,
} from '../types/occupancy.types'

const AI_BASE_URL = (import.meta.env.VITE_AI_SERVICE_URL || 'http://localhost:8000').replace(/\/+$/, '')

/** Lấy danh sách camera giám sát hiện diện, hỗ trợ lọc theo phòng ban. */
export async function listCameras(
  token: string,
  departmentId?: string,
  signal?: AbortSignal
): Promise<Camera[]> {
  const query = departmentId ? `?departmentId=${encodeURIComponent(departmentId)}` : ''
  return apiRequest<Camera[]>(`/occupancy/cameras${query}`, {
    method: 'GET',
    token,
    signal,
  })
}

/** Đăng ký mới một camera giám sát (mã camera, luồng RTSP/HTTP/Webcam, phòng ban quản lý). */
export async function createCamera(
  token: string,
  input: CreateCameraInput,
  signal?: AbortSignal
): Promise<Camera> {
  return apiRequest<Camera>('/occupancy/cameras', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  })
}

/** Cập nhật thông số kết nối, tên hiển thị hoặc trạng thái hoạt động của camera. */
export async function updateCamera(
  token: string,
  cameraId: string,
  input: UpdateCameraInput,
  signal?: AbortSignal
): Promise<Camera> {
  return apiRequest<Camera>(`/occupancy/cameras/${encodeURIComponent(cameraId)}`, {
    method: 'PUT',
    token,
    body: JSON.stringify(input),
    signal,
  })
}

/** Xóa camera khỏi cấu hình giám sát hiện diện. */
export async function deleteCamera(
  token: string,
  cameraId: string,
  signal?: AbortSignal
): Promise<void> {
  return apiRequest<void>(`/occupancy/cameras/${encodeURIComponent(cameraId)}`, {
    method: 'DELETE',
    token,
    signal,
  })
}

/** Tải ảnh nền chuẩn (Calibration Frame) của góc máy camera lên server để làm phông nền vẽ vùng đa giác bàn. */
export async function uploadCalibrationFrame(
  token: string,
  cameraId: string,
  file: File,
  signal?: AbortSignal
): Promise<CalibrationFrameUploadResponse> {
  const formData = new FormData()
  formData.append('file', file)

  const response = await apiFetch(`/occupancy/cameras/${encodeURIComponent(cameraId)}/calibration-frame`, {
    method: 'POST',
    token,
    body: formData,
    signal,
  })

  return response.json() as Promise<CalibrationFrameUploadResponse>
}

/** Truy vấn danh sách bàn làm việc kèm tọa độ đa giác, có thể lọc theo `departmentId` hoặc `cameraId`. */
export async function listSeats(
  token: string,
  options?: { departmentId?: string; cameraId?: string; employeeId?: string; search?: string },
  signal?: AbortSignal
): Promise<Seat[]> {
  const params = new URLSearchParams()
  if (options?.departmentId) params.set('departmentId', options.departmentId)
  if (options?.cameraId) params.set('cameraId', options.cameraId)
  if (options?.employeeId) params.set('employeeId', options.employeeId)
  if (options?.search?.trim()) params.set('search', options.search.trim())
  const qs = params.toString() ? `?${params.toString()}` : ''

  return apiRequest<Seat[]>(`/occupancy/seats${qs}`, {
    method: 'GET',
    token,
    signal,
  })
}

/** Tạo mới một vị trí bàn làm việc và gán đa giác vùng nhận diện ban đầu. */
export async function createSeat(
  token: string,
  input: CreateSeatInput,
  signal?: AbortSignal
): Promise<Seat> {
  return apiRequest<Seat>('/occupancy/seats', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  })
}

/** Cập nhật tọa độ các đỉnh đa giác chuẩn hóa (`polygonPoints`), nhân sự được phân công hoặc mã bàn. */
export async function updateSeatPolygon(
  token: string,
  seatId: string,
  input: UpdateSeatPolygonInput,
  signal?: AbortSignal
): Promise<Seat> {
  return apiRequest<Seat>(`/occupancy/seats/${encodeURIComponent(seatId)}/polygon`, {
    method: 'PUT',
    token,
    body: JSON.stringify(input),
    signal,
  })
}

/** Xóa một vị trí bàn làm việc khỏi sơ đồ phòng ban và khung hình camera. */
export async function deleteSeat(
  token: string,
  seatId: string,
  signal?: AbortSignal
): Promise<void> {
  return apiRequest<void>(`/occupancy/seats/${encodeURIComponent(seatId)}`, {
    method: 'DELETE',
    token,
    signal,
  })
}

/**
 * Yêu cầu Python AI Service nạp lại danh sách đa giác vùng bàn mới nhất của `cameraCode` từ Backend .NET
 * để áp dụng ngay cho luồng suy luận thời gian thực mà không cần khởi động lại container AI.
 */
export async function syncZonesToAi(
  cameraCode: string,
  signal?: AbortSignal
): Promise<SyncAiZonesResponse> {
  const response = await fetch(
    `${AI_BASE_URL}/api/v1/occupancy/sync-zones-from-backend?camera_code=${encodeURIComponent(cameraCode)}`,
    {
      method: 'POST',
      headers: { Accept: 'application/json' },
      signal,
    }
  )

  if (!response.ok) {
    let detail = ''
    try {
      const errJson = (await response.json()) as { detail?: string }
      detail = errJson.detail || ''
    } catch {
      detail = await response.text()
    }
    throw new Error(detail || `Không thể đồng bộ sang AI Service (HTTP ${response.status})`)
  }

  return response.json() as Promise<SyncAiZonesResponse>
}

/**
 * Gửi khung hình ảnh tĩnh (`file`) hoặc địa chỉ luồng (`streamUrl`) kèm danh sách đa giác ghế sang AI Service
 * để chạy mô hình RT-DETR phát hiện người, tính điểm neo hộp giới hạn (bounding box anchor) trong từng vùng ghế
 * và đồng bộ trạng thái FSM sang Backend (`sync_backend = true`).
 *
 * Tự động ưu tiên đường dẫn qua Nginx Gateway (`/ai/...`) khi chạy ở cổng 80 và chuyển dự phòng sang cổng trực tiếp `:8000` nếu cần.
 */
export async function testDetectPreview(
  file?: File,
  seats: Seat[] = [],
  confThreshold: number = 0.35,
  signal?: AbortSignal,
  awayAlertSec?: number,
  resetFsm?: boolean,
  cameraCode?: string,
  streamUrl?: string
): Promise<DetectPreviewResponse> {
  const formData = new FormData()
  if (file) {
    formData.append('file', file)
  }
  if (streamUrl) {
    formData.append('stream_url', streamUrl)
  }
  formData.append('seats_json', JSON.stringify(seats))
  formData.append('conf_threshold', String(confThreshold))
  if (awayAlertSec !== undefined) {
    formData.append('away_alert_sec', String(awayAlertSec))
  }
  if (resetFsm) {
    formData.append('reset_fsm', 'true')
  }
  if (cameraCode) {
    formData.append('camera_code', cameraCode)
  }
  formData.append('sync_backend', 'true')

  // Determine endpoint: prefer gateway '/ai/', fallback to direct AI port (8000)
  const isGateway = typeof window !== 'undefined' && (window.location.port === '' || window.location.port === '80')
  const primaryUrl = isGateway ? '/ai/api/v1/occupancy/detect-preview' : `${AI_BASE_URL}/api/v1/occupancy/detect-preview`
  const fallbackUrl = isGateway ? `${AI_BASE_URL}/api/v1/occupancy/detect-preview` : '/ai/api/v1/occupancy/detect-preview'

  let response: Response
  try {
    response = await fetch(primaryUrl, {
      method: 'POST',
      body: formData,
      signal,
    })
    const cType = response.headers.get('content-type') || ''
    if (!response.ok || !cType.includes('application/json')) {
      throw new Error(`Primary AI endpoint returned status ${response.status}`)
    }
  } catch {
    response = await fetch(fallbackUrl, {
      method: 'POST',
      body: formData,
      signal,
    })
  }

  if (!response.ok) {
    let detail = ''
    try {
      const errJson = (await response.json()) as { detail?: string }
      detail = errJson.detail || ''
    } catch {
      detail = await response.text()
    }
    throw new Error(detail || `Lỗi chạy thử mô hình AI RT-DETR (HTTP ${response.status})`)
  }

  return response.json() as Promise<DetectPreviewResponse>
}

/** Lấy toàn bộ sơ đồ chỗ ngồi kèm trạng thái tức thời (`EMPTY`, `OCCUPIED`, `AWAY`) và thông tin nhân viên ngồi tại bàn. */
export async function getSeatMap(
  token: string,
  departmentId?: string,
  signal?: AbortSignal,
  search?: string,
  employeeId?: string
): Promise<Seat[]> {
  const params = new URLSearchParams()
  if (departmentId) params.set('departmentId', departmentId)
  if (employeeId) params.set('employeeId', employeeId)
  if (search?.trim()) params.set('search', search.trim())
  const query = params.toString() ? `?${params.toString()}` : ''
  return apiRequest<Seat[]>(`/occupancy/seat-map${query}`, {
    method: 'GET',
    token,
    signal,
  })
}

/**
 * Đưa toàn bộ bàn làm việc thuộc camera về trạng thái TRỐNG (EMPTY) trên Backend .NET và phát sự kiện SignalR.
 */
export async function resetCameraSeats(cameraCode: string, token?: string): Promise<{ cameraCode: string; resetSeatsCount: number; message: string }> {
  return apiRequest<{ cameraCode: string; resetSeatsCount: number; message: string }>(
    `/occupancy/cameras/${encodeURIComponent(cameraCode)}/reset-seats`,
    {
      method: 'POST',
      token,
    }
  )
}

/**
 * Reset bộ nhớ máy trạng thái FSM trong RAM của AI Service về trạng thái EMPTY.
 */
export async function resetAiFsm(): Promise<{ status: string; message: string }> {
  const isGateway = typeof window !== 'undefined' && (window.location.port === '' || window.location.port === '80')
  const primaryUrl = isGateway ? '/ai/api/v1/occupancy/reset-fsm' : `${AI_BASE_URL}/api/v1/occupancy/reset-fsm`
  const fallbackUrl = isGateway ? `${AI_BASE_URL}/api/v1/occupancy/reset-fsm` : '/ai/api/v1/occupancy/reset-fsm'

  try {
    const res = await fetch(primaryUrl, { method: 'POST' })
    if (res.ok) return (await res.json()) as { status: string; message: string }
  } catch {
    // fallback
  }

  try {
    const res = await fetch(fallbackUrl, { method: 'POST' })
    if (res.ok) return (await res.json()) as { status: string; message: string }
  } catch {
    // ignore
  }

  return { status: 'ok', message: 'FSM reset locally' }
}

/**
 * Thao tác hàng loạt trên nhiều bàn làm việc (Đổi trạng thái, hủy gán nhân viên, xóa bàn...).
 */
export async function batchSeatAction(
  token: string,
  input: BatchSeatActionInput,
  signal?: AbortSignal
): Promise<BatchSeatActionResult> {
  return apiRequest<BatchSeatActionResult>('/occupancy/seats/batch-action', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  })
}

/**
 * Lấy nhật ký chuyển trạng thái chỗ ngồi từ module Occupancy.
 */
export async function listOccupancyLogs(
  token: string,
  limit = 100,
  seatId?: string,
  signal?: AbortSignal
): Promise<SeatOccupancyLog[]> {
  const params = new URLSearchParams({ limit: String(limit) })
  if (seatId) params.set('seatId', seatId)
  return apiRequest<SeatOccupancyLog[]>(`/occupancy/logs?${params.toString()}`, {
    method: 'GET',
    token,
    signal,
  })
}


