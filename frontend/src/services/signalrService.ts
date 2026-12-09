/**
 * @file signalrService.ts
 * @description Dịch vụ kết nối WebSocket thời gian thực qua Microsoft SignalR tới `OccupancyHub` của Backend .NET.
 *
 * Kiến trúc hoạt động:
 * - Duy trì một kết nối đơn bản (Singleton `signalrService`) dùng chung cho mọi trang (Sơ đồ chỗ ngồi, Chấm công, SOC An ninh, Tổng quan).
 * - Tự động nhận diện môi trường chạy qua cổng Nginx Gateway (cổng 80 / đường dẫn tương đối `/hubs/occupancy`) hoặc kết nối thẳng tới cổng Backend dev (`5155`).
 * - Hỗ trợ tự động kết nối lại theo bậc thang trễ `[0ms, 2s, 5s, 10s, 30s]` khi mạng chập chờn.
 * - Triển khai mô hình Pub/Sub bằng `Set` listener cho 5 nhóm sự kiện nghiệp vụ và trạng thái đường truyền; mỗi hàm đăng ký trả về hàm dọn dẹp (`unsubscribe`) dùng trực tiếp trong `useEffect`.
 */

import {
  HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
} from '@microsoft/signalr'
import type {
  SeatStateChangedEvent,
  ProlongedAbsenceAlertEvent,
  WrongSeatAlertEvent,
  SeatAbsenceReturnedEvent,
} from '../types/occupancy.types'

const configuredBase = (import.meta.env.VITE_BACKEND_API_URL || 'http://localhost:5155').replace(/\/+$/, '')
const backendBase = configuredBase.replace(/\/api\/v1$/i, '')

/**
 * Xác định URL kết nối tới SignalR Hub tùy theo môi trường triển khai:
 * - Khi truy cập qua cổng chuẩn HTTP (Nginx Reverse Proxy cổng 80), dùng đường dẫn tương đối `/hubs/occupancy` để đi qua cùng origin.
 * - Khi chạy Vite dev server (ví dụ cổng 5173/3000), trỏ trực tiếp sang `backendBase` để tránh lỗi định tuyến proxy.
 */
function resolveHubUrl(): string {
  if (typeof window !== 'undefined' && (window.location.port === '' || window.location.port === '80')) {
    return '/hubs/occupancy'
  }
  return `${backendBase}/hubs/occupancy`
}

export type ConnectionStateListener = (state: HubConnectionState) => void
export type SeatStateListener = (event: SeatStateChangedEvent) => void
export type ProlongedAbsenceListener = (event: ProlongedAbsenceAlertEvent) => void
export type WrongSeatListener = (event: WrongSeatAlertEvent) => void
export type SeatAbsenceReturnedListener = (event: SeatAbsenceReturnedEvent) => void

/** Sự kiện đẩy tức thời khi có nhân viên quẹt mặt qua cổng hoặc hệ thống chốt vắng mặt. */
export interface AttendanceRecordedEvent {
  eventId: string
  occurredOnUtc: string
  attendanceLogId: string
  employeeId: string
  employeeCode: string
  departmentId: string
  workDate: string
  status: string
  lateMinutes: number
  isFirstCheckInOfDay: boolean
  actionType?: string
  reason?: string
}
export type AttendanceRecordedListener = (event: AttendanceRecordedEvent) => void

/** Sự kiện đẩy tức thời khi phát hiện xâm nhập ngoài giờ hoặc sự cố an ninh trên camera SOC. */
export interface SecurityAlertEvent {
  eventId: string
  occurredOnUtc: string
  incidentId: string
  cameraId: string
  departmentId?: string
  detectedEmployeeId?: string
  alertLevel: string
  snapshotObjectKey?: string
  incidentType?: string
  seatCode?: string
  actionSummary?: string
  description?: string
}
export type SecurityAlertListener = (event: SecurityAlertEvent) => void

/**
 * Lớp quản lý vòng đời kết nối SignalR, đăng ký nhóm phòng ban (Hub Groups) và phân phối sự kiện thời gian thực.
 */
