/**
 * @file MainLayout.tsx
 * @description Khung bố cục vỏ ứng dụng (Application Shell) bao bọc tất cả các màn hình sau đăng nhập.
 *
 * Thành phần chính:
 * - **Sidebar điều hướng thích ứng**: Hỗ trợ thu gọn thành dải icon (`compact`) trên máy tính và chuyển thành ngăn kéo `<dialog>` (`navigation-drawer`) trên màn hình nhỏ (`< 1024px`).
 * - **Giám sát sức khỏe dịch vụ (`HealthPill`)**: Chủ động ping song song `/api/health` (.NET) và `/health` (Python AI) với ngưỡng chờ 6 giây để cảnh báo sớm khi mất kết nối.
 * - **Đồng hồ văn phòng & Chân trang cố định**: Cập nhật mỗi giây theo múi giờ chuẩn `Asia/Ho_Chi_Minh` (`UTC+7`).
 * - **Trợ năng (Accessibility)**: Tích hợp liên kết bỏ qua điều hướng (`skip-link`), đóng popover/tooltip bằng phím `Escape`.
 */

import { useCallback, useEffect, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { aiHealthUrl, backendHealthUrl } from '../../services/apiClient'
import { signalrService } from '../../services/signalrService'
import type { SecurityAlertEvent } from '../../services/signalrService'
import type { ProlongedAbsenceAlertEvent, WrongSeatAlertEvent } from '../../types/occupancy.types'
import { roleLabels } from '../../types/auth.types'
import type { Session } from '../../types/auth.types'
import { Icon } from './Icon'
import type { IconName } from './Icon'
import './MainLayout.css'

/** Cấu hình một mục liên kết hiển thị trên thanh điều hướng bên trái (Sidebar). */
export type NavigationLink = {
  path: string
  label: string
  icon: IconName
  description?: string
}

/** Trạng thái kết nối của từng dịch vụ phụ thuộc (Backend .NET / Python AI). */
type Health = {
  status: 'checking' | 'online' | 'offline'
  checkedAt: Date | null
}

// Bộ định dạng ngày giờ cố định theo múi giờ văn phòng Việt Nam (UTC+7)
const officeZone = 'Asia/Ho_Chi_Minh'
const timeFormat = new Intl.DateTimeFormat('vi-VN', {
  hour: '2-digit', minute: '2-digit', second: '2-digit', timeZone: officeZone,
})
const dateFormat = new Intl.DateTimeFormat('vi-VN', {
  weekday: 'long', day: '2-digit', month: '2-digit', year: 'numeric', timeZone: officeZone,
})

/**
 * Gửi yêu cầu kiểm tra trạng thái hoạt động (Health Check) tới một dịch vụ kèm cơ chế tự hủy sau 6 giây.
 * Trả về `'offline'` nếu HTTP lỗi, mạng đứt hoặc trường `status` trong JSON báo trạng thái suy giảm (`unhealthy`, `degraded`...).
 */
async function getHealth(url: string, signal: AbortSignal): Promise<Health> {
  const controller = new AbortController()
  const abort = () => controller.abort()
  signal.addEventListener('abort', abort, { once: true })
  if (signal.aborted) controller.abort()
  const timeout = window.setTimeout(abort, 6000)
  try {
    const response = await fetch(url, { signal: controller.signal, cache: 'no-store' })
    if (!response.ok) return { status: 'offline', checkedAt: new Date() }
    const body = await response.json() as { status?: string }
    const failed = ['unhealthy', 'error', 'offline', 'degraded'].includes((body.status ?? '').toLowerCase())
    return { status: failed ? 'offline' : 'online', checkedAt: new Date() }
  } catch {
    return { status: 'offline', checkedAt: new Date() }
  } finally {
    window.clearTimeout(timeout)
    signal.removeEventListener('abort', abort)
  }
}

/** Viên thuốc trạng thái hiển thị đèn báo xanh/đỏ/đang kiểm tra cho một dịch vụ. */
function HealthPill({ label, health }: { label: string; health: Health }) {
  const text = health.status === 'checking' ? 'Đang kiểm tra' : health.status === 'online' ? 'Kết nối' : 'Chưa kết nối'
  return <div className={`health-pill health-${health.status}`} title={health.checkedAt ? `${label} · Kiểm tra lúc ${timeFormat.format(health.checkedAt)} (UTC+7)` : `${label} · Chưa kiểm tra`}>
    <span className="health-dot" aria-hidden="true" />
    <span><strong>{label}</strong><span>{text}</span></span>
  </div>
}

/** Cấu trúc một mục thông báo cảnh báo thời gian thực (rời bàn, ngồi nhầm chỗ, sự cố an ninh) trên thanh Topbar. */
interface DeskNotificationItem {
  id: string
  title: string
  message: string
  time: string
  isRead: boolean
  href?: string
}

/**
 * Trung tâm thông báo thời gian thực trên thanh công cụ đầu trang:
 * lắng nghe trực tiếp SignalR (`onProlongedAbsence`, `onWrongSeat`, `onSecurityAlert`), giới hạn tối đa 20 thông báo gần nhất,
 * và tự động đóng hộp thoại khi click ra ngoài hoặc nhấn `Escape`.
 */
function Notifications() {
  const [open, setOpen] = useState(false)
  const [items, setItems] = useState<DeskNotificationItem[]>([])
  const container = useRef<HTMLDivElement>(null)
  const bell = useRef<HTMLButtonElement>(null)

  // Đăng ký lắng nghe 3 kênh cảnh báo thời gian thực từ SignalR và giữ tối đa 20 mục mới nhất
  useEffect(() => {
    const unsubAbsence = signalrService.onProlongedAbsence((event: ProlongedAbsenceAlertEvent) => {
      const durationText = event.awayDurationSeconds < 60
        ? `${event.awayDurationSeconds} giây`
        : `${Math.round(event.awayDurationSeconds / 60)} phút`
      setItems(prev => [
        {
          id: `absent-${Date.now()}-${Math.random()}`,
          title: `Bàn [${event.seatCode}] - Rời vị trí quá 10s`,
          message: `Nhân viên đã rời vị trí ${durationText} mà chưa trở lại.`,
          time: new Date().toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' }),
          isRead: false,
        },
        ...prev.slice(0, 19),
      ])
    })

    const unsubWrongSeat = signalrService.onWrongSeat((event: WrongSeatAlertEvent) => {
      setItems(prev => [
        {
          id: `wrong-${Date.now()}-${Math.random()}`,
          title: `Bàn [${event.seatCode}] - Ngồi sai vị trí`,
          message: `Phát hiện nhân viên ngồi nhầm vị trí bàn đã phân bổ.`,
          time: new Date().toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' }),
          isRead: false,
        },
        ...prev.slice(0, 19),
      ])
    })

    const unsubSecurity = signalrService.onSecurityAlert((event: SecurityAlertEvent) => {
      // Bỏ qua mức thông tin OT hợp lệ (LEVEL_1_OT) để tránh gây nhiễu trung tâm cảnh báo
      if (event.alertLevel === 'LEVEL_1_OT') {
        return
      }
      const locationPrefix = event.seatCode ? `Bàn [${event.seatCode}]` : 'Cổng / Camera an ninh'
      const titleLabel =
        event.incidentType === 'SPOOFING_ATTEMPT'
          ? 'Phát hiện giả mạo khuôn mặt'
          : event.incidentType === 'STRANGER_GATE_CHECKIN'
            ? 'Người lạ quét mặt tại Kiosk'
            : event.incidentType === 'STRANGER_AT_UNCHECKED_DESK'
              ? 'Người lạ ngồi bàn chưa check-in'
              : event.incidentType === 'UNREGISTERED_AFTER_HOURS_PRESENCE'
                ? 'Hiện diện ngoài giờ không phép'
                : event.incidentType === 'PROLONGED_ABSENCE'
                  ? 'Rời chỗ quá thời gian'
                  : 'Cảnh báo đột nhập an ninh'

      setItems(prev => [
        {
          id: `sec-${Date.now()}-${Math.random()}`,
          title: `${locationPrefix} - ${titleLabel}`,
          message: event.actionSummary || 'Phát hiện sự cố an ninh cần kiểm tra.',
          time: new Date().toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' }),
          isRead: false,
          href: '#/security/soc',
        },
        ...prev.slice(0, 19),
      ])
    })

    return () => {
      unsubAbsence()
      unsubWrongSeat()
      unsubSecurity()
    }
  }, [])

  // Đóng panel thông báo khi bấm ra ngoài hoặc nhấn phím Escape
  useEffect(() => {
    if (!open) return
    const closeOnOutside = (event: MouseEvent) => {
      if (!container.current?.contains(event.target as Node)) setOpen(false)
    }
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        setOpen(false)
        bell.current?.focus()
      }
    }
    document.addEventListener('mousedown', closeOnOutside)
    document.addEventListener('keydown', closeOnEscape)
    return () => {
      document.removeEventListener('mousedown', closeOnOutside)
      document.removeEventListener('keydown', closeOnEscape)
    }
  }, [open])

  const markAllAsRead = () => {
    setItems(prev => prev.map(item => ({ ...item, isRead: true })))
  }

  const unreadCount = items.filter(x => !x.isRead).length

  return (
    <div className="shell-notifications" ref={container}>
      <button
        ref={bell}
        className="notification-button"
        onClick={() => {
          setOpen(value => !value)
          if (!open && unreadCount > 0) markAllAsRead()
        }}
        aria-label={`Thông báo, ${unreadCount} cảnh báo bàn làm việc chưa đọc`}
        aria-expanded={open}
        aria-controls="notifications-panel"
      >
        <Icon name="bell" size={22} />
        <span className="notification-count" aria-hidden="true">{unreadCount > 9 ? '9+' : unreadCount}</span>
      </button>
      {open && (
        <section id="notifications-panel" className="notifications-panel" aria-label="Thông báo bàn làm việc">
          <div className="notifications-heading">
            <h2>Cảnh báo bàn làm việc</h2>
            {items.length > 0 ? (
              <button type="button" className="notifications-clear-btn" onClick={() => setItems([])}>
                Xóa tất cả
              </button>
            ) : (
              <span>0 chưa đọc</span>
            )}
          </div>
          {items.length === 0 ? (
            <div className="notifications-empty">
              <Icon name="bell" size={28} />
              <strong>Chưa có cảnh báo bàn làm việc</strong>
              <p>Hệ thống tự động hiển thị thông báo khi có người rời chỗ quá 10s, ngồi nhầm bàn hoặc ngoài giờ chưa đăng ký OT.</p>
            </div>
          ) : (
            <div className="notifications-list">
              {items.map(item => (
                <div
                  key={item.id}
                  className={`notification-item ${item.isRead ? '' : 'unread'}`}
                  style={item.href ? { cursor: 'pointer' } : undefined}
                  onClick={() => {
                    if (item.href) {
                      window.location.hash = item.href
                      setOpen(false)
                    }
                  }}
                >
                  <div className="notification-item-header">
                    <span>{item.title}</span>
                    <span className="notification-item-time">{item.time}</span>
                  </div>
                  <div className="notification-item-body">{item.message}</div>
                </div>
              ))}
            </div>
          )}
          <p className="notifications-footnote">Cảnh báo bàn làm việc cũng được tự động gửi qua Gmail cá nhân của nhân viên.</p>
        </section>
      )}
    </div>
  )
}

