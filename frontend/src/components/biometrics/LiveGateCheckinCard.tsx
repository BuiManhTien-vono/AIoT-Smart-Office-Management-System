/**
 * @file LiveGateCheckinCard.tsx
 * @description Thiết bị đầu cuối Kiosk Chấm công Khuôn mặt Trực tiếp (AI Face Check-in Terminal) nhúng trên trình duyệt.
 *
 * Luồng xử lý Kiosk khép kín:
 * - Duy trì vòng lặp quét liên tục (`650ms`/nhịp) thu khung hình nén nhẹ `640px` gửi sang Python AI (`testGateCheckin`).
 * - Phân tách minh bạch 5 trạng thái phản hồi thị giác (màu viền khung oval + huy hiệu hướng dẫn):
 *   1. `SUCCESS`: Người thật (MiniFASNet-V2 `liveness >= 0.6`) + khớp danh tính ArcFace 1:N -> kích hoạt đếm ngược nghỉ `3 giây` (`cooldown`) hiển thị kết quả vào/ra ca, đi muộn hoặc chống dập lặp (`isDebounced`), sau đó tự động mở khóa đón người kế tiếp.
 *   2. `SPOOF`: Cảnh báo đỏ khi phát hiện đưa ảnh in / màn hình điện thoại giả mạo trước ống kính.
 *   3. `NOT_MATCHED`: Người thật nhưng chưa đăng ký sinh trắc trong CSDL.
 *   4. `NO_FACE` / `SEARCHING`: Chưa có người đứng vào vùng nhận diện.
 *   5. `BACKEND_ERROR`: Tách biệt rõ lỗi mất kết nối Backend .NET/DB với lỗi nhận diện khuôn mặt.
 */

import { useState, useRef, useEffect, useCallback } from 'react';
import { Icon } from '../common/Icon';
import { testGateCheckin } from '../../services/biometricsService';
import { openKioskWindow, readSession } from '../../services/sessionStore';
import type { Session } from '../../types/auth.types';
import type { AiGateCheckinResponse } from '../../types/biometrics.types';
import {
  KIOSK_BROADCAST_CHANNEL,
  startKioskTicker,
  type KioskBroadcastMessage,
} from '../../utils/kioskTicker';

type LiveScanStatus =
  | 'IDLE'
  | 'SEARCHING'
  | 'NO_FACE'
  | 'SPOOF'
  | 'NOT_MATCHED'
  | 'ON_LEAVE'
  | 'SUCCESS'
  | 'BACKEND_ERROR';

interface LiveGateCheckinCardProps {
  session?: Session | null;
  standaloneMode?: boolean;
  initialCameraId?: string;
  onScanSuccess?: (data: AiGateCheckinResponse) => void;
}