export class OccupancySignalRService {
  private connection: HubConnection | null = null
  private stateListeners = new Set<ConnectionStateListener>()
  private seatStateListeners = new Set<SeatStateListener>()
  private prolongedAbsenceListeners = new Set<ProlongedAbsenceListener>()
  private wrongSeatListeners = new Set<WrongSeatListener>()
  private attendanceRecordedListeners = new Set<AttendanceRecordedListener>()
  private securityAlertListeners = new Set<SecurityAlertListener>()
  private seatAbsenceReturnedListeners = new Set<SeatAbsenceReturnedListener>()
  private activeToken: string | null = null

  /** Trả về trạng thái kết nối hiện tại của Hub (`Connected`, `Connecting`, `Reconnecting`, `Disconnected`). */
  public getConnectionState(): HubConnectionState {
    return this.connection?.state ?? HubConnectionState.Disconnected
  }

  /**
   * Khởi tạo và mở kết nối tới `OccupancyHub` nếu chưa kết nối.
   * An toàn khi nhiều component gọi đồng thời (idempotent khi đang `Connected` hoặc `Connecting`).
   */
  public async start(token?: string): Promise<void> {
    if (token) {
      this.activeToken = token
    }

    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      return
    }

    if (this.connection && this.connection.state === HubConnectionState.Connecting) {
      return
    }

    const hubUrl = resolveHubUrl()

    this.connection = new HubConnectionBuilder()
      .withUrl(hubUrl, {
        accessTokenFactory: () => this.activeToken || '',
      })
      .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
      .configureLogging(LogLevel.Warning)
      .build()

    this.connection.onreconnecting(() => {
      this.notifyState(HubConnectionState.Reconnecting)
    })

    this.connection.onreconnected(() => {
      this.notifyState(HubConnectionState.Connected)
    })

    this.connection.onclose(() => {
      this.notifyState(HubConnectionState.Disconnected)
    })

