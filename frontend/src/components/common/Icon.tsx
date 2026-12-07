/**
 * @file Icon.tsx
 * @description Bộ ánh xạ biểu tượng tập trung (Icon Registry) dựa trên thư viện `@phosphor-icons/react`.
 *
 * Việc gói toàn bộ icon qua từ điển `icons` giúp đồng nhất độ dày nét (`weight="regular"`),
 * tự động gắn `aria-hidden="true"` cho mục đích trang trí và cho phép kiểm tra tên icon tĩnh ở thời điểm biên dịch qua kiểu `IconName`.
 */

import {
  ArrowClockwiseIcon, ArrowRightIcon, BellIcon, BuildingsIcon,
  CalendarCheckIcon, CaretDoubleLeftIcon, CaretDoubleRightIcon, ChartBarIcon, CheckCircleIcon,
  ClockIcon, IdentificationCardIcon, ListIcon, CameraIcon, PencilSimpleIcon, ShieldCheckIcon,
  SignOutIcon, SquaresFourIcon, TrashIcon, UserPlusIcon, WarningCircleIcon, UsersThreeIcon, XIcon, ArmchairIcon,
} from '@phosphor-icons/react'

// Từ điển ánh xạ tên ngữ nghĩa sang component biểu tượng Phosphor tương ứng
const icons = {
  overview: SquaresFourIcon,
  seatMap: ArmchairIcon,
  reports: ChartBarIcon,
  users: UsersThreeIcon,
  office: BuildingsIcon,
  bell: BellIcon,
  clock: ClockIcon,
  collapse: CaretDoubleLeftIcon,
  expand: CaretDoubleRightIcon,
  menu: ListIcon,
  close: XIcon,
  logout: SignOutIcon,
  refresh: ArrowClockwiseIcon,
  arrow: ArrowRightIcon,
  check: CheckCircleIcon,
  identification: IdentificationCardIcon,
  calendar: CalendarCheckIcon,
  camera: CameraIcon,
  edit: PencilSimpleIcon,
  trash: TrashIcon,
  userPlus: UserPlusIcon,
  shieldCheck: ShieldCheckIcon,
  warning: WarningCircleIcon,
}

/** Tập hợp tên biểu tượng hợp lệ được phép sử dụng trong thanh điều hướng, nút bấm và thông báo. */
export type IconName = keyof typeof icons

/** Hiển thị biểu tượng vector theo tên định danh ngữ nghĩa (`name`). */
export function Icon({ name, size = 20, className, style }: {
  name: IconName
  size?: number
  className?: string
  style?: React.CSSProperties
}) {
  const Component = icons[name]
  return <Component size={size} weight="regular" className={className} style={style} aria-hidden="true" />
}
