# Smart Office AIoT · Tài liệu Kiến trúc & Mã nguồn Frontend

Giao diện quản trị trung tâm của hệ thống **Smart Office AIoT**, xây dựng bằng **React 19 + TypeScript + Vite**. Ứng dụng kết nối đồng thời với **Backend .NET 10** (qua REST API `/api/v1` và WebSocket **SignalR** `/hubs/occupancy`) cùng **Python AI Service** (qua HTTP API nhận diện khuôn mặt và phát hiện hiện diện chỗ ngồi).

Tài liệu này đóng vai trò **bản đồ đọc hiểu mã nguồn** giúp thành viên dự án nắm nhanh cấu trúc thư mục, luồng dữ liệu và trách nhiệm của từng `service` cũng như từng `component`.

---

## 1. Kiến trúc Kỹ thuật Frontend

- **Điều hướng Hash Router giữ trạng thái (`App.tsx`)**: Sử dụng `useSyncExternalStore` lắng nghe `window.location.hash` mà không cần cài thêm thư viện router ngoài. Các trang đã truy cập được lưu trong danh sách `visitedPaths` (ẩn/hiện bằng CSS kèm hiệu ứng chuyển hướng `route-enter-down` / `route-enter-up`) giúp chuyển qua lại giữa Sơ đồ ghế, Camera và Báo cáo mượt mà không bị mất luồng video hay trạng thái bộ lọc.
- **Quản lý phiên & Bảo vệ tuyến đường (`sessionStore.ts` + `RouteGuard.tsx`)**: Lưu thông tin đăng nhập trong `sessionStorage`, tự động đăng xuất khi hết hạn token hoặc khi bất kỳ API nào phát sự kiện `smart-office:unauthorized` (HTTP `401`).
- **Tải dữ liệu an toàn theo phạm vi (`useQuery.ts` + `apiClient.ts`)**: Mọi truy vấn dữ liệu bất đồng bộ đều truyền `AbortSignal` và áp timeout 15 giây; khi người dùng đổi bộ lọc (ngày, tháng, phòng ban) hoặc chuyển trang, request cũ bị hủy ngay lập tức và dữ liệu phạm vi cũ không bao giờ hiển thị chồng chéo.
- **Đồng bộ thời gian thực (`signalrService.ts`)**: Singleton `OccupancySignalRService` duy trì kết nối tự động nối lại (`withAutomaticReconnect`) tới `/hubs/occupancy`, phân phối 5 nhóm sự kiện realtime (`SeatStateChanged`, `ProlongedAbsenceAlert`, `WrongSeatAlert`, `AttendanceRecorded`, `SecurityAlert`) tới các màn hình đang mở.
- **Xử lý Đồ họa & Ảnh ngay tại Trình duyệt**:
  - Nén ảnh client-side bằng HTML5 Canvas (`compressImageBlob` trong `biometricsService.ts`) trước khi gửi lên AI/R2 giúp tăng tốc tải ảnh từ webcam/điện thoại gấp nhiều lần.
  - Vẽ đa giác vùng bàn chuẩn hóa tọa độ `[0.0 .. 1.0]` và hiển thị lớp phủ hộp giới hạn AI trực tiếp trên `<canvas>` (`InteractiveZoneCanvas.tsx`, `MultiCameraMonitorView.tsx`, `LiveCameraGrid.tsx`).
  - Xuất báo cáo trực tiếp trên trình duyệt: CSV chuẩn `UTF-8 BOM` và Sổ tay Excel đa sheet chuẩn **SpreadsheetML XML (`.xls`)** khớp bố cục với bản in A4 (`reportingService.ts`).

---

## 2. Danh sách Màn hình & Phân quyền Vai trò (RBAC)

Menu bên trái (`MainLayout.tsx`) và bộ chặn quyền (`RouteGuard.tsx`) lọc theo 4 vai trò chuẩn từ Backend:

