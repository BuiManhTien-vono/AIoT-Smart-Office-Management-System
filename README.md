# AIoT Smart Office Management System

**Hệ thống Quản trị Văn phòng Thông minh ứng dụng Thị giác Máy tính & AIoT**  
Hỗ trợ **Chấm công Khuôn mặt Chống giả mạo**, **Giám sát Hiện diện Chỗ ngồi theo Máy trạng thái (FSM)**, **Trực ban An ninh Ngoài giờ (SOC & OT)** và **Trung tâm Báo cáo Điều hành Đa phân hệ**.

---

## 1. Tổng quan Nghiệp vụ Cốt lõi

Hệ thống giải quyết bài toán vận hành văn phòng hiện đại thông qua sự phối hợp đồng bộ giữa xử lý thị giác máy tính thời gian thực và kiến trúc quản trị phân quyền chặt chẽ:

1. **Sinh trắc học & Hồ sơ Nhân sự (`Biometrics`)**: Quản lý phòng ban, hồ sơ nhân viên, trích xuất vector đặc trưng khuôn mặt **ArcFace 512 chiều** theo nhiều góc chụp (`FRONTAL`, `LEFT`, `RIGHT`), kiểm tra độ nét Laplace và chống giả mạo sinh trắc học (**MiniFASNet-V2** phát hiện ảnh in giấy / màn hình điện thoại).
2. **Chấm công Tự động & Quản lý Nghỉ phép (`Attendance`)**: Nhận diện điểm danh vào/ra tại cổng, tự động tính phút đi muộn / về sớm theo cấu hình ca làm việc (có trừ khung giờ nghỉ trưa và thời gian ân hạn), quản lý đơn nghỉ phép và chốt vắng mặt cuối ngày.
3. **Giám sát Hiện diện Chỗ ngồi & Thiết lập Vùng ảo (`Occupancy`)**: Công cụ vẽ đa giác chuẩn hóa `[0..1]` trực tiếp trên khung hình camera (**HTML5 Canvas Zone Editor**), kết hợp mô hình **RT-DETR** và máy trạng thái hữu hạn **FSM** (`EMPTY` → `PRESENT` → `TEMP_AWAY` → `PROLONGED_AWAY` / `WRONG_SEAT`) để đo lường hiệu suất sử dụng không gian làm việc.
4. **An ninh Ngoài giờ & Đăng ký Tăng ca (`Security SOC`)**: Giám sát trực đêm (**Night Guard 19:00 – 06:00**), đối chiếu danh sách đăng ký OT đã duyệt để phân loại cảnh báo 4 cấp độ, gửi cảnh báo Telegram kèm ảnh bằng chứng lưu trên MinIO / Cloudflare R2 và xử lý biên bản sự cố (SLA).
5. **Trung tâm Báo cáo & Phân tích (`Reporting`)**: Tổng hợp dữ liệu xuyên phân hệ theo kỳ **Ngày / Tuần / Tháng / Tùy chỉnh**, tách bảng chấm công theo từng tab phòng ban, tra cứu hồ sơ 360° nhân viên, xuất **Sổ tay Excel Đa Sheet (`.xls`)**, **CSV UTF-8 BOM** và **Phiếu Báo cáo Hành chính chuẩn In A4 / PDF**.

---

## 2. Kiến trúc Tổng thể & Luồng Dữ liệu

```text
┌──────────────────────┐      HTTP / FormData       ┌───────────────────────────────┐
│  Camera / Webcam /   │ ─────────────────────────► │   Python AI Service (:8000)   │
│  Luồng IP / Video    │                            │ FastAPI · ONNX · ArcFace ·    │
└──────────────────────┘                            │ MiniFASNet-V2 · RT-DETR · FSM │
                                                    └──────────────┬────────────────┘
                                                                   │ Đồng bộ sự kiện / Vector
                                                                   ▼
┌──────────────────────┐    REST API + SignalR      ┌───────────────────────────────┐
│  React 19 Frontend   │ ◄────────────────────────► │  .NET 10 Backend (:5000/5155) │
│ Vite · TypeScript ·  │    (/api/v1 & /hubs/*)     │ Modular Monolith · 5 Modules  │
│ Canvas · Glass UI    │                            │ SharedKernel Events/Contracts │
└──────────────────────┘                            └──────┬───────────────┬────────┘
                                                           │               │
                                              EF Core / SQL│               │S3 AWSv4 Presigned URL
                                                           ▼               ▼
                                              ┌─────────────────┐   ┌────────────────────┐
                                              │ PostgreSQL 16   │   │ MinIO / Cloudflare │
                                              │ + pgvector      │   │ R2 Object Storage  │
                                              │ (5 DB Schemas)  │   │ (Ảnh mẫu/Snapshot) │
                                              └─────────────────┘   └────────────────────┘
```

