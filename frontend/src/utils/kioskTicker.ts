/**
 * @file kioskTicker.ts
 * @description Bộ phát nhịp định kỳ bằng Web Worker (Blob URL) để giữ vòng lặp quét Kiosk ổn định
 * ngay cả khi tab trình duyệt bị chuyển xuống nền (background tab throttling trên Chrome/Edge).
 * Tự động fallback sang `window.setInterval` nếu môi trường không hỗ trợ Worker.
 */

export interface KioskTickerHandle {
  stop: () => void;
}

export function startKioskTicker(intervalMs: number, onTick: () => void): KioskTickerHandle {
  if (typeof window === 'undefined') {
    return { stop: () => {} };
  }

  // Ưu tiên dùng Web Worker để tránh bị throttle xuống >1000ms khi tab Kiosk nằm ở nền
  if (typeof Worker !== 'undefined' && typeof Blob !== 'undefined' && typeof URL !== 'undefined') {
    try {
      const workerCode = `
        let timer = null;
        self.onmessage = function(e) {
          if (e.data && e.data.type === 'START') {
            if (timer) clearInterval(timer);
            timer = setInterval(function() { self.postMessage('TICK'); }, e.data.intervalMs || 650);
          } else if (e.data && e.data.type === 'STOP') {
            if (timer) { clearInterval(timer); timer = null; }
          }
        };
      `;
      const blob = new Blob([workerCode], { type: 'application/javascript' });
      const blobUrl = URL.createObjectURL(blob);
      const worker = new Worker(blobUrl);

      worker.onmessage = () => {
        onTick();
      };
      worker.postMessage({ type: 'START', intervalMs });

      return {
        stop: () => {
          try {
            worker.postMessage({ type: 'STOP' });
            worker.terminate();
          } catch {
            // Bỏ qua lỗi khi worker đã dừng
          }
          URL.revokeObjectURL(blobUrl);
        },
      };
    } catch {
      // Fallback xuống setInterval nếu CSP chặn blob worker
    }
  }

  const timerId = window.setInterval(onTick, intervalMs);
  return {
    stop: () => window.clearInterval(timerId),
  };
}

export const KIOSK_BROADCAST_CHANNEL = 'smart-office-kiosk-channel';

export type KioskBroadcastMessage =
  | { type: 'KIOSK_HEARTBEAT'; cameraId: string; timestamp: number }
  | { type: 'KIOSK_CLOSED'; timestamp: number }
  | {
      type: 'KIOSK_SCAN_RECORDED';
      employeeName: string;
      status: string;
      message: string;
      timestamp: number;
    };