| Đường dẫn Hash | Tên màn hình | Component Trang (`src/pages/`) | Vai trò được phép |
| :--- | :--- | :--- | :--- |
| `#/dashboard` | Tổng quan vận hành | `reporting/DashboardPage.tsx` | `ADMIN`, `HR`, `DEPT_LEAD`, `SECURITY` |
| `#/biometrics/employees` | Sinh trắc & Nhân sự | `biometrics/EmployeeDirectoryPage.tsx` | `ADMIN`, `HR`, `DEPT_LEAD` |
| `#/attendance/daily` | Chấm công & Ca làm | `attendance/DailyAttendancePage.tsx` | `ADMIN`, `HR`, `DEPT_LEAD`, `SECURITY` |
| `#/occupancy/seat-map` | Sơ đồ chỗ ngồi AI | `occupancy/LiveSeatMapPage.tsx` | `ADMIN`, `HR`, `DEPT_LEAD`, `SECURITY` |
| `#/occupancy/zones` | Camera và giám sát (Zone Editor) | `occupancy/ZoneEditorPage.tsx` | `ADMIN` |
| `#/reports/hub` | Trung tâm Báo cáo tổng hợp | `reporting/ReportingHubPage.tsx` | `ADMIN`, `HR`, `DEPT_LEAD` |
| `#/security/soc` | An ninh & Sự cố (SOC & OT) | `security/SecuritySocPage.tsx` | `ADMIN`, `SECURITY`, `HR` |
| `#/admin/users` | Quản lý Tài khoản | `reporting/UserManagementPage.tsx` | `ADMIN` |

> **Lưu ý phạm vi Trưởng phòng (`DEPT_LEAD`)**: Tài khoản `DEPT_LEAD` bắt buộc phải được gán `departmentId`. Nếu thiếu `departmentId`, `RouteGuard` và hàm `departmentScope()` sẽ chặn truy cập và hiển thị hướng dẫn liên hệ Quản trị viên.

---

## 3. Bản đồ Mã nguồn Chi tiết (`src/`)

### 3.1. Tầng Dịch vụ Giao tiếp API & Nghiệp vụ (`src/services/`)

Tất cả lời gọi HTTP, WebSocket, xử lý ảnh và tổng hợp dữ liệu báo cáo được tách khỏi giao diện và đặt tại `src/services/`:

| Tệp dịch vụ | Trách nhiệm chính |
| :--- | :--- |
| `apiClient.ts` | Cấu hình URL gốc Backend/AI, định nghĩa lớp lỗi `ApiError`, hàm nền `apiFetch` & `apiRequest<T>` (tự gắn `Bearer` token, áp timeout 15s, chuẩn hóa thông báo lỗi tiếng Việt và bắn sự kiện đăng xuất khi gặp mã `401`). |
| `sessionStore.ts` | Đọc (`readSession`) và lưu/xóa (`saveSession`) phiên đăng nhập trong `sessionStorage`, kiểm tra tính toàn vẹn dữ liệu người dùng và hạn sử dụng `expiresAt`. |
| `authService.ts` | Đăng nhập tài khoản thật (`authenticate`), đăng nhập nhanh 4 vai trò trải nghiệm (`loginAsRole` kèm cơ chế dự phòng offline), quản lý danh sách người dùng (`listUsers`, `createUser`) và lấy danh mục phòng ban. |
| `signalrService.ts` | Quản lý kết nối WebSocket SignalR thời gian thực tới `/hubs/occupancy`, tham gia nhóm phòng ban/vai trò (`joinDepartmentGroup`, `joinOverviewGroup`) và đăng ký/hủy đăng ký listener cho 5 sự kiện AIoT. |
| `biometricsService.ts` | Nén ảnh trên trình duyệt (`compressImageBlob`), CRUD nhân viên & phòng ban, tải ảnh đại diện/ảnh mẫu lên kho lưu trữ R2/MinIO, gọi AI Service trích xuất vector ArcFace 512-D (`extractFaceFeatures`), kiểm tra trùng mặt (`verifyDuplicateFace`) và chấm công tại cổng (`testGateCheckin`). |
| `attendanceService.ts` | Quản lý ca làm việc (`listShifts`, `createShift`), truy vấn nhật ký vào/ra theo ngày đơn lẻ hoặc khoảng ngày `fromDate`–`toDate` (`listAttendanceLogs`), tạo/xem đơn nghỉ phép (`listLeaves`, `createLeave`) và chốt vắng mặt cuối ngày (`markDailyAbsent`). |
| `occupancyService.ts` | CRUD camera giám sát, tải ảnh nền hiệu chuẩn, CRUD vùng đa giác bàn làm việc (`Seat`), thao tác hàng loạt (`batchSeatAction`), đồng bộ tọa độ vùng sang AI (`syncZonesToAi`), chạy thử nhận diện RT-DETR (`testDetectPreview`), reset trạng thái FSM và đọc nhật ký chuyển trạng thái ghế (`listOccupancyLogs`). |
| `securityService.ts` | Kiểm tra trạng thái trực đêm (`getNightGuardStatus`), truy vấn & đóng biên bản sự cố an ninh (`listSecurityIncidents`, `resolveSecurityIncident`), đăng ký & phê duyệt ca làm thêm giờ OT (`listOtRegistrations`, `createOtRegistration`, `updateOtApprovalStatus`) và chuẩn hóa URL ảnh MinIO (`formatMediaUrl`). |
| `reportingService.ts` | Xử lý múi giờ văn phòng `Asia/Ho_Chi_Minh`, gọi API báo cáo Ngày/Tuần/Tháng, tính khoảng ngày (`computePeriodBounds`), tổng hợp bảng công chi tiết từng nhân viên (`buildEmployeeTimesheet`), tách nhóm theo phòng ban (`groupTimesheetRowsByDepartment`), tổng hợp hiệu suất bàn AI & an ninh OT, xuất CSV và tạo Sổ tay Excel 4 Sheet (`exportMultiSheetExcelWorkbook`). |

