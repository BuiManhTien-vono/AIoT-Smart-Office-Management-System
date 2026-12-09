/**
 * @file sessionStore.ts
 * @description Tiện ích lưu trữ và khôi phục phiên đăng nhập người dùng trong `sessionStorage` của trình duyệt.
 *
 * Thiết kế an toàn:
 * - Dùng `sessionStorage` thay vì `localStorage` để cô lập phiên theo từng tab trình duyệt (thuận tiện khi test song song nhiều vai trò RBAC).
 * - Kiểm tra chặt chẽ cấu trúc dữ liệu, trạng thái kích hoạt (`isActive`), danh mục vai trò hợp lệ (`roles`) và hạn sử dụng (`expiresAt`) trước khi chấp nhận phiên.
 * - Bọc `try/catch` để không làm sập ứng dụng trên trình duyệt chặn lưu trữ (chế độ ẩn danh nghiêm ngặt hoặc iframe bị giới hạn).
 */

import { roles } from '../types/auth.types'
import type { Session } from '../types/auth.types'

/** Khóa định danh lưu phiên đăng nhập có đánh phiên bản schema (`v1`). */
const sessionKey = 'smart-office.session.v1'
const handoffPrefix = 'smart-office.kiosk-handoff.'
const handoffTtlMs = 15_000

/**
 * Đọc và xác thực phiên đăng nhập hiện hành từ `sessionStorage`.
 * Nếu dữ liệu bị hỏng, thiếu trường bắt buộc hoặc đã quá hạn `expiresAt`, khóa lưu trữ sẽ bị dọn sạch và trả về `null`.
 */
export function readSession(): Session | null {
  try {
    const raw = sessionStorage.getItem(sessionKey)
    if (!raw) return null
    const value = JSON.parse(raw) as Session
    if (isValidSession(value)) {
      return value
    }
    sessionStorage.removeItem(sessionKey)
  } catch { /* Storage may be unavailable. The current session can stay in memory. */ }
  return null
}

function isValidSession(value: Session | null | undefined): value is Session {
  return Boolean(
    value &&
    typeof value.accessToken === 'string' && value.accessToken &&
    value.user?.isActive &&
    roles.includes(value.user.role) &&
    typeof value.user.id === 'string' &&
    typeof value.user.username === 'string' &&
    typeof value.user.fullName === 'string' &&
    Number.isFinite(value.expiresAt) &&
    value.expiresAt > Date.now()
  )
}

/**
 * Ghi mới hoặc xóa bỏ phiên đăng nhập trong `sessionStorage`.
 *
 * @param session Đối tượng phiên hợp lệ cần lưu, hoặc `null` khi người dùng đăng xuất / phiên hết hạn.
 */
export function saveSession(session: Session | null) {
  try {
    if (session) sessionStorage.setItem(sessionKey, JSON.stringify(session))
    else sessionStorage.removeItem(sessionKey)
  } catch { /* An unavailable storage must not block login or logout. */ }
}

/**
 * Tạo gói chuyển giao phiên dùng một lần (one-time handoff, TTL 15s) trong `localStorage`
 * để tab Kiosk mới mở tự động nhận diện phiên đăng nhập mà vẫn giữ nguyên cơ chế cô lập `sessionStorage`.
 */
export function createSessionHandoff(session: Session): string | null {
  try {
    const nonce = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`
    const payload = {
      session,
      expiresAt: Date.now() + handoffTtlMs,
    }
    localStorage.setItem(`${handoffPrefix}${nonce}`, JSON.stringify(payload))
    return nonce
  } catch {
    return null
  }
}

/**
 * Đọc và xóa ngay gói chuyển giao phiên từ `localStorage`, lưu vào `sessionStorage` của tab hiện tại.
 */
export function consumeSessionHandoff(nonce: string): Session | null {
  if (!nonce) return null
  const key = `${handoffPrefix}${nonce}`
  try {
    const raw = localStorage.getItem(key)
    localStorage.removeItem(key)
    if (!raw) return null
    const parsed = JSON.parse(raw) as { session?: Session; expiresAt?: number }
    if (!parsed.expiresAt || parsed.expiresAt < Date.now()) return null
    if (isValidSession(parsed.session)) {
      saveSession(parsed.session)
      return parsed.session
    }
  } catch {
    try { localStorage.removeItem(key) } catch { /* ignore */ }
  }
  return null
}

/**
 * Mở trang Kiosk Chấm công độc lập (`#/kiosk`) ở tab mới hoặc cửa sổ nổi (popup).
 */
export function openKioskWindow(session: Session | null, options?: { popup?: boolean; cameraId?: string }): Window | null {
  const params = new URLSearchParams()
  if (session) {
    const nonce = createSessionHandoff(session)
    if (nonce) params.set('handoff', nonce)
  }
  if (options?.cameraId) {
    params.set('camera', options.cameraId)
  }
  const query = params.toString()
  const baseUrl = `${window.location.origin}${window.location.pathname}`
  const targetUrl = `${baseUrl}#/kiosk${query ? `?${query}` : ''}`

  if (options?.popup) {
    return window.open(
      targetUrl,
      'smart-office-kiosk-popup',
      'width=560,height=820,menubar=no,toolbar=no,location=no,status=no,resizable=yes,scrollbars=yes'
    )
  }
  return window.open(targetUrl, '_blank')
}