/** Khung vỏ giao diện chính bao gồm Sidebar, Topbar, Health Check, Đồng hồ và vùng nội dung trang. */
export function MainLayout({ session, links, path, onLogout, children }: {
  session: Session
  links: readonly NavigationLink[]
  path: string
  onLogout: () => void
  children: ReactNode
}) {
  // Trạng thái thu gọn sidebar desktop và quản lý tooltip khi nhấn Escape
  const [compact, setCompact] = useState(false)
  const [dismissedTooltip, setDismissedTooltip] = useState<string | null>(null)
  // Đồng hồ văn phòng và trạng thái kết nối của 2 dịch vụ cốt lõi
  const [now, setNow] = useState(() => new Date())
  const [backend, setBackend] = useState<Health>({ status: 'checking', checkedAt: null })
  const [ai, setAi] = useState<Health>({ status: 'checking', checkedAt: null })
  const [checking, setChecking] = useState(true)
  const healthController = useRef<AbortController | null>(null)
  const drawer = useRef<HTMLDialogElement>(null)
  const current = links.find(link => link.path === path)

  // Kiểm tra đồng thời cả Backend .NET và Python AI; hủy lượt kiểm tra cũ nếu người dùng bấm làm mới liên tiếp
  const checkServices = useCallback(async () => {
    healthController.current?.abort()
    const controller = new AbortController()
    healthController.current = controller
    setChecking(true)
    setBackend(previous => ({ ...previous, status: 'checking' }))
    setAi(previous => ({ ...previous, status: 'checking' }))
    await Promise.allSettled([
      getHealth(backendHealthUrl, controller.signal).then(result => {
        if (!controller.signal.aborted) setBackend(result)
      }),
      getHealth(aiHealthUrl, controller.signal).then(result => {
        if (!controller.signal.aborted) setAi(result)
      }),
    ])
    if (!controller.signal.aborted) setChecking(false)
  }, [])

  // Chạy kiểm tra sức khỏe dịch vụ ngay khi mở ứng dụng và hủy nếu unmount
  useEffect(() => {
    const lifetime = new AbortController()
    queueMicrotask(() => {
      if (!lifetime.signal.aborted) void checkServices()
    })
    return () => {
      lifetime.abort()
      healthController.current?.abort()
    }
  }, [checkServices])

  // Cập nhật đồng hồ thời gian thực mỗi giây
  useEffect(() => {
    const timer = window.setInterval(() => setNow(new Date()), 1000)
    return () => window.clearInterval(timer)
  }, [])

  // Tự động đóng ngăn kéo điều hướng mobile mỗi khi chuyển trang
  useEffect(() => {
    drawer.current?.close()
  }, [path])

  // Đóng ngăn kéo mobile nếu người dùng phóng to cửa sổ sang kích thước desktop (>= 1024px)
  useEffect(() => {
    const desktop = window.matchMedia('(min-width: 1024px)')
    const closeOnDesktop = () => {
      if (desktop.matches) drawer.current?.close()
    }
    desktop.addEventListener('change', closeOnDesktop)
    return () => desktop.removeEventListener('change', closeOnDesktop)
  }, [])

  // Dùng chung nội dung thanh điều hướng cho cả Sidebar desktop và `<dialog>` ngăn kéo trên mobile
  const sidebarContent = (mobile = false) => <>
    <div className="shell-brand-row">
      <a href="#/dashboard" className="shell-brand" aria-label="Smart Office · Tổng quan" title="Smart Office · Tổng quan" onClick={() => drawer.current?.close()}>
        <span className="shell-brand-mark"><img src="/app-icon.png" alt="" width={32} height={32} /></span>
        <span className="shell-brand-copy">Smart Office<small>AIoT WORKSPACE</small></span>
      </a>
      {mobile ? <button className="sidebar-toggle" onClick={() => drawer.current?.close()} aria-label="Đóng điều hướng"><Icon name="close" /></button>
        : <button className="sidebar-toggle" onClick={() => setCompact(value => !value)} aria-label={compact ? 'Mở rộng điều hướng' : 'Thu gọn điều hướng'} title={compact ? 'Mở rộng điều hướng' : 'Thu gọn điều hướng'} aria-expanded={!compact} aria-controls="desktop-navigation"><Icon name={compact ? 'expand' : 'collapse'} size={18} /></button>}
    </div>
    <p className="shell-nav-caption">KHÔNG GIAN LÀM VIỆC</p>
    <nav id={mobile ? 'mobile-navigation' : 'desktop-navigation'} className="shell-navigation" aria-label={mobile ? 'Điều hướng trên điện thoại' : 'Điều hướng chính'}>
      {links.map(link => <a
        key={link.path}
        href={`#${link.path}`}
        aria-label={link.label}
        aria-current={path === link.path ? 'page' : undefined}
        data-tooltip-dismissed={dismissedTooltip === link.path}
        onClick={() => drawer.current?.close()}
        onFocus={() => setDismissedTooltip(null)}
        onMouseEnter={() => setDismissedTooltip(null)}
        onKeyDown={event => { if (event.key === 'Escape') setDismissedTooltip(link.path) }}
      >
        <Icon name={link.icon} size={20} />
        <span className="shell-nav-label">{link.label}</span>
        <span className="shell-nav-tooltip" aria-hidden="true">{link.label}</span>
      </a>)}
    </nav>
    <div className="sidebar-note"><Icon name="office" size={20} /><p>Văn phòng thông minh<small>Quản lý tập trung. Kết nối hiệu quả.</small></p></div>
    <div className="shell-account">
      <div className="shell-avatar" aria-hidden="true" title={`${session.user.fullName} · ${roleLabels[session.user.role]}`}>{session.user.fullName.trim().slice(0, 1).toUpperCase() || 'S'}</div>
      <div className="shell-account-copy"><strong>{session.user.fullName}</strong><small>{roleLabels[session.user.role]}</small></div>
      <button onClick={onLogout} className="sidebar-toggle" aria-label="Đăng xuất" title="Đăng xuất"><Icon name="logout" /></button>
    </div>
  </>

  return <div className={`workspace-shell${compact ? ' workspace-compact' : ''}`}>
    <a className="skip-link" href="#main-content" onClick={event => {
      event.preventDefault()
      const main = document.getElementById('main-content')
      main?.focus()
      main?.scrollIntoView({ block: 'start' })
    }}>Chuyển đến nội dung chính</a>
    <aside className="workspace-sidebar">{sidebarContent()}</aside>
    <dialog ref={drawer} className="navigation-drawer" aria-label="Điều hướng ứng dụng"><div>{sidebarContent(true)}</div></dialog>
    <div className="workspace-main">
      <header className="workspace-topbar">
        <div className="topbar-leading">
          <button className="button button-secondary mobile-menu-button" onClick={() => drawer.current?.showModal()} aria-label="Mở điều hướng"><Icon name="menu" /></button>
          <div className={`shell-breadcrumb${path === '/dashboard' || path === '/reports/monthly' || path === '/admin/users' ? ' dashboard-page-label' : ''}`}><span>{path === '/admin/users' ? 'Thiết lập' : 'Không gian làm việc'}</span><span aria-hidden="true">/</span><strong key={path}>{path === '/reports/monthly' ? 'Báo cáo' : path === '/admin/users' ? 'Tài khoản' : current?.label ?? 'Trang ứng dụng'}</strong></div>
        </div>
        <div className="topbar-utilities">
          <div className="service-health" aria-label="Trạng thái kết nối dịch vụ" aria-live="polite">
            <div className="health-pill-group"><HealthPill label="Backend" health={backend} /><HealthPill label="AI Service" health={ai} />
              <button className="health-refresh" onClick={() => void checkServices()} disabled={checking} aria-label="Kiểm tra lại kết nối dịch vụ" title="Kiểm tra lại kết nối"><Icon name="refresh" size={18} /></button>
            </div>
            <small title="Thời điểm kiểm tra kết nối gần nhất · Giờ Việt Nam (UTC+7)">{checking ? 'Đang kiểm tra…' : `Kiểm tra ${backend.checkedAt ? timeFormat.format(backend.checkedAt) : '—'}`}</small>
          </div>
          <div className="office-clock" aria-label="Đồng hồ văn phòng, giờ Việt Nam"><Icon name="clock" size={16} /><time dateTime={now.toISOString()}>{timeFormat.format(now)}</time><small>UTC+7</small></div>
          <Notifications key={path} />
        </div>
      </header>
      <main className="workspace-content" id="main-content" tabIndex={-1}>{children}</main>
      <footer className="workspace-footer"><span>Smart Office AIoT <span aria-hidden="true">·</span> Văn phòng kết nối</span><span>{dateFormat.format(now)}</span></footer>
    </div>
  </div>
}