---

### 3.2. Tầng Thành phần Giao diện Tái sử dụng (`src/components/`)

Các thành phần giao diện được chia thành **6 nhóm nghiệp vụ** rõ ràng:

#### A. Nhóm Dùng chung (`src/components/common/`)
- `Icon.tsx`: Bộ ánh xạ tên biểu tượng ngữ nghĩa (`overview`, `seatMap`, `camera`, `shieldCheck`, ...) sang icon SVG của `@phosphor-icons/react` giúp đồng nhất kích thước và nét vẽ toàn hệ thống.
- `KpiStatCards.tsx`: Lưới thẻ chỉ số KPI điều hành (tự động chia 4 hoặc 6 cột) hỗ trợ 4 sắc thái trạng thái (`info`, `success`, `warning`, `danger`).
- `MainLayout.tsx`: Khung bố cục chính sau đăng nhập gồm Sidebar điều hướng thu gọn/mở rộng, Drawer cho màn hình di động, Topbar hiển thị đèn sức khỏe `Backend` & `AI Service`, đồng hồ văn phòng `UTC+7`, hộp thông báo và thanh Footer cố định đáy màn hình.
- `RouteGuard.tsx`: Chốt kiểm tra quyền truy cập màn hình theo vai trò tài khoản và kiểm tra điều kiện gán phòng ban đối với `DEPT_LEAD`.
- `useQuery.ts`: Custom React Hook quản lý vòng đời tải dữ liệu bất đồng bộ (`loading`, `error`, `data`, `updatedAt`, `refresh`), tự động hủy request cũ bằng `AbortController` và hỗ trợ làm mới định kỳ khi tab trình duyệt đang hiển thị.

#### B. Nhóm Sinh trắc học & Nhân sự (`src/components/biometrics/`)
- `CreateEmployeeWithBiometricsModal.tsx`: Hộp thoại quy trình 2 bước: (1) Khai báo thông tin nhân sự mới → (2) Mở Webcam (hoặc tải ảnh) quét khuôn mặt chính diện liên tục mỗi 900ms, kiểm tra độ nét Laplace `>= 20`, tải ảnh lên R2 và lưu vector ArcFace 512-D.
- `FaceEnrollmentModal.tsx`: Hộp thoại đăng ký bổ sung nhiều góc khuôn mặt (`FRONTAL`, `LEFT`, `RIGHT`) cho nhân viên đã có hồ sơ để tăng độ chính xác nhận diện thực tế.
- `EditEmployeeModal.tsx`: Biểu mẫu cập nhật họ tên, phòng ban, email, số điện thoại và trạng thái hoạt động (`Đang làm việc` / `Ngưng hoạt động`).
- `DeleteEmployeeConfirmModal.tsx`: Hộp thoại xác nhận an toàn 2 chế độ: **Ngưng hoạt động** (giữ nguyên dữ liệu lịch sử & vector sinh trắc) hoặc **Xóa vĩnh viễn** khỏi cơ sở dữ liệu (kèm nút khôi phục nhanh cho nhân sự đang bị khóa).
- `LiveGateCheckinCard.tsx`: Trạm Kiosk chấm công khuôn mặt thời gian thực, tự động chụp khung hình webcam gửi qua mô hình chống giả mạo MiniFASNet-V2 + đối sánh ArcFace 1:N, hiển thị cảnh báo giả mạo (Spoofing) và đếm ngược 3 giây giữa hai lượt chấm công liên tiếp.

