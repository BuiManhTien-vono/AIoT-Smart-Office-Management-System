# Thiết kế giao diện — Trang đăng nhập (Smart Office AIoT)

> Phạm vi áp dụng: **Chỉ áp dụng riêng cho trang đăng nhập** ([LoginPage.tsx](file:///d:/code/IOT/frontend/src/pages/auth/LoginPage.tsx) và [auth.css](file:///d:/code/IOT/frontend/src/pages/auth/auth.css)), tách biệt với hệ thống giao diện các trang điều hành sau đăng nhập trong [UI_DESIGN_SYSTEM.md](file:///d:/code/IOT/docs/UI_DESIGN_SYSTEM.md).

## 1. Bố cục tổng thể (Floating Blue Shell + White Card)

- **Nền ngoài (`.auth-canvas`):** Ảnh sảnh văn phòng sáng tối giản `frontend/src/assets/login-outer-bg.jpg` phủ lớp sáng nhẹ (`rgba(248, 250, 252, 0.35)` → `rgba(226, 232, 240, 0.45)`), căn giữa khung chính toàn màn hình.
- **Khung chính nổi (`.auth-shell`, `max-width: 968px`, `border-radius: 24px`):** Bề mặt kính mờ sáng (`rgba(255, 255, 255, 0.78)` + `backdrop-filter: blur(22px)`) kèm các khối cầu ánh sáng xanh dịu (`.auth-orb-*`).
  - **Cột trái (`.auth-welcome`):** Icon [app-icon.png](file:///d:/code/IOT/frontend/public/app-icon.png) (`48x48px`) + `Smart Office` + tiêu đề `Quản trị thông minh. An toàn chủ động.` (`#122844`, phụ đề `#2563EB`) và mô tả ngắn (`#40536C`).
  - **Cột phải (`.auth-card`):** Thẻ trắng bo góc (`border-radius: 18px`, `#FFFFFF`, bóng đổ sâu) chứa form đăng nhập: tiêu đề `Đăng nhập`, 2 ô nhập, nút icon con mắt ẩn/hiện mật khẩu, liên kết `Quên mật khẩu?`, nút `Đăng nhập` và ghi chú tài khoản nội bộ.
- **Tablet & Mobile (`<= 860px`):** Khung chính chuyển sang 1 cột, cột trái thu gọn thành tiêu đề chào mừng phía trên thẻ đăng nhập.

## 2. Nhận diện & Bảng màu

- **Icon thương hiệu:** [app-icon.png](file:///d:/code/IOT/frontend/public/app-icon.png).
- **Khung xanh:** Gradient `#2563EB` → `#1D4ED8` → `#0F2D5C`, chữ trắng `#FFFFFF` / `#DBEAFE`.
- **Thẻ đăng nhập:** Nền `#FFFFFF`, ô nhập `#F8FAFC` (viền `#E2E8F0`), chữ `#1B2C43` / `#52647A`, tiêu đề `#122844`, nút chính `#2563EB` → `#1D4ED8`.

## 3. Kiểu chữ & Tương tác

- **Font:** `'Inter', 'Segoe UI', Arial, sans-serif`.
- **Trợ năng & Tương tác:**
  - Nhãn `<label className="auth-sr-label">` cho screen reader trên cả 2 ô nhập.
  - Nút `HIỆN` / `ẨN` hỗ trợ bàn phím (`aria-pressed`).
  - Nút **Quên mật khẩu?** mở thông báo hỗ trợ inline (`role="status"`, không dùng `alert()`).
  - Ghi nhớ tên đăng nhập qua `localStorage` (`smart_office_remember_user`).
  - Hỗ trợ `prefers-reduced-motion: reduce`.
