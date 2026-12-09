/**
 * @file KioskStandalonePage.tsx
 * @description Chế độ Kiosk Chấm công Khuôn mặt Toàn màn hình (`#/kiosk`).
 * - Không có bất kỳ nút bấm, menu, nút tải ảnh, hay lựa chọn nào — giống hoàn toàn máy chấm công thực tế.
 * - Hiển thị hình ảnh camera toàn màn hình + khung định vị khuôn mặt + thông báo kết quả chấm công ngay trên màn hình camera.
 * - Tự động chạy vòng lặp quét liên tục bằng Web Worker Ticker (650ms) và Screen Wake Lock API.
 */

import { useCallback, useEffect, useRef, useState } from 'react';
import {
  CalendarX,
  Camera,
  CheckCircle,
  ClockCountdown,
  Info,
  ShieldWarning,
  UserFocus,
  Warning,
  WifiSlash,
} from '@phosphor-icons/react';
import { testGateCheckin } from '../../services/biometricsService';
import type { Session } from '../../types/auth.types';
import type { AiGateCheckinResponse } from '../../types/biometrics.types';
import {
  KIOSK_BROADCAST_CHANNEL,
  startKioskTicker,
  type KioskBroadcastMessage,
} from '../../utils/kioskTicker';
import './kiosk-standalone.css';

type LiveScanStatus =
  | 'IDLE'
  | 'SEARCHING'
  | 'NO_FACE'
  | 'SPOOF'
  | 'NOT_MATCHED'
  | 'ON_LEAVE'
  | 'SUCCESS'
  | 'BACKEND_ERROR';

type BannerTone = 'neutral' | 'success' | 'info' | 'warning' | 'danger';
type BannerIconType =
  | 'camera'
  | 'success'
  | 'info'
  | 'early'
  | 'warning'
  | 'danger'
  | 'unknown'
  | 'leave'
  | 'offline';

function renderBannerIcon(icon: BannerIconType) {
  switch (icon) {
    case 'success':
      return <CheckCircle size={32} weight="fill" />;
    case 'info':
      return <Info size={32} weight="fill" />;
    case 'early':
      return <ClockCountdown size={32} weight="fill" />;
    case 'warning':
      return <Warning size={32} weight="fill" />;
    case 'danger':
      return <ShieldWarning size={32} weight="fill" />;
    case 'unknown':
      return <UserFocus size={32} weight="bold" />;
    case 'leave':
      return <CalendarX size={32} weight="fill" />;
    case 'offline':
      return <WifiSlash size={32} weight="bold" />;
    default:
      return <Camera size={32} weight="bold" />;
  }
}

interface WakeLockSentinelLike {
  released: boolean;
  release: () => Promise<void>;
}

