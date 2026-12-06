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

/**
 * Đọc và xác thực phiên đăng nhập hiện hành từ `sessionStorage`.
 * Nếu dữ liệu bị hỏng, thiếu trường bắt buộc hoặc đã quá hạn `expiresAt`, khóa lưu trữ sẽ bị dọn sạch và trả về `null`.
 */
export function readSession(): Session | null {
  try {
    const raw = sessionStorage.getItem(sessionKey)
    if (!raw) return null
    const value = JSON.parse(raw) as Session
    if (typeof value.accessToken === 'string' && value.accessToken && value.user?.isActive
      && roles.includes(value.user.role) && typeof value.user.id === 'string'
      && typeof value.user.username === 'string' && typeof value.user.fullName === 'string'
      && Number.isFinite(value.expiresAt) && value.expiresAt > Date.now()) {
      return value
    }
    sessionStorage.removeItem(sessionKey)
  } catch { /* Storage may be unavailable. The current session can stay in memory. */ }
  return null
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
