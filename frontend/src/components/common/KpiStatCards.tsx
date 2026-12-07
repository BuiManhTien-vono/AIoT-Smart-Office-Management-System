/**
 * @file KpiStatCards.tsx
 * @description Lưới thẻ chỉ số điều hành nhanh (KPI Summary Strip) hiển thị ở đầu các trang Tổng quan, Chấm công và Báo cáo.
 *
 * Tự động thích ứng bố cục lưới 4 cột (`kpi-grid-4`) hoặc 6 cột (`kpi-grid-6` khi có từ 5 chỉ số trở lên),
 * đồng thời gắn biểu tượng và sắc thái màu ngữ nghĩa theo `tone` (`info`, `success`, `warning`, `danger`).
 */

import { Alarm, ShieldWarning, Users, UserCheck } from '@phosphor-icons/react'
import './KpiStatCards.css'

/** Cấu hình dữ liệu đầu vào của một thẻ KPI đơn lẻ. */
export interface KpiStat {
  label: string
  /** Giá trị số nguyên/thập phân; truyền `null` khi dữ liệu đang tải để hiển thị dấu gạch ngang `'—'`. */
  value: number | null
  unit: string
  note: string
  tone: 'info' | 'success' | 'warning' | 'danger'
}

// Biểu tượng đại diện tương ứng với từng mức sắc thái cảnh báo của thẻ KPI
const metricIcons = {
  info: Users,
  success: UserCheck,
  warning: Alarm,
  danger: ShieldWarning,
}

/** Hiển thị dải thẻ KPI; tự động chuyển sang lưới 6 cột khi có từ 5 chỉ số trở lên. */
export function KpiStatCards({ stats }: { stats: KpiStat[] }) {
  const isSixColumns = stats.length >= 5

  return (
    <div 
      className={`kpi-grid ${isSixColumns ? 'kpi-grid-6' : 'kpi-grid-4'}`} 
      aria-label="Chỉ số tổng quan trong ngày"
    >
      {stats.map(stat => {
        const Icon = metricIcons[stat.tone]
        return (
          <article 
            className={`panel kpi-card kpi-stat-card tone-${stat.tone} kpi-${stat.tone}`} 
            key={stat.label}
          >
            <div className="kpi-stat-header">
              <div className="kpi-stat-title-wrap">
                <div className="kpi-stat-icon">
                  <Icon size={20} weight="bold" aria-hidden="true" />
                </div>
                <span className="kpi-stat-label">{stat.label}</span>
              </div>
            </div>

            <div className="kpi-stat-value-row">
              <span className="kpi-stat-number">
                {stat.value === null ? '—' : stat.value.toLocaleString('vi-VN')}
              </span>
              <span className="kpi-stat-unit">{stat.unit}</span>
            </div>

            {stat.note && (
              <p className="kpi-stat-note" title={stat.note}>
                {stat.note}
              </p>
            )}
          </article>
        )
      })}
    </div>
  )
}
