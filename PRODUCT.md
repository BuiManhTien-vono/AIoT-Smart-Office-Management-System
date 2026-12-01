# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

Sản phẩm phục vụ vận hành thực tế tại doanh nghiệp/văn phòng với 4 nhóm người dùng chính đã xác nhận:

- **Quản trị viên (`ADMIN`)**: Quản lý tài khoản, phân quyền, phòng ban, danh sách camera, vùng ảo (zone/chỗ ngồi), ca làm việc và tham số hệ thống.
- **Nhân sự (`HR`)**: Quản lý hồ sơ nhân viên, đăng ký ảnh sinh trắc học khuôn mặt, đối soát chấm công, quản lý đơn nghỉ phép, đăng ký làm thêm ngoài giờ (OT) và xuất báo cáo chuyên cần.
- **Trưởng bộ phận (`DEPT_LEAD`)**: Theo dõi dữ liệu chấm công, sơ đồ chỗ ngồi theo thời gian thực và các cảnh báo rời vị trí/ngoài giờ trong phạm vi phòng ban được gán.
- **An ninh (`SECURITY`)**: Giám sát camera trực tiếp, theo dõi hàng đợi sự cố ngoài giờ (SOC), xác nhận xử lý hoặc đánh dấu báo động sai kèm biên bản.

*(Phân hệ cho vai trò **Nhân viên** xem thông tin và chấm công cá nhân được ghi nhận trong tài liệu thiết kế như hướng mở rộng tương lai, chưa triển khai chính thức.)*

## Product Purpose

Smart Office là ứng dụng web vận hành văn phòng thông minh ứng dụng thị giác máy tính (AIoT), hợp nhất quản trị nhân sự, chấm công tự động, giám sát hiện diện chỗ ngồi theo thời gian thực và kiểm soát an ninh ngoài giờ trên một hệ thống thống nhất.

Thành công của sản phẩm là giảm thao tác thủ công (chấm công không cần xếp hàng quẹt thẻ), giúp quản lý nắm bắt tình trạng hiện diện thực tế mà vẫn tôn trọng ranh giới quyền hạn, và giúp bộ phận an ninh phản ứng kịp thời với sự cố ngoài giờ có đầy đủ bằng chứng.

## Positioning

Khác với các phần mềm chấm công hoặc camera giám sát rời rạc, Smart Office vận hành theo **luồng tự động hóa khép kín từ camera AIoT**:

1. Nhận diện khuôn mặt qua camera cửa để tự động chấm công (có lọc trùng lặp).
2. Giám sát trạng thái hiện diện tại từng vùng bàn làm việc theo thời gian thực qua SignalR (`EMPTY`, `PRESENT`, `TEMP_AWAY`, `PROLONGED_AWAY`, tự tạm dừng cảnh báo trong giờ nghỉ trưa).
3. Phân loại và phát cảnh báo an ninh ngoài giờ theo 3 mức (có lịch OT, nhân viên không đăng ký OT, người lạ đột nhập) kèm ảnh chụp và video bằng chứng lưu trữ bảo mật.

## Operating Context

- **Môi trường sử dụng**: Văn phòng doanh nghiệp triển khai thực tế; vận hành chủ yếu trên máy tính để bàn (desktop) cho quản trị viên, nhân sự, trưởng bộ phận và phòng trực an ninh (SOC), có hỗ trợ tablet và điện thoại.
- **Kiến trúc kỹ thuật**: Frontend React + TypeScript + Vite (`frontend/`), giao tiếp với Backend .NET 10 Modular Monolith (5 module độc lập: `Biometrics`, `Attendance`, `Occupancy`, `Security`, `Reporting` với schema PostgreSQL riêng), SignalR cho dữ liệu thời gian thực, MinIO/S3 cho lưu trữ ảnh/video qua Presigned URL và Python AI service xử lý thị giác máy tính.
- **Dữ liệu trực tiếp**: Các màn hình giám sát và bảng điều khiển phụ thuộc vào kết nối thời gian thực (SignalR) và cần thể hiện rõ trạng thái kết nối cũng như thời điểm cập nhật gần nhất.

## Capabilities and Constraints