#### C. Nhóm Chấm công & Ca làm (`src/components/attendance/`)
- `ShiftManagementModal.tsx`: Hộp thoại xem danh sách, thêm mới, chỉnh sửa và xóa cấu hình ca làm việc (giờ vào, giờ tan ca, khung nghỉ trưa tùy chọn, số phút ân hạn đi muộn, cờ ca mặc định).
- `LeaveRequestModal.tsx`: Hộp thoại lập mới hoặc điều chỉnh/thay thế đơn nghỉ phép có ô tìm kiếm nhân viên bỏ dấu tiếng Việt và tùy chọn nghỉ một phần ca.
- `AttendanceAdjustmentModal.tsx`: Hộp thoại bổ sung công thủ công, điều chỉnh giờ vào/ra hoặc hủy công sai lệch kèm tab tra cứu lịch sử kiểm toán (`AttendanceAdjustmentAudit`) theo phân quyền tuần/phòng ban.

#### D. Nhóm Sơ đồ Chỗ ngồi Thời gian thực (`src/components/seat-map/`)
- `SeatCard.tsx`: Thẻ biểu diễn 1 vị trí bàn làm việc hoặc vùng cấm với màu sắc theo trạng thái FSM, tên viết tắt nhân sự phụ trách, thời gian ngồi tích lũy trong ngày và đồng hồ đếm giây rời bàn thời gian thực (`TEMP_AWAY` / `PROLONGED_AWAY`), tự nhận biết giờ nghỉ trưa `12:00 – 13:30`.
- `LiveSeatMapGrid.tsx`: Bàn điều khiển sơ đồ ghế dạng lưới thẻ kèm dải KPI trực tiếp, ô tìm kiếm nhanh (theo mã bàn, tên bàn, mã/tên nhân viên) và dải chip lọc nhanh từng trạng thái.
- `MultiCameraMonitorView.tsx`: Tường giám sát đa màn hình camera (`1x1`, `1x2`, `2x2`, `Auto`) phát luồng Webcam / Video / IP Stream kết hợp lớp phủ `<canvas>` vẽ đa giác bàn, hộp phát hiện đầu người RT-DETR và thanh chip trạng thái từng bàn ngay trên khung hình.
- `BatchSeatManagerView.tsx`: Giao diện bảng quản trị hàng loạt với checkbox chọn nhanh (chọn tất cả bàn trống, bàn có mặt, bàn quá hạn...) và thanh tác vụ nổi để đổi trạng thái, hủy gán nhân viên, chuyển loại vùng hoặc xóa nhiều bàn cùng lúc.

#### E. Nhóm Thiết lập Camera & Vẽ Vùng ảo (`src/components/zone-editor/`)
- `CameraManagementPanel.tsx`: Cột quản lý danh sách nguồn camera (thêm, sửa, xóa qua Portal Modal, bật/tắt trạng thái trực tuyến và tải ảnh khung hình hiệu chuẩn lên R2/MinIO).
- `InteractiveZoneCanvas.tsx`: Trái tim của công cụ hiệu chuẩn vùng ảo trên `<canvas>` (`960×540`): hỗ trợ chấm điểm vẽ đa giác, tính diện tích bằng công thức Shoelace, kiểm tra điểm thuộc đa giác (Ray-casting), hỗ trợ hệ thống phím tắt (`u` hoàn tác, `r` xóa vẽ lại, chuột phải/`n` chốt vùng, `Space`/`Enter`/`c` bật tắt giám sát AI liên tục), chụp khung hình mẫu từ video và hiển thị máy trạng thái FSM 4 mức ngay trên màn hình.
- `LiveCameraGrid.tsx`: Lưới xem tổng quan tất cả camera cùng lớp phủ đa giác thu nhỏ; nhấp đúp hoặc bấm nút **Hiệu chuẩn** trên thẻ camera để mở ngay chế độ vẽ chi tiết.
- `SeatConfigSidebar.tsx`: Bảng cấu hình thuộc tính vùng ảo (tự động gợi ý mã `BAN_XX` không trùng lặp toàn hệ thống, gán nhân viên sở hữu, chọn loại vùng `WORK_DESK` hoặc `RESTRICTED_ZONE` và lưu tọa độ đa giác vào Backend).