---

## 3. Cấu trúc Thư mục Dự án

```text
AIoT-Smart-Office-Management-System/
├── backend/                        # C# .NET 10 Modular Monolith
│   ├── database/                   # Script SQL khởi tạo 5 schema & bảng ban đầu
│   ├── src/
│   │   ├── Host/                   # SmartOffice.WebApi (Entry point, SignalR Hub, Auth, Health)
│   │   ├── Infrastructure/         # Lưu trữ S3/R2/MinIO, tích hợp hạ tầng dùng chung
│   │   ├── Shared/                 # SmartOffice.SharedKernel (Contracts, Domain Events, Timezone VN)
│   │   └── Modules/                # 5 Module nghiệp vụ cô lập Schema cơ sở dữ liệu
│   │       ├── Biometrics/         # Hồ sơ nhân sự, phòng ban, vector sinh trắc học 512-D
│   │       ├── Attendance/         # Ca làm, nhật ký vào/ra, đơn nghỉ phép, chốt vắng
│   │       ├── Occupancy/          # Camera, vùng đa giác bàn làm việc, nhật ký FSM
│   │       ├── Security/           # Trực đêm Night Guard, đăng ký OT, sự cố an ninh SOC
│   │       └── Reporting/          # Read-model tổng hợp Ngày/Tuần/Tháng, quản trị tài khoản
│   └── tests/                      # Unit tests & ArchitectureIsolationTests kiểm soát ranh giới module
├── ai_service/                     # Dịch vụ AI Python 3.12 (FastAPI + ONNX Runtime)
│   ├── modules/face_recognition/   # Phát hiện mặt, kiểm tra độ nét, chống giả mạo & trích xuất 512-D
│   └── modules/occupancy/          # Phát hiện người RT-DETR & máy trạng thái chỗ ngồi FSM
├── frontend/                       # Giao diện quản trị Web (React 19 + TypeScript + Vite)
│   └── src/                        # Xem chi tiết bản đồ components & services tại frontend/README.md
├── deploy/                         # Cấu hình triển khai Docker Compose & Nginx Reverse Proxy
├── docs/                           # Hồ sơ phân tích thiết kế hệ thống & quy chuẩn UI/UX
│   ├── 01_YEU_CAU_HE_THONG.md
│   ├── 02_SO_DO_PHAN_RA_CHUC_NANG.md
│   ├── 03_THIET_KE_HE_THONG.md
│   ├── 04_THIET_KE_CO_SO_DU_LIEU.md
│   ├── UI_DESIGN_SYSTEM.md
│   └── HO_SO_THIET_KE_HE_THONG.tex
├── harness/                        # Quy trình kiểm chứng tự động (doctor, frontend, backend, ai)
├── scripts/                        # Script PowerShell chạy kiểm tra môi trường & chất lượng code
└── PROJECT_REQUIREMENTS.md         # Đặc tả tổng hợp yêu cầu toàn hệ thống
```

---

## 4. Công nghệ Sử dụng (Tech Stack)

| Tầng | Công nghệ chính |
| :--- | :--- |
| **Backend** | C# `.NET 10`, `ASP.NET Core Web API`, `Entity Framework Core`, `SignalR`, kiến trúc `Modular Monolith` |
| **AI Service** | `Python 3.12`, `FastAPI`, `ONNX Runtime`, `OpenCV`, `ArcFace (512-D)`, `MiniFASNet-V2`, `RT-DETR` |
| **Frontend** | `React 19`, `TypeScript`, `Vite 8`, `@microsoft/signalr`, `@phosphor-icons/react`, `HTML5 Canvas`, `oxlint` |
| **Cơ sở dữ liệu & Lưu trữ** | `PostgreSQL 16` (`pgvector`), `MinIO` / `Cloudflare R2` (chuẩn S3 AWS Signature V4) |
| **Triển khai & DevOps** | `Docker Compose`, `Nginx` Reverse Proxy, `Let's Encrypt SSL` |