export function KioskStandalonePage({ session }: { session: Session }) {
  const [clockText, setClockText] = useState<string>(() =>
    new Date().toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit', second: '2-digit' })
  );
  const [dateText, setDateText] = useState<string>(() =>
    new Date().toLocaleDateString('vi-VN', { weekday: 'long', day: '2-digit', month: '2-digit', year: 'numeric' })
  );

  const [scanStatus, setScanStatus] = useState<LiveScanStatus>('SEARCHING');
  const [bannerTone, setBannerTone] = useState<BannerTone>('neutral');
  const [statusBadge, setStatusBadge] = useState<string>('CHẾ ĐỘ TỰ ĐỘNG');
  const [statusIcon, setStatusIcon] = useState<BannerIconType>('camera');
  const [statusTitle, setStatusTitle] = useState<string>('Đang tìm khuôn mặt...');
  const [statusSub, setStatusSub] = useState<string>('Vui lòng nhìn thẳng vào chính giữa khung hình để chấm công');
  const [cooldownRemaining, setCooldownRemaining] = useState<number | null>(null);
  const [isApiPending, setIsApiPending] = useState<boolean>(false);

  const videoRef = useRef<HTMLVideoElement>(null);
  const streamRef = useRef<MediaStream | null>(null);
  const isApiPendingRef = useRef<boolean>(false);
  const cooldownRef = useRef<boolean>(false);
  const cooldownTimerRef = useRef<number | null>(null);
  const wakeLockRef = useRef<WakeLockSentinelLike | null>(null);

  const cameraId = (() => {
    const query = window.location.hash.split('?')[1] || '';
    const params = new URLSearchParams(query);
    return params.get('camera') || 'GATE_CAM_ENTRANCE_01';
  })();

  // Đồng hồ thời gian thực
  useEffect(() => {
    document.title = 'Kiosk Chấm công Khuôn mặt — Smart Office';
    const id = window.setInterval(() => {
      const now = new Date();
      setClockText(now.toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit', second: '2-digit' }));
      setDateText(now.toLocaleDateString('vi-VN', { weekday: 'long', day: '2-digit', month: '2-digit', year: 'numeric' }));
    }, 1000);
    return () => window.clearInterval(id);
  }, []);

  // Screen Wake Lock API: giữ màn hình luôn sáng
  const requestWakeLock = useCallback(async () => {
    try {
      const nav = navigator as Navigator & {
        wakeLock?: { request: (type: 'screen') => Promise<WakeLockSentinelLike> };
      };
      if (!nav.wakeLock) return;
      wakeLockRef.current = await nav.wakeLock.request('screen');
    } catch {
      // Bỏ qua nếu trình duyệt không hỗ trợ
    }
  }, []);

  useEffect(() => {
    void requestWakeLock();
    const onVis = () => {
      if (document.visibilityState === 'visible') void requestWakeLock();
    };
    document.addEventListener('visibilitychange', onVis);
    return () => {
      document.removeEventListener('visibilitychange', onVis);
      if (wakeLockRef.current && !wakeLockRef.current.released) {
        void wakeLockRef.current.release().catch(() => {});
      }
    };
  }, [requestWakeLock]);

  // Phát heartbeat qua BroadcastChannel để tab chính nhường webcam
  useEffect(() => {
    if (typeof BroadcastChannel === 'undefined') return;
    const channel = new BroadcastChannel(KIOSK_BROADCAST_CHANNEL);
    const sendHeartbeat = () => {
      const msg: KioskBroadcastMessage = {
        type: 'KIOSK_HEARTBEAT',
        cameraId,
        timestamp: Date.now(),
      };
      channel.postMessage(msg);
    };
    sendHeartbeat();
    const hb = window.setInterval(sendHeartbeat, 2500);
    const onUnload = () => {
      const closeMsg: KioskBroadcastMessage = { type: 'KIOSK_CLOSED', timestamp: Date.now() };
      channel.postMessage(closeMsg);
    };
    window.addEventListener('beforeunload', onUnload);

    return () => {
      window.clearInterval(hb);
      window.removeEventListener('beforeunload', onUnload);
      onUnload();
      channel.close();
    };
  }, [cameraId]);

  const stopWebcam = useCallback(() => {
    if (cooldownTimerRef.current) {
      window.clearInterval(cooldownTimerRef.current);
      cooldownTimerRef.current = null;
    }
    if (streamRef.current) {
      streamRef.current.getTracks().forEach((t) => t.stop());
      streamRef.current = null;
    }
    if (videoRef.current) {
      videoRef.current.srcObject = null;
    }
  }, []);

  const startWebcam = useCallback(async () => {
    stopWebcam();
    try {
      const mediaStream = await navigator.mediaDevices.getUserMedia({
        video: { width: { ideal: 1280 }, height: { ideal: 720 }, facingMode: 'user' },
      });
      streamRef.current = mediaStream;
      mediaStream.getVideoTracks().forEach((track) => {
        track.onended = () => {
          setScanStatus('IDLE');
          setStatusTitle('Camera tạm ngắt kết nối');
          setStatusSub('Đang tự động kết nối lại camera...');
          window.setTimeout(() => {
            void startWebcam();
          }, 3000);
        };
      });
      if (videoRef.current) {
        videoRef.current.srcObject = mediaStream;
        await videoRef.current.play().catch(() => {});
      }
      setScanStatus('SEARCHING');
      setStatusTitle('Sẵn sàng chấm công');
      setStatusSub('Đưa khuôn mặt vào chính giữa khung hình');
    } catch {
      setScanStatus('BACKEND_ERROR');
      setStatusTitle('Không thể truy cập Camera');
      setStatusSub('Vui lòng cấp quyền Camera cho trình duyệt và tải lại tab.');
    }
  }, [stopWebcam]);

  useEffect(() => {
    void startWebcam();
    return () => stopWebcam();
  }, [startWebcam, stopWebcam]);

  const grabVideoFrame = useCallback((): Promise<Blob | null> => {
    return new Promise((resolve) => {
      if (!videoRef.current || videoRef.current.readyState < 2) return resolve(null);
      const video = videoRef.current;
      const srcW = video.videoWidth || 640;
      const srcH = video.videoHeight || 480;
      const scale = srcW > 640 ? 640 / srcW : 1;
      const canvas = document.createElement('canvas');
      canvas.width = Math.round(srcW * scale);
      canvas.height = Math.round(srcH * scale);
      const ctx = canvas.getContext('2d');
      if (!ctx) return resolve(null);
      ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
      canvas.toBlob((b) => resolve(b), 'image/jpeg', 0.82);
    });
  }, []);

  const broadcastResult = useCallback((data: AiGateCheckinResponse) => {
    if (typeof BroadcastChannel === 'undefined') return;
    try {
      const channel = new BroadcastChannel(KIOSK_BROADCAST_CHANNEL);
      const msg: KioskBroadcastMessage = {
        type: 'KIOSK_SCAN_RECORDED',
        employeeName: data.identification?.fullName || 'Nhân viên',
        status: data.attendance?.status || data.status || 'SUCCESS',
        message: data.attendance?.message || 'Đã ghi nhận chấm công.',
        timestamp: Date.now(),
      };
      channel.postMessage(msg);
      channel.close();
    } catch {
      // Ignore broadcast errors
    }
  }, []);

  const triggerCooldown = useCallback(() => {
    cooldownRef.current = true;
    setCooldownRemaining(3);
    if (cooldownTimerRef.current) {
      window.clearInterval(cooldownTimerRef.current);
      cooldownTimerRef.current = null;
    }

    let remaining = 3;
    cooldownTimerRef.current = window.setInterval(() => {
      remaining -= 1;
      if (remaining > 0) {
        setCooldownRemaining(remaining);
      } else {
        if (cooldownTimerRef.current) {
          window.clearInterval(cooldownTimerRef.current);
          cooldownTimerRef.current = null;
        }
        setCooldownRemaining(null);
        cooldownRef.current = false;
        setScanStatus('SEARCHING');
        setBannerTone('neutral');
        setStatusBadge('CHẾ ĐỘ TỰ ĐỘNG');
        setStatusIcon('camera');
        setStatusTitle('Sẵn sàng chấm công');
        setStatusSub('Mời nhân viên tiếp theo nhìn thẳng vào camera');
      }
    }, 1000);
  }, []);

  const scanFrame = useCallback(async () => {
    if (isApiPendingRef.current || cooldownRef.current) return;
    const payload = await grabVideoFrame();
    if (!payload) return;

    isApiPendingRef.current = true;
    setIsApiPending(true);
    try {
      const data = await testGateCheckin(payload, cameraId, false);
      const isOnLeave = data.status === 'ON_LEAVE' || data.attendance?.status === 'ON_LEAVE';
      const isSuccess =
        !isOnLeave &&
        (data.status === 'CHECKED_IN_OUT' || (data.success && Boolean(data.identification?.isMatched)));
      const isSpoof =
        !isSuccess &&
        !isOnLeave &&
        (data.status === 'SPOOFING_ATTEMPT' ||
          data.liveness?.is_real === false ||
          (data.liveness_score !== undefined && data.liveness_score < 0.6));

      if (isOnLeave) {
        const empName = data.identification?.fullName || data.attendance?.employeeFullName || 'Nhân viên';
        const empCode = data.identification?.employeeCode || data.attendance?.employeeCode;
        setScanStatus('ON_LEAVE');
        setBannerTone('warning');
        setStatusBadge('ĐANG NGHỈ PHÉP');
        setStatusIcon('leave');
        setStatusTitle(empCode ? `Nhân viên: ${empName} · Mã NV: ${empCode}` : `Nhân viên: ${empName}`);
        setStatusSub(data.attendance?.message || 'Không ghi nhận chấm công trong khung giờ nghỉ phép.');
        triggerCooldown();
      } else if (isSuccess) {
        setScanStatus('SUCCESS');
        const empName = data.identification?.fullName || data.attendance?.employeeFullName || 'Nhân viên';
        const empCode = data.identification?.employeeCode || data.attendance?.employeeCode;
        const empLabel = empCode
          ? `Nhân viên: ${empName} · Mã NV: ${empCode}`
          : `Nhân viên: ${empName}`;
        const isDebounced = Boolean(data.attendance?.isDebounced);
        const scanAction = data.attendance?.scanAction;
        const backendMsg = data.attendance?.message;

        if (isDebounced || scanAction === 'ALREADY_CHECKED_IN' || scanAction === 'ALREADY_CHECKED_OUT') {
          setBannerTone('info');
          setStatusBadge('ĐÃ CHẤM CÔNG TRƯỚC ĐÓ');
          setStatusIcon('info');
          setStatusTitle(empLabel);
          setStatusSub(backendMsg || 'Bạn đã chấm công trước đó rồi.');
        } else if (scanAction === 'CHECK_OUT_EARLY' || data.attendance?.status === 'EARLY_LEAVE') {
          const earlyM = data.attendance?.earlyLeaveMinutes ? ` (-${data.attendance.earlyLeaveMinutes} PHÚT)` : '';
          setBannerTone('warning');
          setStatusBadge(`RA CA VỀ SỚM${earlyM}`);
          setStatusIcon('early');
          setStatusTitle(empLabel);
          setStatusSub(backendMsg || 'Đã ghi nhận giờ ra ca về sớm.');
        } else if (scanAction === 'CHECK_OUT_ON_TIME') {
          setBannerTone('success');
          setStatusBadge('RA CA ĐÚNG GIỜ');
          setStatusIcon('success');
          setStatusTitle(empLabel);
          setStatusSub(backendMsg || 'Đã ghi nhận ra ca thành công!');
        } else if (data.attendance?.status === 'LATE') {
          const lateM = data.attendance.lateMinutes ? ` (+${data.attendance.lateMinutes} PHÚT)` : '';
          setBannerTone('warning');
          setStatusBadge(`VÀO CA ĐI MUỘN${lateM}`);
          setStatusIcon('warning');
          setStatusTitle(empLabel);
          setStatusSub(backendMsg || 'Đã ghi nhận vào ca đi muộn.');
        } else {
          setBannerTone('success');
          setStatusBadge('CHẤM CÔNG THÀNH CÔNG');
          setStatusIcon('success');
          setStatusTitle(empLabel);
          setStatusSub(backendMsg || 'Đã ghi nhận vào ca đúng giờ.');
        }

        broadcastResult(data);
        triggerCooldown();
      } else if (isSpoof) {
        setScanStatus('SPOOF');
        setBannerTone('danger');
        setStatusBadge('CẢNH BÁO AN NINH');
        setStatusIcon('danger');
        setStatusTitle('PHÁT HIỆN GIẢ MẠO KHUÔN MẶT');
        setStatusSub('Không chấp nhận ảnh chụp hoặc màn hình điện thoại. Vui lòng dùng khuôn mặt thật.');
      } else {
        setScanStatus('NOT_MATCHED');
        setBannerTone('warning');
        setStatusBadge('KHÔNG KHỚP DỮ LIỆU');
        setStatusIcon('unknown');
        setStatusTitle('Chưa nhận diện được nhân viên');
        setStatusSub('Khuôn mặt chưa khớp trong hệ thống. Vui lòng nhìn thẳng vào camera.');
      }
    } catch (err: unknown) {
      const status = (err as { status?: number })?.status;
      const msg = err instanceof Error ? err.message : String(err);
      const isNoFace = status === 422 || msg.includes('Không tìm thấy khuôn mặt') || msg.includes('khuôn mặt');
      const isBackendError =
        status === 502 ||
        status === 503 ||
        msg.includes('10061') ||
        msg.includes('refused') ||
        msg.includes('Failed to fetch');

      if (isNoFace) {
        setScanStatus('NO_FACE');
        setBannerTone('neutral');
        setStatusBadge('CHẾ ĐỘ TỰ ĐỘNG');
        setStatusIcon('camera');
        setStatusTitle('Sẵn sàng chấm công');
        setStatusSub('Vui lòng đứng thẳng và nhìn vào giữa khung hình');
      } else if (isBackendError) {
        setScanStatus('BACKEND_ERROR');
        setBannerTone('warning');
        setStatusBadge('LỖI KẾT NỐI');
        setStatusIcon('offline');
        setStatusTitle('Mất kết nối máy chủ');
        setStatusSub('Không thể kết nối tới Backend / AI Service.');
      }
    } finally {
      isApiPendingRef.current = false;
      setIsApiPending(false);
    }
  }, [grabVideoFrame, cameraId, triggerCooldown, broadcastResult]);

  // Vòng lặp quét tự động 650ms bằng Web Worker Ticker
  useEffect(() => {
    const ticker = startKioskTicker(650, () => {
      if (!cooldownRef.current && !isApiPendingRef.current) {
        void scanFrame();
      }
    });
    return () => ticker.stop();
  }, [scanFrame]);

  const guideBorderColor = (() => {
    if (bannerTone === 'info') return '#38BDF8';
    switch (scanStatus) {
      case 'SUCCESS':
        return bannerTone === 'warning' ? '#FBBF24' : '#34D399';
      case 'ON_LEAVE':
      case 'NOT_MATCHED':
      case 'BACKEND_ERROR':
        return '#FBBF24';
      case 'SPOOF':
        return '#F87171';
      case 'NO_FACE':
        return 'rgba(148, 163, 184, 0.8)';
      default:
        return isApiPending ? '#38BDF8' : 'rgba(255, 255, 255, 0.85)';
    }
  })();

  const bannerToneClass = bannerTone === 'neutral' ? '' : `status-${bannerTone}`;

  return (
    <div className="kiosk-fullscreen-shell" data-operator={session.user.username}>
      <video ref={videoRef} playsInline muted className="kiosk-fullscreen-video" />
      <div className="kiosk-fullscreen-scrim" />

      {/* Góc trên: Trạng thái Kiosk & Đồng hồ */}
      <div className="kiosk-hud-top">
        <div className="kiosk-hud-badge">
          <span className="kiosk-rec-dot" />
          <span>MÁY CHẤM CÔNG KHUÔN MẶT · {cameraId}</span>
        </div>

        <div className="kiosk-hud-clock-box">
          <div className="kiosk-hud-clock">{clockText}</div>
          <div className="kiosk-hud-date">{dateText}</div>
        </div>
      </div>

      {/* Khung Oval định vị khuôn mặt */}
      <div className="kiosk-oval-guide" style={{ borderColor: guideBorderColor }} />

      {/* Thông báo kết quả chấm công ngay trên màn hình camera */}
      <div className="kiosk-hud-bottom">
        <div className={`kiosk-status-banner ${bannerToneClass}`} role="status" aria-live="polite">
          <div className="kiosk-status-icon-wrap" aria-hidden="true">
            {renderBannerIcon(statusIcon)}
          </div>
          <div className="kiosk-status-content">
            <span className="kiosk-status-pill">{statusBadge}</span>
            <div className="kiosk-status-title">{statusTitle}</div>
            <div className="kiosk-status-sub">{statusSub}</div>
          </div>

          {cooldownRemaining !== null && (
            <div className="kiosk-cooldown-bar">
              <div
                className="kiosk-cooldown-bar-fill"
                style={{ width: `${Math.max(0, (cooldownRemaining / 3) * 100)}%` }}
              />
            </div>
          )}
        </div>

        {cooldownRemaining !== null && (
          <div className="kiosk-cooldown-pill">
            Sẵn sàng cho người tiếp theo sau {cooldownRemaining}s...
          </div>
        )}
      </div>
    </div>
  );
}