export function LiveGateCheckinCard({
  session = null,
  standaloneMode = false,
  initialCameraId = 'GATE_CAM_ENTRANCE_01',
  onScanSuccess,
}: LiveGateCheckinCardProps = {}) {
  const [useWebcam, setUseWebcam] = useState<boolean>(true);
  const [remoteKioskActive, setRemoteKioskActive] = useState<boolean>(false);
  // Scan mode: 'auto' (luôn quét liên tục) or 'manual' (quét khi bấm nút)
  const [scanMode, setScanMode] = useState<'auto' | 'manual'>('auto');
  const [isScanning, setIsScanning] = useState<boolean>(true);
  const [isApiPending, setIsApiPending] = useState<boolean>(false);
  const isApiPendingRef = useRef<boolean>(false);

  // Status phản hồi thời gian thực
  const [scanStatus, setScanStatus] = useState<LiveScanStatus>('SEARCHING');
  const [statusMessage, setStatusMessage] = useState<string>('Đang tìm khuôn mặt...');
  const [cooldownRemaining, setCooldownRemaining] = useState<number | null>(null);

  const streamRef = useRef<MediaStream | null>(null);
  const videoRef = useRef<HTMLVideoElement>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);

  const [cameraId, setCameraId] = useState<string>(initialCameraId);
  const [result, setResult] = useState<AiGateCheckinResponse | null>(null);

  // Cooldown timer ref sau khi nhận diện thành công
  const cooldownRef = useRef<boolean>(false);
  const cooldownTimerRef = useRef<number | null>(null);

  // Stop webcam
  const stopWebcam = useCallback(() => {
    if (cooldownTimerRef.current) {
      window.clearInterval(cooldownTimerRef.current);
      cooldownTimerRef.current = null;
    }
    if (streamRef.current) {
      streamRef.current.getTracks().forEach((track) => track.stop());
      streamRef.current = null;
    }
    if (videoRef.current) {
      videoRef.current.srcObject = null;
    }
  }, []);

  // Start webcam
  const startWebcam = useCallback(async () => {
    stopWebcam();
    try {
      const mediaStream = await navigator.mediaDevices.getUserMedia({
        video: { width: { ideal: 1280 }, height: { ideal: 720 }, facingMode: 'user' },
      });
      streamRef.current = mediaStream;
      if (standaloneMode) {
        mediaStream.getVideoTracks().forEach((track) => {
          track.onended = () => {
            setStatusMessage('Webcam tạm ngắt kết nối. Đang tự động kết nối lại...');
            window.setTimeout(() => {
              void startWebcam();
            }, 3000);
          };
        });
      }
      if (videoRef.current) {
        videoRef.current.srcObject = mediaStream;
        await videoRef.current.play().catch(() => {});
      }
      setScanStatus('SEARCHING');
      setStatusMessage('Camera sẵn sàng. Đang quét liên tục...');
    } catch (err) {
      console.error('Camera access error:', err);
      setScanStatus('IDLE');
      setStatusMessage('Không thể mở Webcam. Vui lòng cấp quyền camera hoặc tải ảnh từ máy tính.');
      setUseWebcam(false);
    }
  }, [stopWebcam, standaloneMode]);

  // Nếu ở chế độ nhúng (không phải tab Kiosk độc lập), tự phát hiện tab Kiosk độc lập để tránh xung đột Webcam
  useEffect(() => {
    if (standaloneMode || typeof BroadcastChannel === 'undefined') return;
    const channel = new BroadcastChannel(KIOSK_BROADCAST_CHANNEL);
    let lastHeartbeat = 0;

    channel.onmessage = (evt: MessageEvent<KioskBroadcastMessage>) => {
      const msg = evt.data;
      if (!msg) return;
      if (msg.type === 'KIOSK_HEARTBEAT') {
        lastHeartbeat = Date.now();
        setRemoteKioskActive(true);
        setUseWebcam(false);
      } else if (msg.type === 'KIOSK_CLOSED') {
        lastHeartbeat = 0;
        setRemoteKioskActive(false);
      }
    };

    const watchdog = window.setInterval(() => {
      if (lastHeartbeat > 0 && Date.now() - lastHeartbeat > 7000) {
        lastHeartbeat = 0;
        setRemoteKioskActive(false);
      }
    }, 3000);

    return () => {
      window.clearInterval(watchdog);
      channel.close();
    };
  }, [standaloneMode]);

  useEffect(() => {
    if (useWebcam) {
      void startWebcam();
    } else {
      stopWebcam();
    }
    return () => {
      stopWebcam();
    };
  }, [useWebcam, startWebcam, stopWebcam]);

  // Grab frame from video as Blob (thu gọn về chuẩn 640px để gửi siêu tốc qua mạng)
  const grabVideoFrame = useCallback((): Promise<Blob | null> => {
    return new Promise((resolve) => {
      if (!videoRef.current || videoRef.current.readyState < 2) {
        return resolve(null);
      }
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

  // Perform continuous gate checkin scan
  const scanFrame = useCallback(async (blob?: Blob, isManualTrigger = false) => {
    if (isApiPendingRef.current || cooldownRef.current) return;

    let payload = blob;
    if (!payload && useWebcam) {
      payload = (await grabVideoFrame()) || undefined;
    }

    if (!payload) return;

    isApiPendingRef.current = true;
    setIsApiPending(true);
    try {
      const isAttempt = isManualTrigger || scanMode === 'manual' || Boolean(blob);
      const data = await testGateCheckin(payload, cameraId, isAttempt);
      setResult(data);

      const isOnLeave =
        data.status === 'ON_LEAVE' || data.attendance?.status === 'ON_LEAVE';

      const isSuccess =
        !isOnLeave &&
        (data.status === 'CHECKED_IN_OUT' ||
          (data.success && Boolean(data.identification?.isMatched)));

      const isSpoof =
        !isSuccess &&
        !isOnLeave &&
        (data.status === 'SPOOFING_ATTEMPT' ||
          data.liveness?.is_real === false ||
          (data.liveness_score !== undefined && data.liveness_score < 0.6));

      const triggerKioskCooldown = () => {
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
            setResult(null); // Xóa bảng kết quả người cũ để sẵn sàng hiển thị người mới
            setScanStatus('SEARCHING');
            setStatusMessage('Sẵn sàng quét người tiếp theo...');
            if (scanMode === 'manual') {
              setIsScanning(false);
            }
          }
        }, 1000);
      };

      // TRƯỜNG HỢP 0: NHÂN VIÊN ĐANG TRONG THỜI GIAN NGHỈ PHÉP -> KHÔNG GHI NHẬN CHẤM CÔNG
      if (isOnLeave) {
        setScanStatus('ON_LEAVE');
        setStatusMessage(
          data.attendance?.message || 'Nhân viên đang trong thời gian nghỉ phép'
        );
        triggerKioskCooldown();
      }
      // TRƯỜNG HỢP 1: THÀNH CÔNG (Người thật & Khớp nhân viên)
      else if (isSuccess) {
        setScanStatus('SUCCESS');
        const empName = data.identification?.fullName || 'Nhân viên';
        const isDebounced = Boolean(data.attendance?.isDebounced);
        const scanAction = data.attendance?.scanAction;
        const backendMsg = data.attendance?.message;

        if (isDebounced || scanAction === 'ALREADY_CHECKED_IN' || scanAction === 'ALREADY_CHECKED_OUT') {
          setStatusMessage(
            backendMsg
              ? `${empName}: ${backendMsg}`
              : `${empName} đã chấm công trước đó. Chuẩn bị người tiếp theo...`
          );
        } else if (scanAction === 'CHECK_OUT_EARLY' || data.attendance?.status === 'EARLY_LEAVE') {
          const earlyM = data.attendance?.earlyLeaveMinutes ? ` (${data.attendance.earlyLeaveMinutes} phút)` : '';
          setStatusMessage(`⏳ RA CA VỀ SỚM: ${empName}${earlyM}!`);
        } else if (scanAction === 'CHECK_OUT_ON_TIME') {
          setStatusMessage(`✅ RA CA ĐÚNG GIỜ: ${empName}!`);
        } else if (data.attendance?.status === 'LATE') {
          const lateM = data.attendance.lateMinutes ? ` (${data.attendance.lateMinutes} phút)` : '';
          setStatusMessage(`⚠️ VÀO CA ĐI MUỘN: ${empName}${lateM}!`);
        } else {
          setStatusMessage(`✅ ĐIỂM DANH THÀNH CÔNG: ${empName}!`);
        }

        onScanSuccess?.(data);

        // Tạm dừng 3s đếm ngược hiển thị kết quả, rồi TỰ ĐỘNG QUÉT TIẾP NGƯỜI MỚI (chế độ Kiosk Auto)
        triggerKioskCooldown();
      }
      // TRƯỜNG HỢP 2: PHÁT HIỆN GIẢ MẠO (Không phải người thật)
      else if (isSpoof) {
        setScanStatus('SPOOF');
        setStatusMessage('CẢNH BÁO: ĐÂY KHÔNG PHẢI NGƯỜI THẬT! Phát hiện ảnh chụp/màn hình giả mạo.');
        // VẪN TIẾP TỤC QUÉT ở frame tiếp theo (không dừng) cho đến khi người thật bước vào
      }
      // TRƯỜNG HỢP 3: NGƯỜI THẬT NHƯNG CHƯA KHỚP NHÂN VIÊN
      else {
        setScanStatus('NOT_MATCHED');
        setStatusMessage('Người thật, nhưng không tìm thấy nhân viên trong CSDL. Tiếp tục quét...');
        // VẪN TIẾP TỤC QUÉT ở frame tiếp theo
      }
    } catch (err: unknown) {
      const status = (err as { status?: number })?.status;
      const msg = err instanceof Error ? err.message : String(err);
      const isNoFace =
        status === 422 ||
        msg.includes('Không tìm thấy khuôn mặt') ||
        msg.includes('khu\u00f4n m\u1eb7t') ||
        msg.includes('khuôn mặt');

      const isBackendError =
        status === 502 ||
        status === 503 ||
        msg.includes('10061') ||
        msg.includes('refused') ||
        msg.includes('502') ||
        msg.includes('urlopen error') ||
        msg.includes('Failed to fetch');

      // TRƯỜNG HỢP 4: KHÔNG PHÁT HIỆN ĐƯỢC KHUÔN MẶT
      if (isNoFace) {
        setScanStatus('NO_FACE');
        setStatusMessage('Không phát hiện khuôn mặt. Vui lòng nhìn thẳng vào khung oval.');
        setResult(null);
      } else if (isBackendError) {
        // TRƯỜNG HỢP 5: MẤT KẾT NỐI TỚI BACKEND / CSDL
        setScanStatus('BACKEND_ERROR');
        setStatusMessage('Đã nhận diện người thật, nhưng không kết nối được Backend (.NET / CSDL).');
      } else {
        // Giữ thông báo hiện tại nếu đang hiển thị kết quả phân tích
        setStatusMessage((prev) =>
          prev.includes('CẢNH BÁO') || prev.includes('XÁC THỰC') ? prev : 'Đang kết nối nhận diện...'
        );
      }
    } finally {
      isApiPendingRef.current = false;
      setIsApiPending(false);
    }
  }, [useWebcam, grabVideoFrame, cameraId, scanMode, onScanSuccess]);

  // Vòng lặp tự động quét liên tục thời gian thực (dùng Web Worker Ticker để không bị throttle khi tab ở nền)
  useEffect(() => {
    if (!useWebcam) return;

    const ticker = startKioskTicker(650, () => {
      const shouldRun = scanMode === 'auto' || isScanning;
      if (shouldRun && !cooldownRef.current && !isApiPendingRef.current) {
        void scanFrame();
      }
    });

    return () => {
      ticker.stop();
    };
  }, [useWebcam, scanMode, isScanning, scanFrame]);

  // Xử lý tải ảnh chấm công thủ công từ máy tính (dùng khi không có webcam hoặc để kiểm thử)
  const handleFileUpload = (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    if (!file) return;
    setResult(null);
    void scanFrame(file, true);
  };

  // Trích xuất điểm thực thể sống (MiniFASNet-V2) và trạng thái khớp danh tính từ phản hồi AI
  const livenessScore = result?.liveness?.real_score ?? result?.liveness_score ?? 0;
  const isReal =
    result?.status === 'CHECKED_IN_OUT'
      ? true
      : (result?.liveness?.is_real ?? (livenessScore >= 0.6));
  const isMatched =
    Boolean(result?.identification?.isMatched) || result?.status === 'CHECKED_IN_OUT';

  // Chọn màu viền khung oval theo 5 trạng thái nhận diện trực quan cho người đứng trước Kiosk
  const getGuideBorderColor = () => {
    switch (scanStatus) {
      case 'SUCCESS':
        return '#10B981'; // Green
      case 'ON_LEAVE':
      case 'NOT_MATCHED':
      case 'BACKEND_ERROR':
        return '#F59E0B'; // Amber
      case 'SPOOF':
        return '#EF4444'; // Red
      case 'NO_FACE':
        return '#94A3B8'; // Slate/gray indicator for no face
      default:
        return isApiPending ? '#2563EB' : 'rgba(255, 255, 255, 0.85)';
    }
  };

  return (
    <div className="panel gate-card">
      {/* Header */}
      <div className="gate-card-header">
        <div className="gate-header-title">
          <div className="gate-icon-badge">
            <Icon name="camera" size={22} />
          </div>
          <div>
            <h3>Cổng Chấm công Sinh trắc học (AI Face Check-in)</h3>
            <p className="muted" style={{ margin: 0, fontSize: '0.8125rem' }}>
              Quét liên tục đến khi thành công hoặc bạn dừng lại: Tự động phân biệt người thật MiniFASNet-V2 và đối sánh ArcFace 1:N.
            </p>
          </div>
        </div>

        {/* Camera Select */}
        <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
          <label htmlFor="gate-cam-id" style={{ fontSize: '0.75rem', fontWeight: 700, color: 'var(--color-muted-foreground)' }}>
            CỔNG:
          </label>
          <select
            id="gate-cam-id"
            value={cameraId}
            onChange={(e) => setCameraId(e.target.value)}
            style={{ minHeight: '32px', padding: '2px 8px', fontSize: '0.8125rem' }}
          >
            <option value="GATE_CAM_ENTRANCE_01">Cổng chính vào (Cam 01)</option>
            <option value="GATE_CAM_EXIT_02">Cổng phụ ra (Cam 02)</option>
            <option value="KIOSK_LOBBY_01">Kiosk sảnh lễ tân</option>
          </select>
        </div>
      </div>

      {/* Control Bar: Mode Toggle & Source Switch */}
      <div
        style={{
          display: 'flex',
          justifyContent: 'space-between',
          alignItems: 'center',
          flexWrap: 'wrap',
          gap: '12px',
          background: 'var(--status-neutral-soft)',
          padding: '10px 16px',
          borderRadius: '8px',
          marginBottom: '16px',
        }}
      >
        {/* Toggle Switch between Auto and Manual */}
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
          <span style={{ fontSize: '0.875rem', fontWeight: 600 }}>CHẾ ĐỘ QUÉT:</span>
          <div style={{ display: 'inline-flex', background: 'var(--color-surface)', padding: '2px', borderRadius: '8px', border: '1px solid var(--color-border)' }}>
            <button
              type="button"
              className={`button ${scanMode === 'auto' ? 'button-primary' : 'button-secondary'}`}
              style={{ minHeight: '30px', padding: '2px 14px', fontSize: '0.8125rem', border: 'none' }}
              onClick={() => {
                setScanMode('auto');
                setIsScanning(true);
              }}
            >
              ● Luôn tự động quét (Auto)
            </button>
            <button
              type="button"
              className={`button ${scanMode === 'manual' ? 'button-primary' : 'button-secondary'}`}
              style={{ minHeight: '30px', padding: '2px 14px', fontSize: '0.8125rem', border: 'none' }}
              onClick={() => {
                setScanMode('manual');
                setIsScanning(false);
              }}
            >
              ○ Quét khi bấm nút (Manual)
            </button>
          </div>
        </div>

        {/* Camera or File Source + Tùy chọn mở Tab Kiosk độc lập */}
        <div style={{ display: 'flex', gap: '6px', flexWrap: 'wrap' }}>
          <button
            type="button"
            className={`button ${useWebcam ? 'button-primary' : 'button-secondary'}`}
            style={{ minHeight: '32px', padding: '2px 12px', fontSize: '0.8125rem' }}
            onClick={() => {
              setRemoteKioskActive(false);
              setUseWebcam(true);
            }}
          >
            <Icon name="camera" size={15} /> Bật Webcam
          </button>
          <button
            type="button"
            className={`button ${!useWebcam ? 'button-primary' : 'button-secondary'}`}
            style={{ minHeight: '32px', padding: '2px 12px', fontSize: '0.8125rem' }}
            onClick={() => {
              setUseWebcam(false);
              stopWebcam();
            }}
          >
            <Icon name="reports" size={15} /> Tải ảnh
          </button>
          {!standaloneMode && (
            <>
              <button
                type="button"
                className="button button-secondary"
                style={{ minHeight: '32px', padding: '2px 12px', fontSize: '0.8125rem' }}
                title="Mở Kiosk chấm công sang tab trình duyệt mới để luôn ghi hình kể cả khi bạn chuyển sang trang khác"
                onClick={() => {
                  const activeSession = session ?? readSession();
                  openKioskWindow(activeSession, { cameraId });
                }}
              >
                ↗ Mở Tab mới (Luôn ghi hình)
              </button>
              <button
                type="button"
                className="button button-secondary"
                style={{ minHeight: '32px', padding: '2px 10px', fontSize: '0.8125rem' }}
                title="Mở Kiosk chấm công dạng cửa sổ nổi gọn ở góc màn hình"
                onClick={() => {
                  const activeSession = session ?? readSession();
                  openKioskWindow(activeSession, { popup: true, cameraId });
                }}
              >
                ❐ Cửa sổ nổi
              </button>
            </>
          )}
        </div>
      </div>

      {!standaloneMode && remoteKioskActive && (
        <div
          className="alert alert-info"
          role="status"
          style={{ marginBottom: '14px', display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px', flexWrap: 'wrap' }}
        >
          <span>
            <strong>Kiosk chấm công đang ghi hình ở Tab/Cửa sổ độc lập.</strong> Webcam tại tab này đã tạm dừng để tránh xung đột thiết bị.
          </span>
          <button
            type="button"
            className="button button-secondary"
            style={{ minHeight: '28px', padding: '2px 10px', fontSize: '0.8rem' }}
            onClick={() => {
              setRemoteKioskActive(false);
              setUseWebcam(true);
            }}
          >
            Bật lại camera tại đây
          </button>
        </div>
      )}

      {/* Main Area */}
      <div className="gate-card-content">
        {/* Left: Live Video Feed */}
        <div>
          <div className="enroll-viewport-container" style={{ minHeight: '340px' }}>
            {useWebcam && (
              <div className="camera-feed-box">
                <video
                  ref={videoRef}
                  playsInline
                  muted
                  className="camera-video-stream"
                />

                {/* Status Pill on top of camera */}
                <div
                  style={{
                    position: 'absolute',
                    top: '12px',
                    left: '12px',
                    right: '12px',
                    zIndex: 10,
                    display: 'flex',
                    justifyContent: 'center',
                  }}
                >
                  <span
                    className={`badge ${
                      scanStatus === 'SUCCESS'
                        ? 'badge-success'
                        : scanStatus === 'SPOOF'
                        ? 'badge-danger'
                        : scanStatus === 'NOT_MATCHED' || scanStatus === 'BACKEND_ERROR' || scanStatus === 'ON_LEAVE'
                        ? 'badge-warning'
                        : scanStatus === 'NO_FACE'
                        ? 'badge-warning'
                        : 'badge-info'
                    }`}
                    style={{
                      padding: '6px 14px',
                      fontSize: '0.8125rem',
                      boxShadow: '0 4px 12px rgba(0,0,0,0.4)',
                    }}
                  >
                    {statusMessage}
                  </span>
                </div>

                <div className="camera-guide-overlay">
                  <div
                    className="face-oval-guide"
                    style={{
                      borderColor: getGuideBorderColor(),
                      boxShadow: `0 0 15px ${getGuideBorderColor()}`,
                      transition: 'border-color 0.2s ease, box-shadow 0.2s ease',
                    }}
                  />
                  <span className="guide-hint">
                    {scanStatus === 'SUCCESS'
                      ? (cooldownRemaining ? `✓ ĐÃ ĐIỂM DANH (Tiếp tục sau ${cooldownRemaining}s)` : '✓ NHẬN DIỆN THÀNH CÔNG')
                      : scanStatus === 'ON_LEAVE'
                      ? (cooldownRemaining ? `Nhân viên đang trong thời gian nghỉ phép (${cooldownRemaining}s)` : 'Nhân viên đang trong thời gian nghỉ phép')
                      : scanStatus === 'SPOOF'
                      ? '⚠️ KHÔNG PHẢI NGƯỜI THẬT'
                      : scanStatus === 'NOT_MATCHED'
                      ? '⚠️ KHÔNG TÌM THẤY NHÂN VIÊN'
                      : scanStatus === 'NO_FACE'
                      ? '⚠️ KHÔNG PHÁT HIỆN KHUÔN MẶT'
                      : scanStatus === 'BACKEND_ERROR'
                      ? '⚠️ CHƯA KẾT NỐI BACKEND .NET / CSDL'
                      : scanMode === 'auto'
                      ? 'Đang liên tục quét khuôn mặt (Auto)...'
                      : isScanning
                      ? 'Đang quét đến khi thành công...'
                      : 'Nhấn Bắt đầu quét để chấm công'}
                  </span>
                </div>

                {/* On-camera Success Alert Overlay */}
                {scanStatus === 'SUCCESS' && (
                  <div
                    style={{
                      position: 'absolute',
                      inset: 0,
                      background: 'rgba(16, 185, 129, 0.22)',
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'center',
                      zIndex: 15,
                      pointerEvents: 'none',
                    }}
                  >
                    <div
                      style={{
                        background: 'rgba(15, 23, 42, 0.92)',
                        border: '2px solid #10B981',
                        borderRadius: '14px',
                        padding: '16px 24px',
                        textAlign: 'center',
                        boxShadow: '0 8px 30px rgba(0, 0, 0, 0.6)',
                        maxWidth: '85%',
                      }}
                    >
                      <div
                        style={{
                          width: '52px',
                          height: '52px',
                          borderRadius: '50%',
                          background: '#10B981',
                          color: '#ffffff',
                          display: 'flex',
                          alignItems: 'center',
                          justifyContent: 'center',
                          margin: '0 auto 8px',
                        }}
                      >
                        <Icon name="check" size={32} />
                      </div>
                      <h4 style={{ margin: '0 0 4px', color: '#10B981', fontSize: '1.15rem', fontWeight: 700 }}>
                        ĐIỂM DANH THÀNH CÔNG!
                      </h4>
                      <p style={{ margin: '0 0 2px', color: '#ffffff', fontSize: '0.95rem', fontWeight: 600 }}>
                        {result?.identification?.fullName || 'Nhân viên'}
                      </p>
                      {result?.identification?.employeeCode && (
                        <p style={{ margin: '0 0 6px', color: '#94a3b8', fontSize: '0.8125rem' }}>
                          Mã NV: {result.identification.employeeCode}
                        </p>
                      )}
                      {cooldownRemaining !== null && (
                        <div style={{ marginTop: '6px', fontSize: '0.8125rem', color: '#38bdf8', fontWeight: 500 }}>
                          Sẵn sàng quét người tiếp theo trong <strong>{cooldownRemaining}s</strong>...
                        </div>
                      )}
                    </div>
                  </div>
                )}
              </div>
            )}

            {!useWebcam && (
              <div
                className="file-drop-box"
                onClick={() => fileInputRef.current?.click()}
                style={{ cursor: 'pointer', width: '100%', height: '100%' }}
              >
                <Icon name="camera" size={48} className="drop-icon" />
                <p style={{ margin: '8px 0', fontWeight: 600, color: '#ffffff' }}>
                  Nhấp để chọn ảnh nhân viên chấm công
                </p>
                <span className="muted" style={{ fontSize: '0.75rem' }}>Hỗ trợ JPG, PNG</span>
              </div>
            )}
          </div>

          <input
            ref={fileInputRef}
            type="file"
            accept="image/jpeg,image/png"
            onChange={handleFileUpload}
            className="file-input-hidden"
          />

          {/* Action button: Start scan in manual mode */}
          {useWebcam && scanMode === 'manual' && !isScanning && (
            <div style={{ marginTop: '12px' }}>
              <button
                type="button"
                className="button button-primary"
                style={{ width: '100%', padding: '10px 16px', fontSize: '0.9375rem' }}
                onClick={() => {
                  setIsScanning(true);
                  setScanStatus('SEARCHING');
                  setStatusMessage('Đang quét liên tục đến khi thành công...');
                }}
              >
                <Icon name="shieldCheck" size={20} />
                Bắt đầu quét khuôn mặt
              </button>
            </div>
          )}
        </div>

        {/* Right: Real-time Feedback & Verification Results */}
        <div>
          {/* Banner 1: SPOOFING ALERT */}
          {scanStatus === 'SPOOF' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'var(--status-danger-soft)',
                border: '2px solid var(--status-danger)',
                borderRadius: '10px',
                marginBottom: '16px',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
                <Icon name="warning" size={36} style={{ color: 'var(--status-danger-text)' }} />
                <div>
                  <h4 style={{ margin: '0 0 2px', fontSize: '1.125rem', fontWeight: 700, color: 'var(--status-danger-text)' }}>
                    CẢNH BÁO: ĐÂY KHÔNG PHẢI NGƯỜI THẬT!
                  </h4>
                  <p style={{ margin: 0, fontSize: '0.875rem', color: 'var(--status-danger-text)' }}>
                    Mô hình MiniFASNet-V2 phát hiện hình ảnh giả mạo (ảnh in giấy hoặc chụp lại màn hình điện thoại). Vẫn tiếp tục quét...
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Banner 2: NOT MATCHED ALERT */}
          {scanStatus === 'NOT_MATCHED' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'var(--status-warning-soft)',
                border: '1px solid var(--status-warning)',
                borderRadius: '10px',
                marginBottom: '16px',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
                <Icon name="warning" size={32} style={{ color: 'var(--status-warning-text)' }} />
                <div>
                  <h4 style={{ margin: '0 0 2px', fontSize: '1.05rem', fontWeight: 700, color: 'var(--status-warning-text)' }}>
                    XÁC THỰC THẤT BẠI: KHÔNG TÌM THẤY NHÂN VIÊN
                  </h4>
                  <p style={{ margin: 0, fontSize: '0.875rem', color: 'var(--status-warning-text)' }}>
                    Đã xác nhận là người thật nhưng khuôn mặt chưa có trong CSDL. Camera đang tiếp tục quét...
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Banner 2.5: ON LEAVE ALERT */}
          {scanStatus === 'ON_LEAVE' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'var(--status-warning-soft)',
                border: '2px solid var(--status-warning)',
                borderRadius: '10px',
                marginBottom: '16px',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
                <Icon name="calendar" size={32} style={{ color: 'var(--status-warning-text)' }} />
                <div>
                  <h4 style={{ margin: '0 0 2px', fontSize: '1.05rem', fontWeight: 700, color: 'var(--status-warning-text)' }}>
                    Nhân viên đang trong thời gian nghỉ phép
                  </h4>
                  <p style={{ margin: 0, fontSize: '0.875rem', color: 'var(--status-warning-text)' }}>
                    Không ghi nhận chấm công vào hệ thống trong thời gian nghỉ phép.
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Banner 3: SUCCESS ALERT */}
          {scanStatus === 'SUCCESS' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'var(--status-success-soft)',
                border: '2px solid var(--status-success)',
                borderRadius: '10px',
                marginBottom: '16px',
                boxShadow: '0 4px 16px rgba(16, 185, 129, 0.25)',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '14px' }}>
                <div
                  style={{
                    width: '42px',
                    height: '42px',
                    borderRadius: '50%',
                    background: 'var(--status-success)',
                    color: '#ffffff',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    flexShrink: 0,
                  }}
                >
                  <Icon name="check" size={26} />
                </div>
                <div style={{ flex: 1 }}>
                  <h4
                    style={{
                      margin: '0 0 2px',
                      fontSize: '1.15rem',
                      fontWeight: 700,
                      color: 'var(--status-success-text)',
                    }}
                  >
                    XÁC THỰC THÀNH CÔNG: ĐIỂM DANH HỢP LỆ!
                  </h4>
                  <p
                    style={{
                      margin: '0 0 2px',
                      fontSize: '0.9375rem',
                      fontWeight: 600,
                      color: 'var(--status-success-text)',
                    }}
                  >
                    Chào mừng {result?.identification?.fullName || 'nhân viên'}
                    {result?.identification?.employeeCode
                      ? ` (Mã NV: ${result.identification.employeeCode})`
                      : ''}! Đã ghi nhận lượt điểm danh.
                  </p>
                  <p style={{ margin: 0, fontSize: '0.8125rem', color: 'var(--color-muted-foreground)' }}>
                    {result?.attendance?.timestamp
                      ? `Thời gian: ${result.attendance.timestamp} • Trạng thái: ${result.attendance.event_type || result.attendance.status || 'Hợp lệ'}`
                      : 'Hệ thống đã tự động ghi nhận lượt điểm danh vào cơ sở dữ liệu.'}
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Banner 4: NO FACE ALERT */}
          {scanStatus === 'NO_FACE' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'rgba(100, 116, 139, 0.12)',
                border: '2px solid #64748B',
                borderRadius: '10px',
                marginBottom: '16px',
                boxShadow: '0 4px 16px rgba(100, 116, 139, 0.15)',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '14px' }}>
                <div
                  style={{
                    width: '42px',
                    height: '42px',
                    borderRadius: '50%',
                    background: '#64748B',
                    color: '#ffffff',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    flexShrink: 0,
                  }}
                >
                  <Icon name="camera" size={24} />
                </div>
                <div style={{ flex: 1 }}>
                  <h4
                    style={{
                      margin: '0 0 2px',
                      fontSize: '1.15rem',
                      fontWeight: 700,
                      color: 'var(--color-foreground)',
                    }}
                  >
                    KHÔNG PHÁT HIỆN ĐƯỢC KHUÔN MẶT
                  </h4>
                  <p style={{ margin: 0, fontSize: '0.875rem', color: 'var(--color-muted-foreground)' }}>
                    Không tìm thấy khuôn mặt trong khung hình. Vui lòng nhìn thẳng vào camera và căn chỉnh khuôn mặt vào giữa khung oval.
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Banner 5: BACKEND DISCONNECTED ALERT */}
          {scanStatus === 'BACKEND_ERROR' && (
            <div
              className="panel"
              style={{
                padding: '16px',
                background: 'var(--status-warning-soft)',
                border: '2px solid var(--status-warning)',
                borderRadius: '10px',
                marginBottom: '16px',
                boxShadow: '0 4px 16px rgba(245, 158, 11, 0.2)',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', gap: '14px' }}>
                <div
                  style={{
                    width: '42px',
                    height: '42px',
                    borderRadius: '50%',
                    background: 'var(--status-warning)',
                    color: '#ffffff',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    flexShrink: 0,
                  }}
                >
                  <Icon name="warning" size={26} />
                </div>
                <div style={{ flex: 1 }}>
                  <h4
                    style={{
                      margin: '0 0 2px',
                      fontSize: '1.15rem',
                      fontWeight: 700,
                      color: 'var(--status-warning-text)',
                    }}
                  >
                    CHƯA KẾT NỐI ĐƯỢC BACKEND (.NET) / CSDL
                  </h4>
                  <p style={{ margin: 0, fontSize: '0.875rem', color: 'var(--status-warning-text)' }}>
                    AI đã xác nhận khuôn mặt là người thật, nhưng không thể kết nối tới Backend .NET (cổng 5155) để tra cứu CSDL nhân viên. Vui lòng kiểm tra và khởi động Backend .NET WebApi.
                  </p>
                </div>
              </div>
            </div>
          )}

          {/* Detailed Metric Cards */}
          {result ? (
            <div className="result-metric-grid">
              {/* Liveness Check Card */}
              <div className="result-card">
                <span className="result-label">1. CHỐNG GIẢ MẠO SINH TRẮC HỌC (LIVENESS)</span>
                <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
                  <span className={`badge ${isReal ? 'badge-success' : 'badge-danger'}`}>
                    {isReal ? 'MẶT THẬT (REAL)' : 'GIẢ MẠO (SPOOF)'}
                  </span>
                  <span style={{ fontSize: '0.875rem', fontWeight: 600 }}>
                    Độ tin cậy: {(livenessScore * 100).toFixed(1)}%
                  </span>
                </div>
              </div>

              {/* Identity Recognition Card */}
              <div className="result-card">
                <span className="result-label">2. ĐỊNH DANH NHÂN VIÊN (ARCFACE 1:N)</span>
                {isMatched && result.identification ? (
                  <div>
                    <div className="emp-match-name">
                      {result.identification.fullName || 'Nhân viên'}
                    </div>
                    <div className="emp-match-code">
                      Mã nhân viên: <strong>{result.identification.employeeCode || 'N/A'}</strong>
                    </div>
                    <div className="muted" style={{ fontSize: '0.8125rem', marginTop: '4px' }}>
                      Độ tương đồng khuôn mặt: {(((result.identification.similarity ?? 0)) * 100).toFixed(1)}%
                    </div>
                  </div>
                ) : (
                  <div style={{ color: 'var(--status-danger-text)', fontWeight: 600 }}>
                    {result.identification?.fullName || 'Không tìm thấy khuôn mặt trong CSDL'}
                  </div>
                )}
              </div>

              {/* Attendance Event Card */}
              <div className="result-card">
                <span className="result-label">3. GHI NHẬN CHẤM CÔNG VÀO CSDL</span>
                {result.attendance?.recorded || result.attendance?.status ? (
                  <div>
                    {result.attendance.status === 'ON_LEAVE' ? (
                      <span className="badge badge-warning" style={{ fontWeight: 600, display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
                        <Icon name="calendar" size={14} /> Nhân viên đang trong thời gian nghỉ phép
                      </span>
                    ) : result.attendance.status === 'LATE' ? (
                      <span className="badge badge-warning" style={{ fontWeight: 600, display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
                        <Icon name="clock" size={14} /> Đi muộn {result.attendance.lateMinutes ? `(${result.attendance.lateMinutes} phút)` : ''}
                      </span>
                    ) : result.attendance.status === 'EARLY_LEAVE' ? (
                      <span className="badge badge-danger" style={{ fontWeight: 600, display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
                        <Icon name="warning" size={14} /> Về sớm {result.attendance.earlyLeaveMinutes ? `(${result.attendance.earlyLeaveMinutes} phút)` : ''}
                      </span>
                    ) : (
                      <span className="badge badge-success" style={{ fontWeight: 600, display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
                        <Icon name="check" size={14} /> Đúng giờ
                      </span>
                    )}

                    {result.attendance.message && (
                      <div style={{ fontSize: '0.8125rem', marginTop: '4px', fontWeight: 500, color: result.attendance.status === 'LATE' || result.attendance.status === 'ON_LEAVE' ? 'var(--status-warning-text)' : undefined }}>
                        {result.attendance.message}
                      </div>
                    )}

                    {result.attendance.status !== 'ON_LEAVE' && (
                      <div className="muted" style={{ fontSize: '0.8125rem', marginTop: '4px' }}>
                        Thời gian ghi nhận: {result.attendance.timestamp || 'Vừa xong'}
                      </div>
                    )}
                  </div>
                ) : (
                  <span className="badge badge-warning">
                    Chưa cập nhật ca chấm công
                  </span>
                )}
              </div>
            </div>
          ) : (
            <div className="gate-placeholder">
              <Icon name="shieldCheck" size={54} style={{ opacity: 0.35, marginBottom: '10px' }} />
              <h4 style={{ margin: '0 0 6px', fontWeight: 600 }}>
                {scanStatus === 'NO_FACE'
                  ? 'Chưa phát hiện khuôn mặt'
                  : scanStatus === 'BACKEND_ERROR'
                  ? 'Chưa kết nối Backend .NET / CSDL'
                  : 'Đang trong tiến trình quét'}
              </h4>
              <p style={{ margin: 0, fontSize: '0.875rem' }}>
                {scanStatus === 'NO_FACE'
                  ? 'Vui lòng đứng trước camera, đủ ánh sáng và nhìn thẳng vào khung oval.'
                  : scanStatus === 'BACKEND_ERROR'
                  ? 'Khuôn mặt đã được AI xác nhận, nhưng cần Backend .NET (cổng 5155) đang chạy để tra cứu dữ liệu nhân viên.'
                  : 'Hệ thống sẽ liên tục quét từng khung hình cho đến khi nhận diện thành công.'}
              </p>
            </div>
          )}
        </div>
      </div>
    </div>
  );
}
