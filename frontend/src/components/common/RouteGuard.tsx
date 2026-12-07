/**
 * @file RouteGuard.tsx
 * @description Chốt chặn phân quyền hiển thị ở tầng giao diện (Client-side RBAC Guard).
 *
 * Kiểm tra hai điều kiện trước khi render nội dung trang con:
 * 1. Vai trò hiện tại của người dùng (`session.user.role`) phải nằm trong danh sách `allowedRoles` của tuyến đường.
 * 2. Riêng vai trò Trưởng phòng (`DEPT_LEAD`) bắt buộc phải có `departmentId` hợp lệ để giới hạn phạm vi dữ liệu phòng ban.
 * (Lưu ý: Quyền truy cập dữ liệu thực tế vẫn được Backend .NET xác thực độc lập qua JWT Claims).
 */

import type { ReactNode } from 'react'
import type { Role, Session } from '../../types/auth.types'

/** Bao bọc trang con và chặn hiển thị nếu tài khoản không đủ quyền hoặc thiếu phạm vi phòng ban. */
export function RouteGuard({ session, allowedRoles, children }: {
  session: Session
  allowedRoles: readonly Role[]
  children: ReactNode
}) {
  // 1. Kiểm tra vai trò người dùng có nằm trong danh sách được phép của route hay không
  if (!allowedRoles.includes(session.user.role)) {
    return <section className="panel access-message" role="alert">
      <p className="eyebrow">QUYỀN TRUY CẬP</p>
      <h1>Bạn chưa được cấp quyền xem trang này</h1>
      <p className="muted">Liên hệ quản trị viên nếu bạn cần truy cập chức năng này.</p>
      <a className="button button-primary" href="#/dashboard">Về tổng quan</a>
    </section>
  }
  // 2. Trưởng phòng (DEPT_LEAD) bắt buộc phải gắn với một phòng ban cụ thể
  if (session.user.role === 'DEPT_LEAD' && !session.user.departmentId) {
    return <section className="panel access-message" role="alert">
      <p className="eyebrow">PHẠM VI DỮ LIỆU</p>
      <h1>Tài khoản chưa được gán phòng ban</h1>
      <p className="muted">Liên hệ quản trị viên để cấu hình phòng ban trước khi xem số liệu.</p>
    </section>
  }
  return children
}
