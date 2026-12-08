# AIoT Smart Office Management System

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Python 3.12](https://img.shields.io/badge/Python-3.12-3776AB?logo=python&logoColor=white)](https://www.python.org/)
[![React 19](https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=111111)](https://react.dev/)
[![PostgreSQL 16](https://img.shields.io/badge/PostgreSQL-16%20%2B%20pgvector-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Docker Compose](https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white)](https://docs.docker.com/compose/)
[![Live Demo](https://img.shields.io/badge/Demo-soms.id.vn-16A34A)](https://soms.id.vn)

Hệ thống Quản trị Văn phòng Thông minh ứng dụng Thị giác Máy tính và AIoT, kết hợp **Chấm công Khuôn mặt Chống giả mạo**, **Giám sát Hiện diện Chỗ ngồi theo Đa giác & FSM**, **An ninh Ngoài giờ (SOC & OT)** và **Trung tâm Báo cáo Đa phân hệ** theo thời gian thực.

---

## 1. Tổng quan & 5 Phân hệ Nghiệp vụ

Hệ thống được tổ chức theo kiến trúc **Modular Monolith** (5 phân hệ nghiệp vụ cô lập schema cơ sở dữ liệu) phối hợp hai chiều với dịch vụ xử lý AI thị giác máy tính:

1. **Sinh trắc học & Nhân sự (`Biometrics`)**: Quản lý phòng ban, hồ sơ nhân viên (khóa mềm / kích hoạt lại / xóa vĩnh viễn) và đăng ký khuôn mặt đa góc (`FRONTAL`, `LEFT`, `RIGHT`). Tích hợp chuỗi 3 mô hình ONNX: **SCRFD** (phát hiện mặt & 5 điểm mốc), **MiniFASNet-V2** (chống giả mạo ảnh in/màn hình điện thoại) và **ArcFace** (vector đặc trưng 512 chiều chuẩn hóa L2); tự động kiểm định độ nét (Laplace variance) và chống trùng lặp sinh trắc (Cosine Similarity).
2. **Chấm công Tự động & Nghỉ phép (`Attendance`)**: Định danh 1:N không chạm tại Kiosk kèm bộ lọc chống lặp (**debounce 300 giây**); phân loại tự động `ON_TIME`, `LATE`, `EARLY_LEAVE`, `ABSENT`, `REVOKED` theo cấu hình ca làm (có trừ giờ nghỉ trưa và thời gian ân hạn); quản lý đơn nghỉ phép (tạo / thay thế / hủy), chốt vắng mặt cuối ngày và điều chỉnh công kèm nhật ký kiểm toán (**Audit Trail**).
3. **Giám sát Chỗ ngồi & Thiết lập Vùng ảo (`Occupancy`)**: Quản lý nguồn camera (Webcam, video mẫu, IP/RTSP/HTTP) và công cụ **HTML5 Canvas Zone Editor** vẽ đa giác chuẩn hóa `[0..1]`. Kết hợp mô hình phát hiện đầu người **RT-DETR**, thuật toán bắn tia (**Ray-Casting**) và máy trạng thái 4 bậc (`EMPTY`, `PRESENT`, `TEMP_AWAY`, `PROLONGED_AWAY`, cùng `WRONG_SEAT`) có bộ lọc chống nhiễu (**Anti-Flicker**), đóng băng cảnh báo trong giờ nghỉ trưa (`UTC+7`) và cập nhật tức thời qua **SignalR**.
4. **An ninh Ngoài giờ & Tăng ca (`Security SOC`)**: Tự động kích hoạt chế độ trực đêm (**Night Guard 19:00 – 06:30 UTC+7**, cuối tuần và ngày lễ); phân loại sự cố theo cây quyết định 3 mức (`LEVEL_1_OT` có OT duyệt, `LEVEL_2_UNAUTH` chưa duyệt OT, `LEVEL_3_BREACH` người lạ đột nhập) và cảnh báo giả mạo (`SPOOFING_ATTEMPT`). Trích xuất ảnh chụp & video 10 giây từ **Circular Ring Buffer** lên kho **Cloudflare R2 / MinIO**, gửi thông báo qua **Gmail SMTP / Telegram** và quản lý đóng biên bản (`ACKNOWLEDGED` / `FALSE_ALARM`).
5. **Trung tâm Báo cáo & Phân quyền (`Reporting`)**: Đồng bộ Read-Model liên module qua `InMemoryEventBus`; tổng hợp dữ liệu theo kỳ **Ngày / Tuần / Tháng / Tùy chỉnh**, tách bảng chấm công theo phòng ban, hồ sơ nhân viên 360°, quản trị 4 vai trò RBAC (`ADMIN`, `HR`, `DEPT_LEAD`, `SECURITY`), xuất **Excel đa sheet (`.xls`)**, **CSV UTF-8 BOM** và **Phiếu báo cáo chuẩn in A4**.

---

## 2. Giao diện Hệ thống (UI Showcase)

Giao diện quản trị xây dựng trên React 19 & TypeScript, đồng bộ múi giờ văn phòng Việt Nam (`UTC+7`) và theo dõi trực tiếp trạng thái kết nối của cả Backend `.NET` lẫn `AI Service`.

| Cổng Kiosk Chấm công Khuôn mặt AI | Sơ đồ Chỗ ngồi & Giám sát Đa Camera |
| :---: | :---: |
| ![Cổng Kiosk Chấm công AI](assets/screenshots/01-kiosk-face-checkin.jpg) | ![Sơ đồ Chỗ ngồi và Giám sát Đa Camera](assets/screenshots/02-occupancy-multicam.jpg) |
| *Chống giả mạo MiniFASNet-V2 (Liveness), định danh ArcFace 1:N và bộ lọc debounce 5 phút tại cổng.* | *Giám sát đồng thời nhiều camera (RTSP/Video/Webcam), lớp phủ đa giác bàn và trạng thái FSM trực tiếp qua SignalR.* |

| Trung tâm An ninh Ngoài giờ (SOC & OT) | Trung tâm Báo cáo & Phân tích Tổng hợp |
| :---: | :---: |
| ![Trung tâm An ninh Ngoài giờ SOC](assets/screenshots/03-security-soc.jpg) | ![Trung tâm Báo cáo Tổng hợp](assets/screenshots/04-reporting-hub.jpg) |
| *Trực đêm Night Guard, quản lý ngày lễ & OT, cảnh báo mức 3 kèm ảnh/video 10 giây và đóng biên bản sự cố.* | *Tổng hợp đa kỳ (Ngày/Tuần/Tháng/Tùy chỉnh), biểu đồ chuyên cần, xuất Excel đa sheet (`.xls`), CSV UTF-8 BOM và phiếu in A4.* |

---

## 3. Kiến trúc Hệ thống & Luồng Dữ liệu

```text
┌──────────────────────┐     HTTP / Multipart        ┌──────────────────────────────────┐
│ Camera IP / RTSP /   │ ──────────────────────────► │     Python AI Service (:8000)    │
│ Webcam / Kiosk       │                             │ FastAPI · ONNX Runtime · OpenCV  │
└──────────────────────┘                             │ SCRFD · MiniFASNet-V2 · ArcFace  │
                                                     │ RT-DETR · FSM · Ring Buffer      │
                                                     └────────────────┬─────────────────┘
                                                                      │ REST (BackendSyncClient)
                                                                      ▼
┌──────────────────────┐   REST API + SignalR Hub    ┌──────────────────────────────────┐
│  React 19 Frontend   │ ◄─────────────────────────► │   .NET 10 Backend (:5000/5155)   │
│  Vite · TypeScript   │    (/api/v1 & /hubs/*)      │  Modular Monolith (5 Modules)    │
│  Nginx Gateway       │                             │  JWT/RBAC · InMemoryEventBus     │
└──────────────────────┘                             └────────┬────────────────┬────────┘
                                                              │                │
                                                 EF Core / SQL│                │S3 AWSv4 Presigned URL
                                                              ▼                ▼
                                                    ┌──────────────────┐ ┌─────────────────────┐
                                                    │ PostgreSQL 16    │ │ Cloudflare R2 /     │
                                                    │ + pgvector       │ │ MinIO Object Storage│
                                                    │ (5 DB Schemas)   │ │ (Ảnh mẫu & Clip 10s)│
                                                    └──────────────────┘ └─────────────────────┘
```

- **Cô lập ranh giới module:** 5 module (`Biometrics`, `Attendance`, `Occupancy`, `Security`, `Reporting`) không tham chiếu trực tiếp DbContext hay assembly nội bộ của nhau; mọi trao đổi đi qua hợp đồng và sự kiện trong `SmartOffice.SharedKernel` (được kiểm chứng tự động bởi `ArchitectureIsolationTests`).
- **Tối ưu lưu trữ media:** Ảnh mẫu khuôn mặt, ảnh hiệu chuẩn camera, ảnh check-in và video bằng chứng sự cố được đẩy lên lưu trữ chuẩn S3 (Cloudflare R2 hoặc MinIO) và truy cập an toàn thông qua chữ ký **AWS Signature V4 Presigned URL**.

---

## 4. Công nghệ Sử dụng (Tech Stack)

| Tầng hệ thống | Công nghệ chính |
| :--- | :--- |
| **Backend** | C# `.NET 10`, `ASP.NET Core Web API`, `Entity Framework Core`, `SignalR`, `PBKDF2-SHA256`, `JWT (HS256)`, `xUnit` |
| **AI Service** | `Python 3.12`, `FastAPI`, `ONNX Runtime`, `OpenCV`, `NumPy`, `SCRFD`, `MiniFASNet-V2`, `ArcFace (512-D)`, `RT-DETR` |
| **Frontend** | `React 19`, `TypeScript`, `Vite 8`, `@microsoft/signalr`, `@phosphor-icons/react`, `HTML5 Canvas`, `oxlint` |
| **CSDL & Lưu trữ** | `PostgreSQL 16` (`pgvector`, 5 schema độc lập), `Cloudflare R2` / `MinIO` (S3-compatible AWS Signature V4) |
| **Hạ tầng & CI/CD** | `Docker`, `Docker Compose`, `Nginx Reverse Proxy`, `Let's Encrypt SSL`, `GitHub Actions` (Ubuntu VPS) |

---

## 5. Cấu trúc Thư mục Dự án

```text
AIoT-Smart-Office-Management-System/
├── .github/workflows/              # Pipeline CI/CD build, test và tự động deploy lên Ubuntu VPS
├── assets/screenshots/             # Ảnh chụp giao diện minh họa hệ thống
├── ai_service/                     # Dịch vụ AI Python 3.12 (FastAPI + ONNX Runtime)
│   ├── api/                        # Endpoints nhận diện khuôn mặt & giám sát chỗ ngồi
│   ├── modules/face_recognition/   # SCRFD, MiniFASNet-V2, ArcFace, căn chỉnh 5 điểm & Laplace blur
│   ├── modules/occupancy/          # RT-DETR, Ray-Casting, FSM 4 trạng thái & Night Guard scanner
│   ├── shared/                     # Cấu hình, BackendSyncClient & CircularRingBuffer
│   └── tests/                      # Unit tests logic hình học, FSM, anti-spoofing & giải mã ONNX
├── backend/                        # C# .NET 10 Modular Monolith
│   ├── database/                   # Script SQL khởi tạo 5 schema & bảng cơ sở dữ liệu
│   ├── src/Host/                   # SmartOffice.WebApi (Swagger, SignalR Hub, JWT Middleware, Health)
│   ├── src/Infrastructure/         # S3ObjectStorageService (R2/MinIO AWSv4), EventBus, Gmail/Telegram
│   ├── src/Shared/                 # SmartOffice.SharedKernel (Contracts, Events, VietnamDateTime, JWT)
│   ├── src/Modules/                # 5 phân hệ độc lập: Biometrics, Attendance, Occupancy, Security, Reporting
│   └── tests/                      # 25 bài kiểm thử đơn vị, tích hợp liên module & cô lập kiến trúc
├── frontend/                       # Giao diện quản trị Web (React 19 + TypeScript + Vite)
│   └── src/                        # Pages, Components, Services & Types (xem frontend/README.md)
├── deploy/                         # Docker Compose (local & production SSL), Nginx & .env.example
├── harness/                        # Cấu hình & báo cáo kiểm chứng tự động (doctor, frontend, backend, ai)
└── scripts/                        # PowerShell harness kiểm tra chất lượng theo từng phân hệ
```

---

## 6. Hướng dẫn Khởi chạy

### Cách 1: Chạy toàn bộ hệ thống trên máy cục bộ bằng Docker Compose

Sử dụng tệp cấu hình cục bộ (không yêu cầu chứng chỉ SSL Let's Encrypt):

```powershell
docker compose -f deploy/docker-compose.local.yml up -d --build
```

Sau khi 6 container khởi động hoàn tất, truy cập các dịch vụ tại:

| Dịch vụ | Container | Địa chỉ truy cập cục bộ | Ghi chú |
| :--- | :--- | :--- | :--- |
| **Nginx Gateway (Khuyến nghị)** | `smartoffice_gateway` | `http://localhost:8081` | Cổng hợp nhất Frontend, API & SignalR |
| **Frontend Web UI** | `smartoffice_frontend` | `http://localhost:3000` | Giao diện quản trị SPA trực tiếp |
| **Backend Web API** | `smartoffice_backend` | `http://localhost:5000/api/v1` | Swagger: `/swagger` · Health: `/api/health` |
| **AI Service API** | `smartoffice_ai_service` | `http://localhost:8000` | Docs: `/docs` · Health: `/health` |
| **PostgreSQL + pgvector** | `smartoffice_postgres` | `localhost:15432` | Tự khởi tạo 5 schema từ `01_init_schemas_and_tables.sql` |
| **MinIO Object Storage** | `smartoffice_minio` | API `:19000` · Console `:19001` | Bucket mặc định: `smartoffice-media` |

### Cách 2: Chạy Phát triển Cục bộ (Local Development)

1. **Backend (.NET 10):**
   ```powershell
   # Chạy nhanh ở chế độ Development (mặc định bật InMemory DB & dữ liệu mẫu)
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   dotnet run --project backend/src/Host/SmartOffice.WebApi/SmartOffice.WebApi.csproj --urls http://localhost:5155
   ```
2. **AI Service (Python 3.12):** Xem hướng dẫn thiết lập môi trường và trọng số ONNX tại [ai_service/README.md](ai_service/README.md).
3. **Frontend (React + Vite):**
   ```powershell
   cd frontend
   Copy-Item .env.example .env.local
   npm install
   npm run dev
   ```
   Giao diện phát triển chạy tại `http://localhost:5173`.

### Cách 3: Triển khai Production (Ubuntu VPS + HTTPS)

1. Chuẩn bị tệp `deploy/.env` từ mẫu [deploy/.env.example](deploy/.env.example) (điền thông tin PostgreSQL, Cloudflare R2 / MinIO, Gmail SMTP, Telegram và tên miền).
2. Cấp chứng chỉ SSL Let's Encrypt trên VPS và khởi chạy `docker compose -f deploy/docker-compose.yml up -d --build`.
3. Khi cấu hình các khóa SSH trong GitHub Actions Secrets (`VPS_HOST`, `VPS_USERNAME`, `VPS_SSH_KEY` hoặc `VPS_PASSWORD`, `VPS_PORT`), workflow [.github/workflows/deploy.yml](.github/workflows/deploy.yml) sẽ tự động build, chạy kiểm thử và cập nhật dịch vụ mỗi khi push lên nhánh `main`.

### Tài khoản Khởi tạo Mặc định (Phân quyền RBAC)

| Vai trò | Tên đăng nhập | Mật khẩu | Phạm vi truy cập |
| :--- | :--- | :--- | :--- |
| **ADMIN** | `admin_smartoffice` | `Admin@123` | Toàn quyền cấu hình hệ thống, camera/vùng bàn, tài khoản & dữ liệu toàn công ty |
| **HR** | `hr_demo` | `Hr@123` | Quản lý nhân sự, chấm công, ca làm, nghỉ phép, OT và báo cáo toàn công ty |
| **DEPT_LEAD** | `manager_demo` | `Manager@123` | Theo dõi nhân sự, chấm công, chỗ ngồi và báo cáo trong phạm vi phòng ban được gán |
| **SECURITY** | `security_demo` | `Security@123` | Trực ban an ninh SOC, xem tường camera, sơ đồ chỗ ngồi và xử lý biên bản sự cố |

---

## 7. Kiểm thử & Xác minh Chất lượng

Dự án đi kèm bộ kiểm tra tự động qua PowerShell Harness ([harness/README.md](harness/README.md)):

```powershell
# Kiểm tra điều kiện môi trường (.NET 10, Node.js, Python 3.12)
.\scripts\harness.ps1 -Profile doctor

# Chạy kiểm tra theo từng phân hệ hoặc toàn bộ
.\scripts\harness.ps1 -Profile frontend   # oxlint + tsc -b + vite build
.\scripts\harness.ps1 -Profile backend    # dotnet build + 25 xUnit tests (gồm ArchitectureIsolationTests)
.\scripts\harness.ps1 -Profile ai         # Python unittest cho logic hình học, FSM & face pipeline
.\scripts\harness.ps1 -Profile all
```

---

## 8. Tài liệu Tham chiếu

- **Kiến trúc & Bản đồ mã nguồn Frontend:** [frontend/README.md](frontend/README.md)
- **Hướng dẫn Dịch vụ AI Computer Vision:** [ai_service/README.md](ai_service/README.md)
- **Cấu hình Biến môi trường Triển khai:** [deploy/.env.example](deploy/.env.example)
- **Hệ thống Thiết kế Giao diện (UI/UX):** [docs/UI_DESIGN_SYSTEM.md](docs/UI_DESIGN_SYSTEM.md)
- **Đặc tả Yêu cầu Tổng thể:** [PROJECT_REQUIREMENTS.md](PROJECT_REQUIREMENTS.md)
- **Quy trình Kiểm chứng Harness:** [harness/README.md](harness/README.md)