- **Cô lập dữ liệu & Phân quyền**: Quyền truy cập được kiểm soát từ phía máy chủ theo vai trò; `DEPT_LEAD` chỉ xem được dữ liệu thuộc phòng ban được phân công. Ẩn menu trên giao diện không thay thế kiểm tra quyền ở API.
- **Bảo vệ dữ liệu nhạy cảm**: Ảnh sinh trắc học khuôn mặt và bằng chứng an ninh (snapshot, video) được bảo vệ theo quyền truy cập và phát qua Presigned URL có thời hạn.
- **Tính trung thực của dữ liệu**: Giao diện vận hành chỉ phản ánh dữ liệu và trạng thái thực tế từ hệ thống; không tự ý tạo số liệu giả, cảnh báo giả hoặc giả lập kết quả khi chưa được yêu cầu kiểm thử cục bộ.
- **Ràng buộc nghiệp vụ**: Mọi thay đổi ngưỡng nghiệp vụ (như thời gian ân hạn đi muộn, ngưỡng rời bàn `>= 15` phút, giờ nghỉ trưa) hoặc hợp đồng API phải đối chiếu giữa tài liệu và DTO/controller backend trước khi áp dụng.

## Brand Commitments

- **Tên sản phẩm**: Smart Office (hoặc Smart Office AIoT).
- **Ngôn ngữ**: Tiếng Việt là ngôn ngữ chính trên toàn bộ giao diện.
- **Tài liệu định hướng hiện có**: `docs/UI_DESIGN_SYSTEM.md` là tài liệu tham chiếu nội bộ hiện hành cho hệ thống giao diện (bề mặt glassmorphism với ảnh nền `frontend/src/assets/background.png` sau đăng nhập, trang đăng nhập riêng).

## Evidence on Hand

- Tài liệu phân tích, user stories và thiết kế hệ thống trong `docs/` (`00_PRODUCT_BACKLOG_USER_STORIES.md`, `01_YEU_CAU_HE_THONG.md`, `02_SO_DO_PHAN_RA_CHUC_NANG.md`, `03_THIET_KE_HE_THONG.md`, `04_THIET_KE_CO_SO_DU_LIEU.md`, `UI_DESIGN_SYSTEM.md`).
- Mã nguồn ứng dụng web đang hoạt động tại `frontend/src/` (các trang Login, Dashboard, Employee Directory, Daily Attendance, Live Seat Map, Zone Editor, Security SOC, Reporting Hub, Monthly Report, User Management) và backend tại `backend/`.
- **Chưa có**: Số liệu đánh giá hiệu năng sản xuất thực tế, phản hồi/chứng thực khách hàng (testimonials) hoặc case study thương mại bên ngoài — các công việc sau này không được tự ý bịa đặt các nội dung này.

## Product Principles

1. **Tác nghiệp rõ ràng, ưu tiên trạng thái và cảnh báo**: Đưa thông tin cần xử lý ngay (cảnh báo an ninh, trạng thái kết nối trực tiếp, hành động chính của màn hình) lên vị trí dễ nhận biết nhất.
2. **Bảo mật theo vai trò từ gốc**: Mọi luồng xem ảnh sinh trắc học, bằng chứng an ninh và dữ liệu phòng ban phải tôn trọng phạm vi quyền hạn thực tế của tài khoản.
3. **Liên thông khép kín giữa các phân hệ**: Thiết kế luồng thao tác phản ánh đúng sự liên kết dữ liệu giữa Hồ sơ sinh trắc học, Chấm công, Hiện diện chỗ ngồi và An ninh ngoài giờ.
4. **Trung thực với trạng thái hệ thống**: Luôn hiển thị rõ trạng thái kết nối thời gian thực, thời điểm cập nhật và lỗi hệ thống rõ ràng bằng tiếng Việt dễ hiểu.

## Accessibility & Inclusion

- **Thiết bị ưu tiên**: Desktop-first, hỗ trợ responsive cho tablet và điện thoại.
- **Tiêu chuẩn tiếp cận**: Tuân thủ mức tương phản chữ/nền và điều hướng bằng bàn phím cơ bản (chuẩn WCAG AA); không bao giờ truyền đạt trạng thái (như hiện diện, đi muộn, cảnh báo) chỉ bằng màu sắc đơn thuần mà phải đi kèm nhãn hoặc biểu tượng.
