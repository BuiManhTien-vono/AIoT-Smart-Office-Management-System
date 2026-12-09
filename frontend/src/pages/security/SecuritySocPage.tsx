import {
  ArrowClockwise,
  CalendarBlank,
  CheckCircle,
  Clock,
  Eye,
  FilmStrip,
  MagnifyingGlassPlus,
  PaperPlaneTilt,
  Plus,
  ShieldCheck,
  ShieldWarning,
  SpeakerHigh,
  SpeakerSlash,
  Trash,
  VideoCamera,
  WarningCircle,
  X,
} from '@phosphor-icons/react'
import { useCallback, useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { listEmployees } from '../../services/biometricsService'
import { listCameras } from '../../services/occupancyService'
import type { Employee } from '../../types/biometrics.types'
import type { Camera } from '../../types/occupancy.types'
import {
  createOtRegistration,
  createPublicHoliday,
  deletePublicHoliday,
  formatMediaUrl,
  getIncidentSnapshotFallbackUrl,
  getNightGuardStatus,
  listOtRegistrations,
  listPublicHolidays,
  listSecurityIncidents,
  resolveSecurityIncident,
  updateOtApprovalStatus,
} from '../../services/securityService'
import { signalrService } from '../../services/signalrService'
import type { Session } from '../../types/auth.types'
import type {
  AlertLevel,
  IncidentSeverity,
  NightGuardStatus,
  OtRegistration,
  PublicHoliday,
  SecurityIncident,
} from '../../types/security.types'
import './security-soc.css'

const DEFAULT_ACK_NOTE =
  'Đã kiểm tra hiện trường: Nhân sự hợp lệ hoặc sự vụ đã được đội an ninh lập biên bản xác minh.'
const DEFAULT_FALSE_ALARM_NOTE =
  'Báo động nhầm: Hình ảnh nhận diện sai hoặc góc quét camera nhiễu ngoài giờ.'

const QUICK_ACK_TAGS = [
  'Đã cử bảo vệ kiểm tra hiện trường',
  'Nhân sự làm việc có xác nhận quản lý',
  'Đã nhắc nhở nhân viên check-in tại Kiosk',
  'Đã lập biên bản xử lý sự cố ban đêm',
]

const QUICK_FALSE_ALARM_TAGS = [
  'Nhân viên đã đăng ký OT bổ sung',
  'Góc camera ngược sáng / bóng đổ gây nhận diện nhầm',
  'Bảo vệ / lao công trực vệ sinh theo lịch',
  'Đang trong thời gian thử nghiệm hệ thống',
]

function normalizeCameraPreviewUrl(source?: string | null): string | null {
  if (!source) return null
  const s = source.trim()
  if (!/^https?:\/\//i.test(s)) return null
  if (/^https?:\/\/[^/]+:(8080|4747)\/?$/i.test(s)) {
    return s.replace(/\/?$/, '/video')
  }
  return s
}

function formatAwayDurationVi(totalSeconds?: number | null): string {
  if (!totalSeconds || totalSeconds <= 0) return '0 giây'
  const hours = Math.floor(totalSeconds / 3600)
  const minutes = Math.floor((totalSeconds % 3600) / 60)
  const seconds = Math.floor(totalSeconds % 60)
  if (hours > 0) return `${hours} giờ ${minutes} phút ${seconds} giây`
  if (minutes > 0) return `${minutes} phút ${seconds} giây`
  return `${seconds} giây`
}

function playSecurityAlarm(level: string): void {
  if (typeof window === 'undefined' || level === 'LEVEL_1_OT') return
  const AudioCtx =
    window.AudioContext ||
    (window as unknown as { webkitAudioContext?: typeof AudioContext }).webkitAudioContext
  if (!AudioCtx) return

  try {
    const ctx = new AudioCtx()
    const isCritical = level === 'LEVEL_3_BREACH' || level === 'SPOOFING_ATTEMPT'
    const freqs = isCritical ? [880, 660, 880] : [540, 540]
    const now = ctx.currentTime
    freqs.forEach((freq, idx) => {
      const osc = ctx.createOscillator()
      const gain = ctx.createGain()
      osc.type = isCritical ? 'sawtooth' : 'triangle'
      osc.frequency.setValueAtTime(freq, now + idx * 0.22)
      gain.gain.setValueAtTime(isCritical ? 0.14 : 0.1, now + idx * 0.22)
      gain.gain.exponentialRampToValueAtTime(0.001, now + idx * 0.22 + 0.18)
      osc.connect(gain)
      gain.connect(ctx.destination)
      osc.start(now + idx * 0.22)
      osc.stop(now + idx * 0.22 + 0.19)
    })
    window.setTimeout(() => {
      void ctx.close().catch(() => undefined)
    }, freqs.length * 240 + 250)
  } catch {
    // Trình duyệt chưa có user interaction cho Web Audio
  }
}

export function SecuritySocPage({ session }: { session: Session }) {
  const [activeTab, setActiveTab] = useState<'incidents' | 'ot' | 'holidays'>('incidents')
  const [tabSlideDir, setTabSlideDir] = useState<'subtab-slide-right' | 'subtab-slide-left'>('subtab-slide-right')

  const handleTabChange = (nextTab: 'incidents' | 'ot' | 'holidays') => {
    if (nextTab === activeTab) return
    const order = ['incidents', 'ot', 'holidays'] as const
    setTabSlideDir(order.indexOf(nextTab) >= order.indexOf(activeTab) ? 'subtab-slide-right' : 'subtab-slide-left')
    setActiveTab(nextTab)
  }
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  // Dữ liệu
  const [nightGuard, setNightGuard] = useState<NightGuardStatus | null>(null)
  const [incidents, setIncidents] = useState<SecurityIncident[]>([])
  const [otList, setOtList] = useState<OtRegistration[]>([])
  const [holidays, setHolidays] = useState<PublicHoliday[]>([])
  const [cameras, setCameras] = useState<Camera[]>([])
  const [employees, setEmployees] = useState<Array<{ id: string; fullName: string; employeeCode: string }>>([])

  // Bộ lọc Sự cố
  const [ticketStatusFilter, setTicketStatusFilter] = useState<string>('ALL')
  const [alertLevelFilter, setAlertLevelFilter] = useState<string>('ALL')
  const [incidentTypeFilter, setIncidentTypeFilter] = useState<string>('ALL')

  // Âm thanh cảnh báo, Video Wall & Spotlight khẩn cấp
  const [soundMuted, setSoundMuted] = useState<boolean>(false)
  const soundMutedRef = useRef<boolean>(false)
  const [showVideoWall, setShowVideoWall] = useState<boolean>(false)
  const [spotlightAlert, setSpotlightAlert] = useState<{
    id: string
    incidentId?: string
    cameraId?: string
    seatCode?: string
    alertLevel: string
    incidentType?: string
    message: string
    timestamp: Date
  } | null>(null)

  // Real-time Toast cảnh báo
  const [realtimeToast, setRealtimeToast] = useState<{
    id: string
    message: string
    timestamp: Date
    incidentType?: string
    seatCode?: string
  } | null>(null)

  // Form thêm ngày lễ
  const [holidayDate, setHolidayDate] = useState<string>(new Date().toISOString().slice(0, 10))
  const [holidayName, setHolidayName] = useState<string>('')
  const [holidayRecurring, setHolidayRecurring] = useState<boolean>(false)
  const [holidayNote, setHolidayNote] = useState<string>('')
  const [submittingHoliday, setSubmittingHoliday] = useState<boolean>(false)

  // Bộ lọc OT
  const todayStr = new Date().toISOString().slice(0, 10)
  const [otDateFilter, setOtDateFilter] = useState<string>(todayStr)
  const [otStatusFilter, setOtStatusFilter] = useState<string>('ALL')

  // Dialog Xử lý Ticket
  const [resolvingIncident, setResolvingIncident] = useState<SecurityIncident | null>(null)
  const [resolveType, setResolveType] = useState<'ACKNOWLEDGED' | 'FALSE_ALARM'>('ACKNOWLEDGED')
  const [resolutionNote, setResolutionNote] = useState('')
  const [submittingResolve, setSubmittingResolve] = useState(false)

  // Lightbox xem ảnh Snapshot & Video bằng chứng 10s
  const [lightboxData, setLightboxData] = useState<{
    snapshotUrl: string
    videoUrl?: string | null
    incidentId: string
    mode: 'image' | 'video'
  } | null>(null)

  const openLightbox = (
    url: string,
    incidentId: string,
    videoUrl?: string | null,
    mode: 'image' | 'video' = 'image'
  ) => {
    setLightboxData({ snapshotUrl: url, videoUrl, incidentId, mode })
  }

  const closeLightbox = () => {
    setLightboxData(null)
  }

  // Dialog Đăng ký OT
  const [showOtModal, setShowOtModal] = useState(false)
  const [otEmployeeId, setOtEmployeeId] = useState('')
  const [otDate, setOtDate] = useState(todayStr)
  const [otStartTime, setOtStartTime] = useState('18:00')
  const [otEndTime, setOtEndTime] = useState('21:30')
  const [otProjectName, setOtProjectName] = useState('')
  const [otReason, setOtReason] = useState('')
  const [submittingOt, setSubmittingOt] = useState(false)

  const token = session.accessToken

  // Tính số giờ làm thêm dự kiến
  const calculatedHours = (() => {
    const [sh, sm] = otStartTime.split(':').map(Number)
    const [eh, em] = otEndTime.split(':').map(Number)
    if (sh === undefined || sm === undefined || eh === undefined || em === undefined) return 0
    let diff = (eh * 60 + em) - (sh * 60 + sm)
    if (diff <= 0) diff += 24 * 60
    return Math.round((diff / 60) * 10) / 10
  })()

  // Tải trạng thái trực đêm
  const loadNightGuard = useCallback(async () => {
    try {
      const res = await getNightGuardStatus(token)
      setNightGuard(res)
    } catch (err: unknown) {
      console.warn('Không thể lấy trạng thái Night Guard:', err)
    }
  }, [token])

  // Tải danh sách sự cố
  const loadIncidents = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const data = await listSecurityIncidents(token, {
        ticketStatus: ticketStatusFilter,
        alertLevel: alertLevelFilter,
        incidentType: incidentTypeFilter,
      })
      setIncidents(data)
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Lỗi nạp danh sách sự cố an ninh.')
    } finally {
      setLoading(false)
    }
  }, [token, ticketStatusFilter, alertLevelFilter, incidentTypeFilter])

  // Tải danh sách OT
  const loadOtRegistrations = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const data = await listOtRegistrations(token, { date: otDateFilter || undefined })
      setOtList(data)
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Lỗi nạp danh sách đăng ký OT.')
    } finally {
      setLoading(false)
    }
  }, [token, otDateFilter])

  // Tải danh sách nhân sự (để chọn khi đăng ký OT)
  const loadEmployeeList = useCallback(async () => {
    try {
      const emps = await listEmployees(token)
      setEmployees(emps.map((e: Employee) => ({ id: e.id, fullName: e.fullName, employeeCode: e.employeeCode })))
      if (emps.length > 0) {
        setOtEmployeeId(prev => prev || emps[0]!.id)
      }
    } catch (err: unknown) {
      console.warn('Lỗi nạp danh sách nhân sự:', err)
    }
  }, [token])

  // Tải danh sách Camera (cho Spotlight & Video Wall)
  const loadCameraList = useCallback(async () => {
    try {
      const cams = await listCameras(token)
      setCameras(cams)
    } catch (err: unknown) {
      console.warn('Không tải được danh sách camera SOC:', err)
    }
  }, [token])

  // Tải danh sách ngày lễ
  const loadHolidays = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const data = await listPublicHolidays(token)
      setHolidays(data)
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Lỗi nạp danh sách ngày lễ.')
    } finally {
      setLoading(false)
    }
  }, [token])

  useEffect(() => {
    soundMutedRef.current = soundMuted
  }, [soundMuted])

  useEffect(() => {
    void loadNightGuard()
    void loadEmployeeList()
    void loadCameraList()
    void loadHolidays()
  }, [loadNightGuard, loadEmployeeList, loadCameraList, loadHolidays])

  useEffect(() => {
    if (showOtModal) {
      void loadEmployeeList()
    }
  }, [showOtModal, loadEmployeeList])

  useEffect(() => {
    if (activeTab === 'incidents') {
      void loadIncidents()
    } else if (activeTab === 'ot') {
      void loadOtRegistrations()
    } else {
      void loadHolidays()
    }
  }, [activeTab, loadIncidents, loadOtRegistrations, loadHolidays])

  // Khóa cuộn trang & đóng modal bằng phím ESC
  useEffect(() => {
    const hasModal = Boolean(resolvingIncident || lightboxData || showOtModal)
    if (!hasModal) return
    const prevOverflow = document.body.style.overflow
    document.body.style.overflow = 'hidden'

    const handleEsc = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      if (lightboxData) {
        setLightboxData(null)
      } else if (resolvingIncident && !submittingResolve) {
        setResolvingIncident(null)
      } else if (showOtModal && !submittingOt) {
        setShowOtModal(false)
      }
    }
    document.addEventListener('keydown', handleEsc)
    return () => {
      document.body.style.overflow = prevOverflow
      document.removeEventListener('keydown', handleEsc)
    }
  }, [resolvingIncident, lightboxData, showOtModal, submittingResolve, submittingOt])

  // Lắng nghe sự kiện SignalR thời gian thực + Phát còi Web Audio + Spotlight Camera
  useEffect(() => {
    const unsub = signalrService.onSecurityAlert(event => {
      if (event.alertLevel === 'LEVEL_1_OT') {
        void loadIncidents()
        return
      }

      if (!soundMutedRef.current) {
        playSecurityAlarm(event.alertLevel)
      }

      const msg = event.actionSummary || `Phát hiện sự cố an ninh: ${event.incidentType || event.alertLevel}`
      setRealtimeToast({
        id: event.eventId || String(Date.now()),
        message: msg,
        timestamp: new Date(),
        incidentType: event.incidentType,
        seatCode: event.seatCode,
      })
      setSpotlightAlert({
        id: event.eventId || String(Date.now()),
        incidentId: event.incidentId,
        cameraId: event.cameraId,
        seatCode: event.seatCode,
        alertLevel: event.alertLevel,
        incidentType: event.incidentType,
        message: msg,
        timestamp: new Date(),
      })
      void loadIncidents()
    })

    const unsubReturn = signalrService.onSeatAbsenceReturned(event => {
      const durText = formatAwayDurationVi(event.awayDurationSeconds)
      const totalText = formatAwayDurationVi(event.totalAwaySecondsToday)
      setRealtimeToast({
        id: event.eventId || String(Date.now()),
        message: `Nhân viên tại bàn ${event.seatCode} đã quay lại chỗ ngồi. Thời gian rời chỗ: ${durText} (Tổng rời chỗ hôm nay: ${totalText}).`,
        timestamp: new Date(),
        incidentType: 'PROLONGED_ABSENCE',
        seatCode: event.seatCode,
      })
      void loadIncidents()
    })

    return () => {
      unsub()
      unsubReturn()
    }
  }, [loadIncidents])

  const handleCreateHoliday = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!holidayName.trim()) return
    setSubmittingHoliday(true)
    try {
      await createPublicHoliday(token, {
        holidayDate,
        name: holidayName.trim(),
        isRecurring: holidayRecurring,
        note: holidayNote.trim() || undefined,
      })
      setHolidayName('')
      setHolidayNote('')
      setHolidayRecurring(false)
      await Promise.all([loadHolidays(), loadNightGuard()])
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Lỗi khi thêm ngày lễ.')
    } finally {
      setSubmittingHoliday(false)
    }
  }

  const handleDeleteHoliday = async (id: string) => {
    if (!window.confirm('Bạn có chắc muốn xóa ngày lễ này khỏi lịch Night Guard?')) return
    try {
      await deletePublicHoliday(token, id)
      await Promise.all([loadHolidays(), loadNightGuard()])
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Không thể xóa ngày lễ.')
    }
  }

  // Xử lý xác nhận/báo động nhầm ticket
  const handleOpenResolve = (incident: SecurityIncident, type: 'ACKNOWLEDGED' | 'FALSE_ALARM') => {
    setResolvingIncident(incident)
    setResolveType(type)
    setResolutionNote(type === 'ACKNOWLEDGED' ? DEFAULT_ACK_NOTE : DEFAULT_FALSE_ALARM_NOTE)
  }

  const handleSwitchResolveType = (nextType: 'ACKNOWLEDGED' | 'FALSE_ALARM') => {
    setResolveType(nextType)
    if (resolutionNote === DEFAULT_ACK_NOTE || resolutionNote === DEFAULT_FALSE_ALARM_NOTE || !resolutionNote.trim()) {
      setResolutionNote(nextType === 'ACKNOWLEDGED' ? DEFAULT_ACK_NOTE : DEFAULT_FALSE_ALARM_NOTE)
    }
  }

  const handleSubmitResolve = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!resolvingIncident) return
    setSubmittingResolve(true)
    try {
      await resolveSecurityIncident(token, resolvingIncident.id, {
        ticketStatus: resolveType,
        resolutionNote: resolutionNote.trim(),
        resolvedByUserId: session.user.id,
      })
      setResolvingIncident(null)
      await loadIncidents()
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Lỗi khi cập nhật trạng thái sự cố.')
    } finally {
      setSubmittingResolve(false)
    }
  }

  // Xử lý tạo đơn OT mới (Trạng thái mặc định: PENDING - Phải được phê duyệt)
  const handleCreateOt = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!otEmployeeId) return
    setSubmittingOt(true)
    try {
      await createOtRegistration(token, {
        employeeId: otEmployeeId,
        otDate,
        startTime: otStartTime,
        endTime: otEndTime,
        projectName: otProjectName.trim() || undefined,
        reason: otReason.trim() || undefined,
        approvalStatus: 'PENDING', // Đơn OT bắt buộc được phê duyệt
      })
      setShowOtModal(false)
      setOtReason('')
      setOtProjectName('')
      await loadOtRegistrations()
      await loadIncidents()
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Lỗi khi tạo đăng ký OT.')
    } finally {
      setSubmittingOt(false)
    }
  }

  // Duyệt hoặc Từ chối đơn OT (1-Click cho Quản lý / HR)
  const handleToggleOtApproval = async (ot: OtRegistration, newStatus: 'APPROVED' | 'REJECTED') => {
    try {
      await updateOtApprovalStatus(token, ot.id, {
        approvalStatus: newStatus,
        approvedByUserId: session.user.id,
        reason: newStatus === 'APPROVED' ? 'Đã phê duyệt ca làm thêm' : 'Từ chối bởi ban quản lý',
      })
      await loadOtRegistrations()
      await loadIncidents()
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Lỗi khi cập nhật trạng thái OT.')
    }
  }

  // Thống kê nhanh Sự cố
  const totalIncidents = incidents.length
  const openIncidents = incidents.filter(i => i.ticketStatus === 'OPEN').length
  const ackIncidents = incidents.filter(i => i.ticketStatus === 'ACKNOWLEDGED').length
  const falseAlarmIncidents = incidents.filter(i => i.ticketStatus === 'FALSE_ALARM').length

  // Lọc OT theo tab trạng thái
  const filteredOtList = otList.filter(ot => {
    if (otStatusFilter === 'ALL') return true
    return ot.approvalStatus === otStatusFilter
  })

  const getAlertBadge = (level: AlertLevel | string) => {
    switch (level) {
      case 'LEVEL_3_BREACH':
        return <span className="badge badge-level-3">🚨 Mức 3: Người lạ / Vi phạm nghiêm trọng</span>
      case 'SPOOFING_ATTEMPT':
        return <span className="badge badge-spoofing">🛡️ Giả mạo sinh trắc học</span>
      case 'LEVEL_2_UNAUTH':
        return <span className="badge badge-level-2">⚠️ Mức 2: Ngoài giờ chưa có OT</span>
      case 'LEVEL_1_OT':
        return <span className="badge badge-level-1">✅ Mức 1: Có lịch OT hợp lệ</span>
      default:
        return <span className="badge badge-neutral">{level}</span>
    }
  }

  const getIncidentTypeBadge = (type?: string, seatCode?: string | null) => {
    switch (type) {
      case 'STRANGER_AT_UNCHECKED_DESK':
        return <span className="badge badge-type-stranger-desk">🚨 Người lạ tại bàn {seatCode ? `(${seatCode})` : ''} - Chưa Check-in</span>
      case 'UNREGISTERED_AFTER_HOURS_PRESENCE':
        return <span className="badge badge-type-unregistered">⚠️ Hiện diện ngoài giờ chưa đăng ký OT {seatCode ? `(${seatCode})` : ''}</span>
      case 'PROLONGED_ABSENCE':
        return <span className="badge badge-type-prolonged">⏳ Ra khỏi chỗ quá thời gian {seatCode ? `(${seatCode})` : ''}</span>
      case 'SPOOFING_ATTEMPT':
        return <span className="badge badge-type-spoofing">🛡️ Giả mạo khuôn mặt tại Kiosk (Ảnh/ĐT)</span>
      case 'STRANGER_GATE_CHECKIN':
        return <span className="badge badge-type-stranger-kiosk">👤 Người lạ thử chấm công tại Kiosk</span>
      default:
        return null
    }
  }

  const getSeverityBadge = (sev?: IncidentSeverity | string) => {
    switch (sev) {
      case 'CRITICAL':
        return <span className="badge badge-crit">NGHIÊM TRỌNG</span>
      case 'HIGH':
        return <span className="badge badge-crit">CAO</span>
      case 'MEDIUM':
        return <span className="badge badge-warn">TRUNG BÌNH</span>
      case 'LOW':
        return <span className="badge badge-low">THẤP</span>
      default:
        return null
    }
  }

  const getStripClass = (level: AlertLevel | string) => {
    switch (level) {
      case 'LEVEL_3_BREACH': return 'strip-level-3'
      case 'SPOOFING_ATTEMPT': return 'strip-spoofing'
      case 'LEVEL_2_UNAUTH': return 'strip-level-2'
      case 'LEVEL_1_OT': return 'strip-level-1'
      default: return ''
    }
  }

  return (
    <div className="security-soc-page">
      {/* 1. Header Trang & Trạng thái Trực đêm */}
      <header className="page-heading soc-header">
        <div className="soc-title-wrap">
          <p className="eyebrow">TRUNG TÂM VẬN HÀNH AN NINH (SOC)</p>
          <h1>Kiểm soát Ngoài giờ &amp; Giám sát Sự cố</h1>
        </div>

        <div className="soc-header-actions" style={{ display: 'flex', gap: '8px', flexWrap: 'wrap' }}>
          <button
            type="button"
            className="button button-secondary"
            onClick={() => setSoundMuted(prev => !prev)}
            title={soundMuted ? 'Bật còi báo động âm thanh SOC' : 'Tạm tắt còi báo động'}
          >
            {soundMuted ? <SpeakerSlash size={18} /> : <SpeakerHigh size={18} weight="bold" />}
            <span>{soundMuted ? 'Đang tắt còi' : 'Âm thanh SOC bật'}</span>
          </button>

          <button
            type="button"
            className={`button ${showVideoWall ? 'button-primary' : 'button-secondary'}`}
            onClick={() => setShowVideoWall(prev => !prev)}
            title="Mở / Thu gọn tường Camera giám sát trực tiếp"
          >
            <VideoCamera size={18} weight="bold" />
            <span>Tường Camera ({cameras.length})</span>
          </button>

          <button
            type="button"
            className="button button-secondary"
            onClick={() => {
              void loadNightGuard()
              if (activeTab === 'incidents') void loadIncidents()
              else if (activeTab === 'ot') void loadOtRegistrations()
              else void loadHolidays()
            }}
            disabled={loading}
          >
            <ArrowClockwise size={18} className={loading ? 'spin' : ''} />
            <span>Làm mới</span>
          </button>
        </div>
      </header>

      {/* SPOTLIGHT CAMERA KHẨN CẤP KHI CÓ BÁO ĐỘNG ĐỘT NHẬP MỨC 2 / MỨC 3 */}
      {spotlightAlert && (() => {
        const cam = cameras.find(c => c.id === spotlightAlert.cameraId)
        const camPreviewUrl = normalizeCameraPreviewUrl(cam?.streamSource) || cam?.calibrationFramePresignedUrl || null
        const snapFallback = spotlightAlert.incidentId ? getIncidentSnapshotFallbackUrl(spotlightAlert.incidentId) : null
        const isCritical = spotlightAlert.alertLevel === 'LEVEL_3_BREACH' || spotlightAlert.alertLevel === 'SPOOFING_ATTEMPT'
        const matchingIncident = spotlightAlert.incidentId ? incidents.find(i => i.id === spotlightAlert.incidentId) : undefined

        return (
          <section className={`soc-emergency-spotlight ${isCritical ? '' : 'level-warn'}`} role="alert">
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 10 }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                <ShieldWarning size={22} weight="bold" />
                <strong>
                  {isCritical ? 'BÁO ĐỘNG KHẨN CẤP MỨC 3 / ĐỘT NHẬP' : 'CẢNH BÁO AN NINH NGOÀI GIỜ MỨC 2'} ·{' '}
                  {spotlightAlert.timestamp.toLocaleTimeString('vi-VN')}
                </strong>
              </div>
              <button
                type="button"
                className="button button-small"
                style={{ background: 'rgba(255,255,255,0.16)', color: '#fff', border: '1px solid rgba(255,255,255,0.3)' }}
                onClick={() => setSpotlightAlert(null)}
              >
                <X size={14} weight="bold" /> Tắt &amp; Đóng Spotlight
              </button>
            </div>

            <div className="soc-spotlight-grid">
              <div className="soc-spotlight-media">
                {camPreviewUrl || snapFallback ? (
                  <img
                    src={camPreviewUrl || snapFallback || ''}
                    alt={cam?.cameraName || 'Camera an ninh'}
                    onError={e => {
                      if (snapFallback && e.currentTarget.src !== snapFallback) {
                        e.currentTarget.src = snapFallback
                      }
                    }}
                  />
                ) : (
                  <div className="no-snap" style={{ height: '100%', justifyContent: 'center' }}>
                    <VideoCamera size={24} />
                    <span>Không có luồng ảnh trực tiếp</span>
                  </div>
                )}
                <span className="soc-spotlight-live-pill">
                  {cam ? `${cam.cameraCode} • LIVE` : 'CAM SPOTLIGHT'}
                </span>
              </div>

              <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
                <div style={{ fontSize: '0.95rem', fontWeight: 600 }}>{spotlightAlert.message}</div>
                <div style={{ fontSize: '0.82rem', opacity: 0.9 }}>
                  Camera: <strong>{cam ? `${cam.cameraName} (${cam.cameraCode})` : spotlightAlert.cameraId?.slice(0, 8) || 'N/A'}</strong>
                  {spotlightAlert.seatCode && <> • Bàn: <strong>{spotlightAlert.seatCode}</strong></>}
                </div>
                <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginTop: 4 }}>
                  {matchingIncident && matchingIncident.ticketStatus === 'OPEN' && (
                    <button
                      type="button"
                      className="button button-small button-ack"
                      onClick={() => handleOpenResolve(matchingIncident, 'ACKNOWLEDGED')}
                    >
                      <CheckCircle size={15} weight="bold" /> Xác nhận xử lý ngay
                    </button>
                  )}
                  {spotlightAlert.seatCode && (
                    <a
                      href={`#/occupancy/seat-map?seat=${encodeURIComponent(spotlightAlert.seatCode)}`}
                      className="button button-small button-secondary"
                      style={{ textDecoration: 'none' }}
                    >
                      Định vị trên Sơ đồ bàn
                    </a>
                  )}
                </div>
              </div>
            </div>
          </section>
        )
      })()}

      {/* TƯỜNG CAMERA AN NINH TRỰC TIẾP (VIDEO WALL) */}
      {showVideoWall && (
        <section className="panel" aria-label="Tường camera an ninh">
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 12 }}>
            <div>
              <strong>Tường Camera An Ninh (Live SOC Wall)</strong>
              <p className="muted" style={{ margin: '2px 0 0', fontSize: '0.8125rem' }}>
                Hiển thị luồng giám sát thời gian thực từ các Camera cổng Kiosk &amp; phòng làm việc.
              </p>
            </div>
            <button type="button" className="button button-small button-secondary" onClick={() => setShowVideoWall(false)}>
              Thu gọn
            </button>
          </div>
          {cameras.length === 0 ? (
            <p className="muted">Chưa có camera nào được cấu hình.</p>
          ) : (
            <div className="soc-video-wall">
              {cameras.map(cam => {
                const previewUrl = normalizeCameraPreviewUrl(cam.streamSource) || cam.calibrationFramePresignedUrl || null
                return (
                  <div className="soc-wall-card" key={cam.id}>
                    <div className="soc-wall-screen">
                      {previewUrl ? (
                        <img src={previewUrl} alt={cam.cameraName} />
                      ) : (
                        <div className="no-snap">
                          <VideoCamera size={26} />
                          <span>{cam.streamSource || 'RTSP / Local'}</span>
                        </div>
                      )}
                    </div>
                    <div className="soc-wall-footer">
                      <span><strong>{cam.cameraCode}</strong> · {cam.cameraName}</span>
                      <span className={`badge ${cam.isOnline ? 'badge-success' : 'badge-neutral'}`}>
                        {cam.isOnline ? 'ONLINE' : 'OFFLINE'}
                      </span>
                    </div>
                  </div>
                )
              })}
            </div>
          )}
        </section>
      )}

      {/* BANNER REAL-TIME TOAST KHI CÓ SỰ CỐ MỚI */}
      {realtimeToast && (
        <section className="soc-realtime-toast" role="alert">
          <div className="soc-realtime-toast-content">
            <ShieldWarning size={22} weight="bold" />
            <div>
              <strong>CẢNH BÁO AN NINH MỚI ({realtimeToast.timestamp.toLocaleTimeString('vi-VN')}):</strong>{' '}
              <span>{realtimeToast.message}</span>
            </div>
          </div>
          <button
            type="button"
            className="button-icon"
            onClick={() => setRealtimeToast(null)}
            title="Đóng thông báo"
          >
            <X size={16} />
          </button>
        </section>
      )}

      {/* 2. Dải trạng thái Chế độ Trực đêm (Night Guard) */}
      <section className="night-guard-banner" aria-label="Chế độ trực đêm">
        <div className="night-guard-info">
          <span 
            className={`guard-pulse-dot ${nightGuard?.isNightGuardActive ? 'active' : 'inactive'}`} 
            title={nightGuard?.isNightGuardActive ? 'Đang kích hoạt' : 'Chưa kích hoạt'} 
          />
          <div className="night-guard-text">
            <strong>
              {nightGuard?.isNightGuardActive 
                ? 'Chế độ Trực đêm (Night Guard) ĐANG HOẠT ĐỘNG' 
                : 'Chế độ Trực đêm: Đang trong giờ làm việc thông thường'}
            </strong>
            <span>{nightGuard?.reason || 'Hệ thống tự động kích hoạt ngoài giờ 19:00 - 06:30 & ngày nghỉ cuối tuần.'}</span>
          </div>
        </div>
        <span className="badge badge-neutral">Múi giờ UTC+7</span>
      </section>

      {/* 3. Thanh Tabs Phân Hệ: Sự cố An ninh | Đăng ký OT */}
      <nav className="soc-tabs-bar" aria-label="Phân hệ an ninh">
        <button
          type="button"
          className={`soc-tab-btn ${activeTab === 'incidents' ? 'active' : ''}`}
          onClick={() => handleTabChange('incidents')}
        >
          <ShieldWarning size={18} weight="bold" />
          <span>Sự cố &amp; Báo động an ninh ({incidents.length})</span>
        </button>

        <button
          type="button"
          className={`soc-tab-btn ${activeTab === 'ot' ? 'active' : ''}`}
          onClick={() => handleTabChange('ot')}
        >
          <Clock size={18} weight="bold" />
          <span>Đăng ký &amp; Phê duyệt ca làm thêm (OT) ({otList.length})</span>
        </button>

        <button
          type="button"
          className={`soc-tab-btn ${activeTab === 'holidays' ? 'active' : ''}`}
          onClick={() => handleTabChange('holidays')}
        >
          <CalendarBlank size={18} weight="bold" />
          <span>Ngày lễ &amp; Night Guard ({holidays.length})</span>
        </button>
      </nav>

      {error && (
        <div className="alert alert-error">
          <WarningCircle size={20} weight="bold" />
          <span>{error}</span>
        </div>
      )}

      {/* Nội dung Tab có hiệu ứng chuyển cảnh theo hướng */}
      <div
        key={`${activeTab}-${ticketStatusFilter}-${alertLevelFilter}-${otDateFilter}`}
        className={`subtab-stage ${tabSlideDir}`}
      >

      {/* ========================================================================= */}
      {/* TAB 1: DANH SÁCH SỰ CỐ & BÁO ĐỘNG AN NINH */}
      {/* ========================================================================= */}
      {activeTab === 'incidents' && (
        <>
          {/* Lưới KPI Sự cố */}
          <div className="soc-kpi-grid">
            <div className="soc-kpi-card">
              <div className="soc-kpi-icon icon-info">
                <ShieldCheck size={22} weight="bold" />
              </div>
              <div className="soc-kpi-info">
                <span className="soc-kpi-label">Tổng sự cố ghi nhận</span>
                <span className="soc-kpi-value">{totalIncidents}</span>
              </div>
            </div>

            <div className="soc-kpi-card">
              <div className="soc-kpi-icon icon-danger">
                <ShieldWarning size={22} weight="bold" />
              </div>
              <div className="soc-kpi-info">
                <span className="soc-kpi-label">Chưa xử lý (OPEN)</span>
                <span className="soc-kpi-value text-danger">{openIncidents}</span>
              </div>
            </div>

            <div className="soc-kpi-card">
              <div className="soc-kpi-icon icon-success">
                <CheckCircle size={22} weight="bold" />
              </div>
              <div className="soc-kpi-info">
                <span className="soc-kpi-label">Đã xác nhận (ACK)</span>
                <span className="soc-kpi-value text-success">{ackIncidents}</span>
              </div>
            </div>

            <div className="soc-kpi-card">
              <div className="soc-kpi-icon icon-warning">
                <WarningCircle size={22} weight="bold" />
              </div>
              <div className="soc-kpi-info">
                <span className="soc-kpi-label">Báo động nhầm</span>
                <span className="soc-kpi-value text-warning">{falseAlarmIncidents}</span>
              </div>
            </div>
          </div>

          {/* Thanh Bộ Lọc Sự Cố Đa Chiều */}
          <div className="soc-filter-bar">
            <div className="filter-left-group">
              <span className="muted" style={{ fontSize: '13px' }}>Trạng thái ticket:</span>
              <div className="filter-chip-group">
                {['ALL', 'OPEN', 'ACKNOWLEDGED', 'FALSE_ALARM'].map(st => (
                  <button
                    key={st}
                    type="button"
                    className={`filter-chip ${ticketStatusFilter === st ? 'active' : ''}`}
                    onClick={() => setTicketStatusFilter(st)}
                  >
                    {st === 'ALL' ? 'Tất cả' : st === 'OPEN' ? 'Đang mở (Cần xử lý)' : st === 'ACKNOWLEDGED' ? 'Đã xác nhận' : 'Báo động nhầm'}
                  </button>
                ))}
              </div>
            </div>

            <div className="filter-left-group">
              <span className="muted" style={{ fontSize: '13px' }}>Loại sự cố:</span>
              <select
                value={incidentTypeFilter}
                onChange={e => setIncidentTypeFilter(e.target.value)}
                style={{ minHeight: '34px', padding: '0 10px', fontSize: '13px', borderRadius: '6px' }}
              >
                <option value="ALL">Tất cả loại sự cố</option>
                <option value="STRANGER_AT_UNCHECKED_DESK">🚨 Người lạ tại bàn (chưa check-in)</option>
                <option value="UNREGISTERED_AFTER_HOURS_PRESENCE">⚠️ Ngoài giờ chưa đăng ký OT</option>
                <option value="PROLONGED_ABSENCE">⏳ Ra khỏi chỗ quá thời gian</option>
                <option value="SPOOFING_ATTEMPT">🛡️ Giả mạo sinh trắc học Kiosk</option>
                <option value="STRANGER_GATE_CHECKIN">👤 Người lạ tại Kiosk</option>
              </select>
            </div>

            <div className="filter-left-group">
              <span className="muted" style={{ fontSize: '13px' }}>Mức cảnh báo:</span>
              <select
                value={alertLevelFilter}
                onChange={e => setAlertLevelFilter(e.target.value)}
                style={{ minHeight: '34px', padding: '0 10px', fontSize: '13px', borderRadius: '6px' }}
              >
                <option value="ALL">Tất cả mức độ</option>
                <option value="LEVEL_3_BREACH">🚨 Mức 3: Người lạ / Nghiêm trọng</option>
                <option value="SPOOFING_ATTEMPT">🛡️ Giả mạo sinh trắc học</option>
                <option value="LEVEL_2_UNAUTH">⚠️ Mức 2: Ngoài giờ chưa OT</option>
                <option value="LEVEL_1_OT">✅ Mức 1: Có OT hợp lệ</option>
              </select>
            </div>
          </div>

          {/* Danh Sách Thẻ Sự Cố */}
          <div className="incident-list-container">
            {incidents.length === 0 ? (
              <div className="panel empty-state">
                <ShieldCheck size={48} className="muted" />
                <h3>Không có sự cố nào cần xử lý</h3>
                <p className="muted">Toàn bộ khu vực văn phòng và cổng chấm công đang đảm bảo an ninh.</p>
              </div>
            ) : (
              incidents.map(inc => {
                const imgUrl = formatMediaUrl(inc.snapshotPresignedUrl, inc.id)
                const videoUrl = inc.videoClipPresignedUrl ? formatMediaUrl(inc.videoClipPresignedUrl) : null
                const isOpen = inc.ticketStatus === 'OPEN'

                return (
                  <article className="incident-card" key={inc.id}>
                    <div className={`incident-level-strip ${getStripClass(inc.alertLevel)}`} />

                    <div className="incident-card-content">
                      {/* Thumbnail Snapshot + Nút Video 10s */}
                      <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'center' }}>
                        <div
                          className="incident-snapshot-wrap"
                          onClick={() => imgUrl && openLightbox(imgUrl, inc.id, videoUrl, 'image')}
                          title={imgUrl ? 'Bấm để phóng to ảnh bằng chứng hiện trường' : 'Chưa có ảnh'}
                        >
                          {imgUrl ? (
                            <>
                              <img
                                src={imgUrl}
                                alt="Bằng chứng hiện trường"
                                className="incident-snapshot-img"
                                onError={(e) => {
                                  const fallback = getIncidentSnapshotFallbackUrl(inc.id)
                                  if (e.currentTarget.src !== fallback) {
                                    e.currentTarget.src = fallback
                                  }
                                }}
                              />
                              <div className="snapshot-zoom-hint">
                                <MagnifyingGlassPlus size={20} weight="bold" />
                              </div>
                            </>
                          ) : (
                            <div className="no-snapshot-placeholder">
                              <Eye size={20} />
                              <span>Chưa có ảnh</span>
                            </div>
                          )}
                        </div>
                        {videoUrl && (
                          <button
                            type="button"
                            className="incident-video-btn"
                            onClick={() => openLightbox(imgUrl || '', inc.id, videoUrl, 'video')}
                            title="Phát video bằng chứng 10 giây"
                          >
                            <FilmStrip size={14} weight="bold" /> Xem Video 10s
                          </button>
                        )}
                      </div>

                      {/* Chi tiết sự cố */}
                      <div className="incident-details">
                        <div className="incident-header-row">
                          {getAlertBadge(inc.alertLevel)}
                          {getIncidentTypeBadge(inc.incidentType, inc.seatCode)}
                          {getSeverityBadge(inc.severity)}
                          <span className={`badge ${isOpen ? 'badge-danger' : 'badge-neutral'}`}>
                            {isOpen ? '🔴 ĐANG MỞ' : inc.ticketStatus === 'ACKNOWLEDGED' ? '🟢 ĐÃ XỬ LÝ' : '⚪ BÁO ĐỘNG NHẦM'}
                          </span>
                          {inc.telegramSent && (
                            <span className="badge badge-info" title="Hệ thống đã gửi cảnh báo tự động qua Email (Gmail)">
                              <PaperPlaneTilt size={13} weight="bold" /> Đã báo Email
                            </span>
                          )}
                        </div>

                        <div className="incident-meta-row">
                          <span className="incident-meta-item">
                            <Clock size={15} />
                            <strong>{new Date(inc.detectedAt).toLocaleString('vi-VN')}</strong>
                          </span>
                          {inc.seatCode && (
                            <span className="incident-meta-item">
                              🪑 Vị trí bàn: <strong>{inc.seatCode}</strong>
                            </span>
                          )}
                          {inc.detectedEmployeeName ? (
                            <span className="incident-meta-item">
                              👤 <strong>{inc.detectedEmployeeName}</strong> ({inc.detectedEmployeeCode})
                            </span>
                          ) : (
                            <span className="incident-meta-item text-danger">
                              👤 <em>Người lạ (UNKNOWN)</em>
                            </span>
                          )}
                          <span className="incident-meta-item">
                            📷 Camera: <code>{inc.cameraId.slice(0, 8)}…</code>
                          </span>
                          {inc.awayDurationSeconds != null && inc.awayDurationSeconds > 0 && (
                            <span className="incident-meta-item" style={{ color: '#b45309', fontWeight: 600 }}>
                              ⏱️ Thời gian rời chỗ: <strong>{formatAwayDurationVi(inc.awayDurationSeconds)}</strong>
                            </span>
                          )}
                          {inc.returnedAt && (
                            <span className="incident-meta-item" style={{ color: '#15803d', fontWeight: 600 }}>
                              ✅ Đã quay lại lúc: <strong>{new Date(inc.returnedAt).toLocaleTimeString('vi-VN')}</strong>
                            </span>
                          )}
                        </div>

                        {inc.actionSummary && (
                          <p className="incident-action-summary">{inc.actionSummary}</p>
                        )}

                        {inc.resolutionNote && (
                          <p className="incident-resolution-info">
                            <strong>Biên bản xử lý hiện trường:</strong> {inc.resolutionNote}
                            {inc.resolvedByName && (
                              <> · Người xử lý: <strong>{inc.resolvedByName}</strong></>
                            )}
                            {inc.resolvedAt && ` (${new Date(inc.resolvedAt).toLocaleString('vi-VN')})`}
                          </p>
                        )}
                      </div>

                      {/* Nút Hành Động Xử Lý Hiện Trường (Không có khóa quyền chấm công) */}
                      {isOpen && (
                        <div className="incident-actions">
                          <button
                            type="button"
                            className="button button-small button-ack"
                            onClick={() => handleOpenResolve(inc, 'ACKNOWLEDGED')}
                          >
                            <CheckCircle size={15} weight="bold" /> Xác nhận xử lý
                          </button>
                          <button
                            type="button"
                            className="button button-small button-false-alarm"
                            onClick={() => handleOpenResolve(inc, 'FALSE_ALARM')}
                          >
                            <X size={15} weight="bold" /> Báo động nhầm
                          </button>
                        </div>
                      )}
                    </div>
                  </article>
                )
              })
            )}
          </div>
        </>
      )}

      {/* ========================================================================= */}
      {/* TAB 2: ĐĂNG KÝ & PHÊ DUYỆT CA LÀM THÊM NGOÀI GIỜ (OT) */}
      {/* ========================================================================= */}
      {activeTab === 'ot' && (
        <>
          {/* Thanh công cụ OT */}
          <div className="ot-toolbar">
            <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
              <label className="field" style={{ margin: 0, flexDirection: 'row', alignItems: 'center', gap: 8 }}>
                <span style={{ fontSize: '13px', fontWeight: 600 }}>Xem theo ngày:</span>
                <input
                  type="date"
                  value={otDateFilter}
                  onChange={e => setOtDateFilter(e.target.value)}
                  style={{ minHeight: '34px', padding: '0 8px' }}
                />
              </label>
              <button
                type="button"
                className="button button-ghost"
                onClick={() => setOtDateFilter(todayStr)}
              >
                Hôm nay
              </button>

              <div className="filter-chip-group" style={{ marginLeft: 8 }}>
                {['ALL', 'PENDING', 'APPROVED', 'REJECTED'].map(st => (
                  <button
                    key={st}
                    type="button"
                    className={`filter-chip ${otStatusFilter === st ? 'active' : ''}`}
                    onClick={() => setOtStatusFilter(st)}
                  >
                    {st === 'ALL' ? 'Tất cả trạng thái' : st === 'PENDING' ? '⏳ Chờ phê duyệt' : st === 'APPROVED' ? '✅ Đã duyệt' : '❌ Đã từ chối'}
                  </button>
                ))}
              </div>
            </div>

            <button
              type="button"
              className="button button-primary"
              onClick={() => setShowOtModal(true)}
            >
              <Plus size={18} weight="bold" />
              <span>Đăng ký ca làm OT mới</span>
            </button>
          </div>

          {/* Bảng Danh sách OT */}
          <div className="panel" style={{ padding: 0, overflow: 'hidden' }}>
            {filteredOtList.length === 0 ? (
              <div className="empty-state">
                <CalendarBlank size={48} className="muted" />
                <h3>Chưa có ca đăng ký OT nào phù hợp</h3>
                <p className="muted">Đơn OT phải được phê duyệt trước khi nhân viên ở lại làm việc ngoài giờ hành chính (+20 phút ân hạn).</p>
              </div>
            ) : (
              <div className="table-wrap">
                <table>
                  <thead>
                    <tr>
                      <th>Nhân viên</th>
                      <th>Mã NV</th>
                      <th>Ngày OT</th>
                      <th>Khung giờ làm thêm</th>
                      <th>Thời lượng</th>
                      <th>Dự án / Công việc</th>
                      <th>Lý do làm thêm</th>
                      <th>Trạng thái</th>
                      <th style={{ textAlign: 'right' }}>Thao tác</th>
                    </tr>
                  </thead>
                  <tbody>
                    {filteredOtList.map(ot => (
                      <tr key={ot.id}>
                        <td><strong>{ot.employeeFullName}</strong></td>
                        <td><code>{ot.employeeCode}</code></td>
                        <td>{ot.otDate.split('-').reverse().join('/')}</td>
                        <td>
                          <strong>{ot.startTime} – {ot.endTime}</strong>
                          {ot.isOvernight && <span className="badge badge-warning" style={{ marginLeft: 6 }}>🌙 Qua đêm</span>}
                        </td>
                        <td>
                          <span className="badge badge-neutral">{ot.estimatedHours ? `${ot.estimatedHours}h` : '—'}</span>
                        </td>
                        <td><strong>{ot.projectName || '—'}</strong></td>
                        <td style={{ maxWidth: '200px' }}>{ot.reason || '—'}</td>
                        <td>
                          <span className={`badge ${ot.approvalStatus === 'APPROVED' ? 'ot-badge-approved' : ot.approvalStatus === 'PENDING' ? 'ot-badge-pending' : 'ot-badge-rejected'}`}>
                            {ot.approvalStatus === 'APPROVED' ? '✅ Đã phê duyệt' : ot.approvalStatus === 'PENDING' ? '⏳ Chờ duyệt' : '❌ Từ chối'}
                          </span>
                        </td>
                        <td style={{ textAlign: 'right' }}>
                          {ot.approvalStatus === 'PENDING' && (
                            <div style={{ display: 'inline-flex', gap: 6 }}>
                              <button
                                type="button"
                                className="button button-small button-primary"
                                onClick={() => void handleToggleOtApproval(ot, 'APPROVED')}
                                title="Phê duyệt ca làm thêm này"
                              >
                                Duyệt
                              </button>
                              <button
                                type="button"
                                className="button button-small button-secondary"
                                onClick={() => void handleToggleOtApproval(ot, 'REJECTED')}
                                title="Từ chối ca làm thêm"
                              >
                                Từ chối
                              </button>
                            </div>
                          )}
                          {ot.approvalStatus === 'APPROVED' && (
                            <button
                              type="button"
                              className="button button-ghost button-small"
                              onClick={() => void handleToggleOtApproval(ot, 'REJECTED')}
                              title="Hủy duyệt ca này"
                            >
                              Hủy duyệt
                            </button>
                          )}
                          {ot.approvalStatus === 'REJECTED' && (
                            <button
                              type="button"
                              className="button button-ghost button-small"
                              onClick={() => void handleToggleOtApproval(ot, 'APPROVED')}
                              title="Duyệt lại ca này"
                            >
                              Duyệt lại
                            </button>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        </>
      )}

      {/* ========================================================================= */}
      {/* TAB 3: QUẢN LÝ NGÀY LỄ & LỊCH BẬT NIGHT GUARD CẢ NGÀY */}
      {/* ========================================================================= */}
      {activeTab === 'holidays' && (
        <div style={{ display: 'grid', gap: 16 }}>
          <section className="panel">
            <h3 style={{ marginTop: 0 }}>Thêm ngày lễ / ngày nghỉ công ty</h3>
            <p className="muted" style={{ fontSize: '0.84rem', marginTop: 0 }}>
              Vào các ngày lễ hoặc ngày nghỉ cấu hình bên dưới, hệ thống tự động bật Night Guard Mode cả ngày và yêu cầu đơn OT được duyệt mới hợp lệ làm việc.
            </p>
            <form
              onSubmit={handleCreateHoliday}
              style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(180px, 1fr))', gap: 12, alignItems: 'end' }}
            >
              <label className="field" style={{ margin: 0 }}>
                <span>Ngày lễ *</span>
                <input
                  type="date"
                  value={holidayDate}
                  onChange={e => setHolidayDate(e.target.value)}
                  required
                />
              </label>

              <label className="field" style={{ margin: 0 }}>
                <span>Tên ngày lễ / dịp nghỉ *</span>
                <input
                  type="text"
                  value={holidayName}
                  onChange={e => setHolidayName(e.target.value)}
                  placeholder="VD: Giỗ Tổ Hùng Vương..."
                  required
                />
              </label>

              <label className="field" style={{ margin: 0 }}>
                <span>Ghi chú</span>
                <input
                  type="text"
                  value={holidayNote}
                  onChange={e => setHolidayNote(e.target.value)}
                  placeholder="Tùy chọn..."
                />
              </label>

              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 8, minHeight: 38, cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={holidayRecurring}
                  onChange={e => setHolidayRecurring(e.target.checked)}
                />
                <span style={{ fontSize: '0.85rem' }}>Lặp lại hàng năm</span>
              </label>

              <button type="submit" className="button button-primary" disabled={submittingHoliday}>
                <Plus size={16} weight="bold" />
                <span>{submittingHoliday ? 'Đang thêm...' : 'Thêm ngày lễ'}</span>
              </button>
            </form>
          </section>

          <section className="panel" style={{ padding: 0, overflow: 'hidden' }}>
            {holidays.length === 0 ? (
              <div className="empty-state">
                <CalendarBlank size={44} className="muted" />
                <h3>Chưa có ngày lễ nào</h3>
              </div>
            ) : (
              <div className="table-wrap">
                <table>
                  <thead>
                    <tr>
                      <th>Ngày</th>
                      <th>Tên ngày lễ</th>
                      <th>Chu kỳ</th>
                      <th>Ghi chú</th>
                      <th style={{ textAlign: 'right' }}>Thao tác</th>
                    </tr>
                  </thead>
                  <tbody>
                    {holidays.map(h => (
                      <tr key={h.id}>
                        <td><strong>{h.holidayDate.split('-').reverse().join('/')}</strong></td>
                        <td>{h.name}</td>
                        <td>
                          <span className={`badge ${h.isRecurring ? 'badge-success' : 'badge-neutral'}`}>
                            {h.isRecurring ? 'Lặp lại hàng năm' : 'Một lần'}
                          </span>
                        </td>
                        <td className="muted">{h.note || '—'}</td>
                        <td style={{ textAlign: 'right' }}>
                          <button
                            type="button"
                            className="button button-small button-secondary"
                            onClick={() => void handleDeleteHoliday(h.id)}
                            title="Xóa ngày lễ"
                          >
                            <Trash size={14} /> Xóa
                          </button>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </section>
        </div>
      )}
      </div>

      {/* ========================================================================= */}
      {/* MODAL 1: XỬ LÝ TICKET SỰ CỐ (Portal escape transform stacking context) */}
      {/* ========================================================================= */}
      {resolvingIncident && createPortal((() => {
        const resolveImgUrl = formatMediaUrl(resolvingIncident.snapshotPresignedUrl, resolvingIncident.id)
        const resolveVideoUrl = resolvingIncident.videoClipPresignedUrl
          ? formatMediaUrl(resolvingIncident.videoClipPresignedUrl)
          : null
        const quickTags = resolveType === 'ACKNOWLEDGED' ? QUICK_ACK_TAGS : QUICK_FALSE_ALARM_TAGS
        const incidentTitle = resolvingIncident.actionSummary || (
          resolvingIncident.incidentType === 'SPOOFING_ATTEMPT' ? 'Giả mạo khuôn mặt tại Kiosk (Ảnh/ĐT)' :
          resolvingIncident.incidentType === 'STRANGER_GATE_CHECKIN' ? 'Người lạ không thuộc công ty chấm công tại Kiosk' :
          resolvingIncident.incidentType === 'STRANGER_AT_UNCHECKED_DESK' ? 'Người lạ ngồi tại bàn chưa check-in công ty' :
          resolvingIncident.incidentType === 'UNREGISTERED_AFTER_HOURS_PRESENCE' ? 'Hiện diện tại bàn làm việc ngoài giờ không phép' :
          resolvingIncident.incidentType === 'PROLONGED_ABSENCE' ? 'Ra khỏi chỗ quá thời gian quy định (>10s)' :
          resolvingIncident.alertLevel || 'Sự cố an ninh'
        )

        return (
          <div className="soc-modal-backdrop" onClick={() => !submittingResolve && setResolvingIncident(null)}>
            <div className="soc-modal-dialog" onClick={e => e.stopPropagation()}>
              <form onSubmit={handleSubmitResolve}>
                <div className="soc-modal-header">
                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                    {resolveType === 'ACKNOWLEDGED' ? (
                      <CheckCircle size={22} weight="bold" color="#16a34a" />
                    ) : (
                      <WarningCircle size={22} weight="bold" color="#ea580c" />
                    )}
                    <h3>{resolveType === 'ACKNOWLEDGED' ? 'Xác nhận xử lý sự cố an ninh' : 'Đánh dấu báo động nhầm'}</h3>
                  </div>
                  <button
                    type="button"
                    className="button-icon"
                    onClick={() => setResolvingIncident(null)}
                    disabled={submittingResolve}
                  >
                    <X size={18} />
                  </button>
                </div>

                <div className="soc-modal-body">
                  {/* Switcher chuyển đổi nhanh ACKNOWLEDGED / FALSE_ALARM */}
                  <div className="soc-resolve-switcher" role="group" aria-label="Phân loại xử lý ticket">
                    <button
                      type="button"
                      className={`soc-resolve-switch-btn is-ack ${resolveType === 'ACKNOWLEDGED' ? 'active' : ''}`}
                      onClick={() => handleSwitchResolveType('ACKNOWLEDGED')}
                    >
                      <CheckCircle size={15} weight="bold" /> Xác nhận xử lý
                    </button>
                    <button
                      type="button"
                      className={`soc-resolve-switch-btn is-false ${resolveType === 'FALSE_ALARM' ? 'active' : ''}`}
                      onClick={() => handleSwitchResolveType('FALSE_ALARM')}
                    >
                      <WarningCircle size={15} weight="bold" /> Báo động nhầm
                    </button>
                  </div>

                  {/* Thẻ tóm tắt thông tin sự cố */}
                  <div className="soc-resolve-context-card">
                    <div className="soc-resolve-context-header">
                      <div className="soc-resolve-tags">
                        {getAlertBadge(resolvingIncident.alertLevel)}
                        {getIncidentTypeBadge(resolvingIncident.incidentType, resolvingIncident.seatCode)}
                        {getSeverityBadge(resolvingIncident.severity)}
                      </div>
                      <span className="soc-resolve-time">
                        <Clock size={13} />
                        {new Date(resolvingIncident.detectedAt).toLocaleString('vi-VN')}
                      </span>
                    </div>

                    <div className="soc-resolve-context-content">
                      <div className="soc-resolve-info">
                        <div className="soc-resolve-title">{incidentTitle}</div>
                        <div className="soc-resolve-meta-grid">
                          <div>
                            <span className="meta-label">Vị trí:</span>
                            <span className="meta-val">
                              {resolvingIncident.seatCode ? `Bàn ${resolvingIncident.seatCode}` : `Camera ${resolvingIncident.cameraId.slice(0, 8)}...`}
                            </span>
                          </div>
                          <div>
                            <span className="meta-label">Đối tượng:</span>
                            <span className="meta-val">
                              {resolvingIncident.detectedEmployeeName ? (
                                <strong style={{ color: '#1d4ed8' }}>
                                  {resolvingIncident.detectedEmployeeName} ({resolvingIncident.detectedEmployeeCode})
                                </strong>
                              ) : (
                                <span style={{ color: '#b91c1c' }}>Người lạ (UNKNOWN)</span>
                              )}
                            </span>
                          </div>
                        </div>
                      </div>

                      {/* Ảnh Snapshot thu nhỏ */}
                      <div
                        className="soc-resolve-snapshot-thumb"
                        onClick={() => resolveImgUrl && openLightbox(resolveImgUrl, resolvingIncident.id, resolveVideoUrl, 'image')}
                        title={resolveImgUrl ? 'Bấm xem ảnh phóng to' : 'Chưa có ảnh bằng chứng'}
                      >
                        {resolveImgUrl ? (
                          <>
                            <img
                              src={resolveImgUrl}
                              alt="Bằng chứng hiện trường"
                              onError={(e) => {
                                const fallback = getIncidentSnapshotFallbackUrl(resolvingIncident.id)
                                if (e.currentTarget.src !== fallback) {
                                  e.currentTarget.src = fallback
                                }
                              }}
                            />
                            <div className="snapshot-zoom-overlay">
                              <MagnifyingGlassPlus size={16} />
                            </div>
                          </>
                        ) : (
                          <div className="no-snap">
                            <Eye size={18} />
                            <span>Không có ảnh</span>
                          </div>
                        )}
                      </div>
                    </div>
                  </div>

                  {/* Nhãn gợi ý chọn nhanh */}
                  <div className="soc-quick-tags-section">
                    <span className="quick-tags-label">Ghi chú nhanh (chọn để điền):</span>
                    <div className="quick-tags-list">
                      {quickTags.map(tag => (
                        <button
                          type="button"
                          key={tag}
                          className="quick-tag-chip"
                          onClick={() => setResolutionNote(tag)}
                        >
                          + {tag}
                        </button>
                      ))}
                    </div>
                  </div>

                  <label className="field">
                    <span>Nội dung ghi chú biên bản xử lý hiện trường</span>
                    <textarea
                      rows={3}
                      value={resolutionNote}
                      onChange={e => setResolutionNote(e.target.value)}
                      placeholder="Nhập chi tiết xử lý của đội an ninh..."
                      required
                    />
                  </label>
                </div>

                <div className="soc-modal-footer">
                  <button
                    type="button"
                    className="button button-secondary"
                    onClick={() => setResolvingIncident(null)}
                    disabled={submittingResolve}
                  >
                    Hủy
                  </button>
                  <button
                    type="submit"
                    className={`button ${resolveType === 'ACKNOWLEDGED' ? 'button-ack' : 'button-false-alarm'}`}
                    disabled={submittingResolve}
                  >
                    {submittingResolve ? 'Đang lưu…' : resolveType === 'ACKNOWLEDGED' ? 'Xác nhận đóng sự cố' : 'Xác nhận báo động nhầm'}
                  </button>
                </div>
              </form>
            </div>
          </div>
        )
      })(), document.body)}

      {/* ========================================================================= */}
      {/* MODAL 2: LIGHTBOX PHÓNG TO SNAPSHOT & VIDEO 10S */}
      {/* ========================================================================= */}
      {lightboxData && createPortal((
        <div className="soc-modal-backdrop" onClick={closeLightbox}>
          <div className="soc-modal-dialog snapshot-lightbox" onClick={e => e.stopPropagation()}>
            <div className="soc-modal-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
                <h3>Bằng chứng hiện trường</h3>
                {lightboxData.videoUrl && (
                  <div className="lightbox-mode-switch">
                    <button
                      type="button"
                      className={`lightbox-mode-btn ${lightboxData.mode === 'image' ? 'active' : ''}`}
                      onClick={() => setLightboxData(prev => prev ? { ...prev, mode: 'image' } : null)}
                    >
                      Ảnh Snapshot
                    </button>
                    <button
                      type="button"
                      className={`lightbox-mode-btn ${lightboxData.mode === 'video' ? 'active' : ''}`}
                      onClick={() => setLightboxData(prev => prev ? { ...prev, mode: 'video' } : null)}
                    >
                      Video 10s
                    </button>
                  </div>
                )}
              </div>
              <button type="button" className="button-icon" onClick={closeLightbox}>
                <X size={20} color="#ffffff" />
              </button>
            </div>
            <div className="soc-modal-body" style={{ padding: 12 }}>
              {lightboxData.mode === 'video' && lightboxData.videoUrl ? (
                <video
                  key={lightboxData.videoUrl}
                  src={lightboxData.videoUrl}
                  controls
                  autoPlay
                  playsInline
                  className="lightbox-video"
                />
              ) : (
                <img
                  src={lightboxData.snapshotUrl}
                  alt="Bằng chứng phóng to"
                  className="lightbox-image"
                  onError={(e) => {
                    const fallback = getIncidentSnapshotFallbackUrl(lightboxData.incidentId)
                    if (e.currentTarget.src !== fallback) {
                      e.currentTarget.src = fallback
                    }
                  }}
                />
              )}
            </div>
          </div>
        </div>
      ), document.body)}

      {/* ========================================================================= */}
      {/* MODAL 3: ĐĂNG KÝ CA LÀM THÊM GIỜ (OT) */}
      {/* ========================================================================= */}
      {showOtModal && createPortal((
        <div className="soc-modal-backdrop" onClick={() => !submittingOt && setShowOtModal(false)}>
          <div className="soc-modal-dialog" onClick={e => e.stopPropagation()}>
            <form onSubmit={handleCreateOt}>
              <div className="soc-modal-header">
                <h3>Đăng ký ca làm thêm ngoài giờ (OT)</h3>
                <button
                  type="button"
                  className="button-icon"
                  onClick={() => setShowOtModal(false)}
                  disabled={submittingOt}
                >
                  <X size={18} />
                </button>
              </div>

              <div className="soc-modal-body">
                <div style={{ padding: '8px 12px', background: '#eff6ff', borderRadius: '6px', fontSize: '13px', color: '#1e40af' }}>
                  ℹ️ <strong>Quy định OT:</strong> Đơn đăng ký sẽ ở trạng thái <em>Chờ duyệt (Pending)</em> và cần Quản lý / HR phê duyệt trước khi nhân viên làm việc sau ca hành chính (+20 phút ân hạn).
                </div>

                <label className="field">
                  <span>Nhân viên làm thêm</span>
                  {employees.length === 0 ? (
                    <div style={{ padding: '8px 12px', background: '#fffbeb', border: '1px solid #fef3c7', borderRadius: '6px', fontSize: '13px', color: '#92400e' }}>
                      ⚠️ Chưa tìm thấy nhân viên trong danh sách. Vui lòng kiểm tra lại kết nối hoặc thêm nhân viên tại mục <strong>Danh bạ nhân viên</strong>.
                    </div>
                  ) : (
                    <select
                      value={otEmployeeId}
                      onChange={e => setOtEmployeeId(e.target.value)}
                      required
                    >
                      <option value="">-- Chọn nhân viên làm thêm ({employees.length} nhân sự) --</option>
                      {employees.map(emp => (
                        <option key={emp.id} value={emp.id}>
                          {emp.fullName} ({emp.employeeCode})
                        </option>
                      ))}
                    </select>
                  )}
                </label>

                <label className="field">
                  <span>Ngày làm thêm</span>
                  <input
                    type="date"
                    value={otDate}
                    onChange={e => setOtDate(e.target.value)}
                    required
                  />
                </label>

                <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 12 }}>
                  <label className="field">
                    <span>Giờ bắt đầu OT</span>
                    <input
                      type="time"
                      value={otStartTime}
                      onChange={e => setOtStartTime(e.target.value)}
                      required
                    />
                  </label>

                  <label className="field">
                    <span>Giờ kết thúc OT</span>
                    <input
                      type="time"
                      value={otEndTime}
                      onChange={e => setOtEndTime(e.target.value)}
                      required
                    />
                  </label>
                </div>

                <div style={{ fontSize: '13px', color: '#0369a1', fontWeight: 600 }}>
                  ⏱️ Tổng thời lượng OT dự kiến: {calculatedHours} giờ
                </div>

                <label className="field">
                  <span>Dự án / Khối công việc</span>
                  <input
                    type="text"
                    value={otProjectName}
                    onChange={e => setOtProjectName(e.target.value)}
                    placeholder="Ví dụ: Dự án AIoT Smart Office..."
                  />
                </label>

                <label className="field">
                  <span>Lý do / Mô tả công việc chi tiết</span>
                  <textarea
                    rows={2}
                    value={otReason}
                    onChange={e => setOtReason(e.target.value)}
                    placeholder="Nhập lý do cần tăng ca ngoài giờ..."
                  />
                </label>
              </div>

              <div className="soc-modal-footer">
                <button
                  type="button"
                  className="button button-secondary"
                  onClick={() => setShowOtModal(false)}
                  disabled={submittingOt}
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  className="button button-primary"
                  disabled={submittingOt}
                >
                  {submittingOt ? 'Đang gửi…' : 'Gửi đơn đăng ký OT'}
                </button>
              </div>
            </form>
          </div>
        </div>
      ), document.body)}
    </div>
  )
}
