/**
 * @file useQuery.ts
 * @description Custom React Hook quản lý tải dữ liệu bất đồng bộ chuẩn hóa cho các màn hình tra cứu và báo cáo.
 *
 * Đặc điểm kỹ thuật:
 * - Tự động hủy request đang bay (`AbortController`) khi hàm `load` thay đổi tham số (đổi ngày/phòng ban) hoặc khi component unmount, chống hiện tượng ghi đè dữ liệu cũ (race condition).
 * - Hỗ trợ tự động làm mới định kỳ (`intervalMs > 0`) nhưng tạm dừng thông minh khi tab trình duyệt đang ẩn (`document.hidden`) để tiết kiệm tài nguyên.
 * - Ẩn ngay dữ liệu của bộ lọc cũ ngay ở chu kỳ render đầu tiên khi tham chiếu `load` đổi mới (`state.source !== load`).
 */

import { useCallback, useEffect, useRef, useState } from 'react'

interface QueryState<T> {
  data: T | undefined
  loading: boolean
  error: string
  updatedAt: Date | null
  source: (signal: AbortSignal) => Promise<T>
}

export function useQuery<T>(load: (signal: AbortSignal) => Promise<T>, intervalMs = 0) {
  const [state, setState] = useState<QueryState<T>>({ data: undefined, loading: true, error: '', updatedAt: null, source: load })
  const refreshRef = useRef<() => void>(() => {})
  const requestRef = useRef<AbortController | null>(null)
  const refresh = useCallback(() => refreshRef.current(), [])

  useEffect(() => {
    const lifetime = new AbortController()
    async function run() {
      requestRef.current?.abort()
      const controller = new AbortController()
      requestRef.current = controller
      setState(previous => previous.source === load
        ? { ...previous, loading: true, error: '' }
        : { data: undefined, loading: true, error: '', updatedAt: null, source: load })
      try {
        const data = await load(controller.signal)
        if (!lifetime.signal.aborted && !controller.signal.aborted) {
          setState({ data, loading: false, error: '', updatedAt: new Date(), source: load })
        }
      } catch (error) {
        if (!lifetime.signal.aborted && !controller.signal.aborted) {
          setState(previous => ({ ...previous, loading: false, error: error instanceof Error ? error.message : 'Không tải được dữ liệu.' }))
        }
      }
    }
    refreshRef.current = () => { void run() }
    queueMicrotask(() => { if (!lifetime.signal.aborted) void run() })
    const timer = intervalMs > 0 ? window.setInterval(() => {
      if (!document.hidden) void run()
    }, intervalMs) : undefined
    return () => {
      lifetime.abort()
      requestRef.current?.abort()
      if (timer) window.clearInterval(timer)
    }
  }, [load, intervalMs])

  // Ẩn ngay dữ liệu thuộc phạm vi bộ lọc cũ ngay trong lần render đồng bộ trước khi useEffect kịp chạy lại
  if (state.source !== load) return { data: undefined, loading: true, error: '', updatedAt: null, refresh }
  return { data: state.data, loading: state.loading, error: state.error, updatedAt: state.updatedAt, refresh }
}