---

## 5. Hướng dẫn Khởi chạy

### Cách 1: Khởi chạy toàn bộ hệ thống bằng Docker Compose (Khuyến nghị)

Từ thư mục gốc của dự án, chạy lệnh:

```powershell
docker compose -f deploy/docker-compose.yml up -d --build
```

Sau khi các container khởi động hoàn tất (`Healthy` / `Started`), truy cập các cổng dịch vụ sau:

| Dịch vụ | Container | Địa chỉ truy cập mặc định | Ghi chú |
| :--- | :--- | :--- | :--- |
| **Frontend Web UI** | `smartoffice_frontend` | `http://localhost:3000` | Giao diện quản trị SPA (Nginx) |
| **Backend Web API** | `smartoffice_backend` | `http://localhost:5000/api/v1` | Health check: `http://localhost:5000/api/health` |
| **AI Service API** | `smartoffice_ai_service` | `http://localhost:8000` | Health check: `http://localhost:8000/health` |
| **PostgreSQL + pgvector** | `smartoffice_postgres` | `localhost:5432` | Tự nạp `01_init_schemas_and_tables.sql` |
| **MinIO Object Storage** | `smartoffice_minio` | API `:9000` · Console `:9001` | Bucket mặc định: `smartoffice-media` |

> **Tài khoản quản trị khởi tạo mặc định:**  
> Tên đăng nhập: `admin_smartoffice` — Mật khẩu: `Admin@123` (Vai trò `ADMIN`).

### Cách 2: Chạy môi trường Phát triển Cục bộ (Local Development)

1. **Backend (.NET 10):**
   ```powershell
   # Chạy nhanh với In-Memory DB để thử nghiệm giao diện (hoặc bỏ biến này nếu đã nối PostgreSQL):
   $env:Database__UseInMemory = 'true'
   dotnet run --project backend/src/Host/SmartOffice.WebApi/SmartOffice.WebApi.csproj --urls http://localhost:5155
   ```
2. **AI Service (Python 3.12):** Xem hướng dẫn cài đặt môi trường ảo và trọng số ONNX chi tiết tại [ai_service/README.md](ai_service/README.md).
3. **Frontend (React + Vite):**
   ```powershell
   cd frontend
   Copy-Item .env.example .env.local
   npm install
   npm run dev
   ```
   Giao diện phát triển mặc định chạy tại `http://localhost:5173` (xem thêm chi tiết kiến trúc code tại [frontend/README.md](frontend/README.md)).

---

## 6. Kiểm tra Chất lượng & Quy trình Harness

Dự án tích hợp bộ công cụ kiểm tra tự động trong thư mục [harness/](harness/README.md) để xác minh môi trường, kiến trúc cô lập module, lint và build cho từng phần:

```powershell
# Kiểm tra công cụ máy trạm (dotnet, node, python, docker...)
.\scripts\harness.ps1 -Profile doctor

# Kiểm tra từng phân hệ độc lập
.\scripts\harness.ps1 -Profile frontend
.\scripts\harness.ps1 -Profile backend
.\scripts\harness.ps1 -Profile ai
```

---

## 7. Tài liệu Tham chiếu Nhanh

- **Bản đồ mã nguồn & hướng dẫn đọc code Frontend:** [frontend/README.md](frontend/README.md)
- **Hướng dẫn dịch vụ AI Computer Vision:** [ai_service/README.md](ai_service/README.md)
- **Hệ thống thiết kế giao diện (UI/UX Design System):** [docs/UI_DESIGN_SYSTEM.md](docs/UI_DESIGN_SYSTEM.md)
- **Đặc tả yêu cầu tổng thể:** [PROJECT_REQUIREMENTS.md](PROJECT_REQUIREMENTS.md)
- **Quy tắc phối hợp cùng AI Agent:** [AGENTS.md](AGENTS.md) và [harness/README.md](harness/README.md)
