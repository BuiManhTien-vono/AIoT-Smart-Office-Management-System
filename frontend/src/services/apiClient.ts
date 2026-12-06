/**
 * @file apiClient.ts
 * @description Bộ khung gọi HTTP API trung tâm (Central HTTP Client) của Frontend Smart Office.
 *
 * Trách nhiệm chính:
 * - Chuẩn hóa địa chỉ gốc Backend .NET (`apiBase`) và dịch vụ Python AI (`aiHealthUrl`) từ biến môi trường Vite.
 * - Tự động đính kèm JWT `Authorization: Bearer <token>` và `Content-Type: application/json` cho các payload chuỗi.
 * - Áp đặt ngưỡng thời gian chờ mặc định 15 giây (`AbortSignal.timeout(15_000)`) kết hợp với `AbortSignal` từ React hook để hủy request an toàn khi chuyển trang.
 * - Phát sự kiện toàn cục `smart-office:unauthorized` khi nhận mã `HTTP 401`, giúp `App.tsx` tự động đăng xuất phiên hết hạn.
 * - Bóc tách thông điệp lỗi có cấu trúc từ ASP.NET Core (`ProblemDetails`, dictionary validation `errors`, `message`, `detail`).
 */

/** Tùy chọn mở rộng từ `RequestInit` chuẩn của Fetch API, bổ sung trường `token` JWT. */
export type ApiOptions = RequestInit & { token?: string }

// Chuẩn hóa URL gốc: loại bỏ dấu gạch chéo dư ở cuối và hậu tố `/api/v1` nếu cấu hình lặp để tránh nhân đôi đường dẫn
const configuredBase = (import.meta.env.VITE_BACKEND_API_URL || 'http://localhost:5155').replace(/\/+$/, '')
const backendBase = configuredBase.replace(/\/api\/v1$/i, '')

/** Tiền tố gốc cho toàn bộ REST API nghiệp vụ phiên bản v1 của Backend .NET. */
export const apiBase = `${backendBase}/api/v1`
/** Endpoint kiểm tra trạng thái sống (Health Check) của Backend .NET. */
export const backendHealthUrl = `${backendBase}/api/health`
/** Endpoint kiểm tra trạng thái sống (Health Check) của dịch vụ Python AI (FastAPI). */
export const aiHealthUrl = `${(import.meta.env.VITE_AI_SERVICE_URL || 'http://localhost:8000').replace(/\/+$/, '')}/health`
/** Tên sự kiện DOM tùy chỉnh phát ra khi Backend từ chối token (HTTP 401). */
export const unauthorizedEvent = 'smart-office:unauthorized'

/**
 * Lớp ngoại lệ chuẩn hóa cho mọi lỗi tầng giao tiếp HTTP API.
 * Lưu giữ mã trạng thái HTTP (`status`, bằng `0` nếu đứt mạng/timeout) và mã lỗi nghiệp vụ (`code`).
 */
export class ApiError extends Error {
  readonly status: number
  readonly code?: string

  constructor(message: string, status: number, code?: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
  }
}

/**
 * Thực thi lời gọi `fetch` cấp thấp tới Backend API kèm cơ chế timeout, đính kèm JWT và chuẩn hóa lỗi.
 * Dùng trực tiếp hàm này khi cần đọc luồng nhị phân (`Blob`, tải CSV) hoặc gửi `FormData` đa phần.
 *
 * @param path Đường dẫn tương đối sau `/api/v1` (ví dụ: `'biometrics/employees'`).
 * @param options Cấu hình HTTP method, headers, body, JWT `token` và `signal` hủy request.
 * @returns Đối tượng `Response` gốc khi HTTP status nằm trong dải thành công (2xx).
 * @throws {ApiError} Khi quá hạn 15 giây, mất kết nối mạng, hoặc server trả về mã lỗi 4xx/5xx.
 */
export async function apiFetch(path: string, options: ApiOptions = {}): Promise<Response> {
  const { token, signal, ...requestOptions } = options
  const headers = new Headers(options.headers)
  if (token) headers.set('Authorization', `Bearer ${token}`)
  // Chỉ tự động gán Content-Type JSON khi body là chuỗi; với FormData trình duyệt sẽ tự sinh multipart boundary
  if (typeof options.body === 'string' && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json')
  }
  const timeout = AbortSignal.timeout(15_000)
  let response: Response
  try {
    response = await fetch(`${apiBase}/${path.replace(/^\/+/, '')}`, {
      ...requestOptions,
      headers,
      // Gộp tín hiệu hủy chủ động từ component unmount và bộ đếm quá hạn 15 giây
      signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    })
  } catch (error) {
    // Nếu component chủ động hủy request (chuyển tab/đóng modal), giữ nguyên AbortError để caller bỏ qua êm thấm
    if (signal?.aborted) throw error
    throw new ApiError(timeout.aborted
      ? 'Dịch vụ phản hồi quá lâu. Vui lòng thử lại.'
      : 'Không kết nối được dịch vụ. Kiểm tra kết nối rồi thử lại.', 0)
  }
  if (!response.ok) {
    const detail = await response.json().catch(() => null) as Record<string, unknown> | null
    signal?.throwIfAborted()
    // Thông báo toàn ứng dụng khi token hết hạn hoặc không hợp lệ để xóa phiên hiện hành
    if (response.status === 401 && token) {
      window.dispatchEvent(new CustomEvent(unauthorizedEvent, { detail: { token } }))
    }

    // Thử trích xuất thông điệp lỗi dễ đọc theo thứ tự ưu tiên của Backend .NET (Custom DTO -> ProblemDetails -> ModelState Errors)
    let message: string | undefined
    if (typeof detail?.message === 'string' && detail.message.trim()) {
      message = detail.message.trim()
    } else if (typeof detail?.detail === 'string' && detail.detail.trim()) {
      message = detail.detail.trim()
    } else if (detail?.errors) {
      if (typeof detail.errors === 'object' && !Array.isArray(detail.errors)) {
        const errorEntries = Object.entries(detail.errors as Record<string, unknown>)
          .map(([key, val]) => {
            const valStr = Array.isArray(val) ? val.join(', ') : String(val)
            return `${key}: ${valStr}`
          })
          .filter(Boolean)
        if (errorEntries.length > 0) {
          message = errorEntries.join('; ')
        }
      } else if (Array.isArray(detail.errors)) {
        message = (detail.errors as unknown[]).join(', ')
      }
    } else if (typeof detail?.title === 'string' && detail.title.trim()) {
      message = detail.title.trim()
    }

    const code = typeof detail?.code === 'string' ? detail.code : undefined
    throw new ApiError(message || `Yêu cầu không thành công (mã ${response.status}).`, response.status, code)
  }
  return response
}

/**
 * Gọi REST API và tự động giải mã kết quả JSON sang kiểu dữ liệu tĩnh `T`.
 * Xử lý an toàn các phản hồi rỗng (`HTTP 204 No Content` hoặc `content-length: 0`) khi xóa/cập nhật bản ghi.
 *
 * @template T Kiểu dữ liệu DTO kỳ vọng từ Backend.
 * @param path Đường dẫn tương đối sau `/api/v1`.
 * @param options Tùy chọn request kèm `token` và `signal`.
 */
export async function apiRequest<T>(path: string, options: ApiOptions = {}): Promise<T> {
  const response = await apiFetch(path, options)
  if (response.status === 204 || response.headers.get('content-length') === '0') {
    return undefined as unknown as T
  }
  return response.json() as Promise<T>
}