    // Lắng nghe sự kiện SeatStateChanged
    this.connection.on('SeatStateChanged', (event: SeatStateChangedEvent) => {
      this.seatStateListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in seatStateListener', err)
        }
      })
    })

    // Lắng nghe sự kiện ProlongedAbsenceAlert
    this.connection.on('ProlongedAbsenceAlert', (event: ProlongedAbsenceAlertEvent) => {
      this.prolongedAbsenceListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in prolongedAbsenceListener', err)
        }
      })
    })

    // Lắng nghe sự kiện WrongSeatAlert
    this.connection.on('WrongSeatAlert', (event: WrongSeatAlertEvent) => {
      this.wrongSeatListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in wrongSeatListener', err)
        }
      })
    })

    // Lắng nghe sự kiện AttendanceRecorded (Chấm công vào/ra ca, chốt vắng mặt)
    this.connection.on('AttendanceRecorded', (event: AttendanceRecordedEvent) => {
      this.attendanceRecordedListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in attendanceRecordedListener', err)
        }
      })
    })

    // Lắng nghe sự kiện SecurityAlert (Cảnh báo an ninh SOC)
    this.connection.on('SecurityAlert', (event: SecurityAlertEvent) => {
      this.securityAlertListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in securityAlertListener', err)
        }
      })
    })

    // Lắng nghe sự kiện SeatAbsenceReturned (Nhân viên quay lại bàn sau phiên rời chỗ quá hạn)
    this.connection.on('SeatAbsenceReturned', (event: SeatAbsenceReturnedEvent) => {
      this.seatAbsenceReturnedListeners.forEach(listener => {
        try {
          listener(event)
        } catch (err) {
          console.error('[SignalR] Error in seatAbsenceReturnedListener', err)
        }
      })
    })

    try {
      await this.connection.start()
      this.notifyState(HubConnectionState.Connected)
    } catch (err) {
      this.notifyState(HubConnectionState.Disconnected)
      console.warn('[SignalR] Could not connect to OccupancyHub:', err)
      throw err
    }
  }

  /** Ngắt kết nối chủ động khỏi SignalR Hub (dùng khi người dùng đăng xuất). */
  public async stop(): Promise<void> {
    if (this.connection) {
      try {
        await this.connection.stop()
      } catch {
        // Bỏ qua lỗi đóng socket khi teardown phiên
      } finally {
        this.connection = null
        this.notifyState(HubConnectionState.Disconnected)
      }
    }
  }

  /** Tham gia kênh nhận thông báo giới hạn riêng cho một phòng ban cụ thể (`DEPT_LEAD` hoặc bộ lọc phòng ban). */
  public async joinDepartmentGroup(departmentId: string): Promise<void> {
    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      try {
        await this.connection.invoke('JoinDepartmentGroup', departmentId)
      } catch (err) {
        console.warn(`[SignalR] Failed to join department group ${departmentId}:`, err)
      }
    }
  }

  /** Rời khỏi kênh thông báo của phòng ban trước đó khi người dùng chuyển bộ lọc. */
  public async leaveDepartmentGroup(departmentId: string): Promise<void> {
    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      try {
        await this.connection.invoke('LeaveDepartmentGroup', departmentId)
      } catch (err) {
        console.warn(`[SignalR] Failed to leave department group ${departmentId}:`, err)
      }
    }
  }

  /** Đăng ký nhận luồng sự kiện tổng quan toàn công ty (dành cho `ADMIN`, `HR`, `SECURITY`). */
  public async joinOverviewGroup(role: string = 'ADMIN'): Promise<void> {
    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      try {
        await this.connection.invoke('JoinOverviewGroup', role)
      } catch (err) {
        console.warn(`[SignalR] Failed to join overview group role ${role}:`, err)
      }
    }
  }

  /** Đăng ký theo dõi sự thay đổi trạng thái đường truyền; phát ngay trạng thái hiện tại khi vừa đăng ký. */
  public onConnectionState(listener: ConnectionStateListener): () => void {
    this.stateListeners.add(listener)
    listener(this.getConnectionState())
    return () => this.stateListeners.delete(listener)
  }

  /** Đăng ký nhận sự kiện thay đổi trạng thái bàn làm việc (`EMPTY` / `OCCUPIED` / `AWAY`). */
  public onSeatStateChanged(listener: SeatStateListener): () => void {
    this.seatStateListeners.add(listener)
    return () => this.seatStateListeners.delete(listener)
  }

  /** Đăng ký nhận cảnh báo nhân viên rời vị trí quá ngưỡng thời gian quy định (`AWAY` kéo dài). */
  public onProlongedAbsence(listener: ProlongedAbsenceListener): () => void {
    this.prolongedAbsenceListeners.add(listener)
    return () => this.prolongedAbsenceListeners.delete(listener)
  }

  /** Đăng ký nhận cảnh báo ngồi nhầm chỗ so với bàn được phân công. */
  public onWrongSeat(listener: WrongSeatListener): () => void {
    this.wrongSeatListeners.add(listener)
    return () => this.wrongSeatListeners.delete(listener)
  }

  /** Đăng ký nhận sự kiện bản ghi chấm công mới phát sinh trong ngày. */
  public onAttendanceRecorded(listener: AttendanceRecordedListener): () => void {
    this.attendanceRecordedListeners.add(listener)
    return () => this.attendanceRecordedListeners.delete(listener)
  }

  /** Đăng ký nhận cảnh báo an ninh tức thời từ hệ thống camera trực đêm. */
  public onSecurityAlert(listener: SecurityAlertListener): () => void {
    this.securityAlertListeners.add(listener)
    return () => this.securityAlertListeners.delete(listener)
  }

  /** Đăng ký nhận thông báo khi nhân viên quay lại chỗ ngồi sau phiên rời chỗ quá hạn. */
  public onSeatAbsenceReturned(listener: SeatAbsenceReturnedListener): () => void {
    this.seatAbsenceReturnedListeners.add(listener)
    return () => this.seatAbsenceReturnedListeners.delete(listener)
  }

  /** Phát thông báo trạng thái kết nối tới toàn bộ listener, cô lập lỗi từng callback để không làm đứt chuỗi. */
  private notifyState(state: HubConnectionState): void {
    this.stateListeners.forEach(listener => {
      try {
        listener(state)
      } catch (err) {
        console.error('[SignalR] Error in stateListener', err)
      }
    })
  }
}

// Singleton instance dùng chung toàn ứng dụng
export const signalrService = new OccupancySignalRService()