#### F. Nhóm Trực quan hóa & Kết xuất Báo cáo (`src/components/reporting/`)
- `AttendanceCharts.tsx`: Tổ hợp 3 mô hình trực quan hóa chuyên cần thuần SVG/CSS (không cần thư viện chart nặng): Biểu đồ tròn Donut tương tác toàn công ty, Biểu đồ cột chồng tỷ lệ 100% theo phòng ban và Lưới thanh đo hiệu suất từng phòng ban.
- `WeeklyTrendChart.tsx`: Biểu đồ cột phân tầng diễn biến chuyên cần 7 ngày trong tuần (Thứ 2 → Chủ nhật) kèm dải điểm nhấn ngày chuyên cần tốt nhất và tooltip chi tiết sự cố.
- `ExportCsvToolbar.tsx`: Nút và hộp thoại xác nhận tải tệp CSV chuẩn UTF-8 BOM từ Backend cho trang báo cáo tháng, tự hủy request nếu đóng trang giữa chừng.

---

### 3.3. Định nghĩa Kiểu dữ liệu (`src/types/`)

Mỗi phân hệ có một tệp định nghĩa DTO/Type riêng đối chiếu trực tiếp với Backend .NET và Python AI Service:
- `auth.types.ts`: Vai trò `Role`, thông tin tài khoản `AppUser`, phiên `Session`, phòng ban `Department`.
- `biometrics.types.ts`: Hồ sơ `Employee`, góc chụp `BiometricPose`, phản hồi AI trích xuất đặc trưng & chấm công cổng.
- `attendance.types.ts`: Ca làm `Shift`, bản ghi chấm công `AttendanceRecord`, đơn nghỉ phép `LeaveRequest` và từ điển nhãn tiếng Việt.
- `occupancy.types.ts`: Thiết bị `Camera`, vị trí `Seat`, đỉnh đa giác `PolygonPoint`, trạng thái `SeatState`, sự kiện SignalR và kết quả suy luận `DetectPreviewResponse`.
- `security.types.ts`: Sự cố an ninh `SecurityIncident`, trạng thái trực đêm `NightGuardStatus`, đăng ký tăng ca `OtRegistration`.
- `reporting.types.ts`: Báo cáo tổng hợp Ngày/Tuần/Tháng, dòng bảng công `EmployeeTimesheetRow`, nhóm phòng ban `TimesheetDepartmentGroup`, thống kê chỗ ngồi `OccupancyReportSummary` và bộ lọc báo cáo.

---

## 4. Chạy Phát triển & Kiểm tra Mã nguồn

### Cấu hình biến môi trường (`.env.local`)
Sao chép tệp mẫu và điều chỉnh URL nếu cần:

```powershell
cd frontend
Copy-Item .env.example .env.local
```

- `VITE_BACKEND_API_URL`: Địa chỉ Backend `.NET` (ví dụ `http://localhost:5155` khi chạy `dotnet run` cục bộ, hoặc `http://localhost:5000/api/v1` khi chạy qua Docker Compose).
- `VITE_AI_SERVICE_URL`: Địa chỉ dịch vụ AI Python (mặc định `http://localhost:8000`).

### Các lệnh thường dùng

```powershell
# Cài đặt thư viện
npm install

# Chạy máy chủ phát triển Vite (HMR) tại http://localhost:5173
npm run dev

# Kiểm tra kiểu TypeScript (tsc -b) và đóng gói bản Production (dist/)
npm run build

# Kiểm tra chất lượng code & quy tắc React Hooks bằng oxlint
npm run lint
```

Hoặc chạy thông qua bộ kiểm tra chuẩn của toàn dự án từ thư mục gốc:

```powershell
.\scripts\harness.ps1 -Profile frontend
```

Tham chiếu thêm quy chuẩn màu sắc, cỡ chữ, khoảng cách và khả năng truy cập tại [../docs/UI_DESIGN_SYSTEM.md](../docs/UI_DESIGN_SYSTEM.md).
