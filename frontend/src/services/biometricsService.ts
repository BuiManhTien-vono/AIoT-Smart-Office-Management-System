/**
 * @file biometricsService.ts
 * @description Dịch vụ quản lý hồ sơ nhân sự, phòng ban và sinh trắc học khuôn mặt (kết hợp Backend .NET & Python AI).
 *
 * Luồng tích hợp hai tầng:
 * 1. **Backend .NET (`/api/v1/biometrics/*`)**: Quản lý CRUD nhân viên, phòng ban, tải ảnh đại diện/ảnh mẫu lên kho đối tượng R2/MinIO và lưu vector đặc trưng 512 chiều vào PostgreSQL (`pgvector`).
 * 2. **Python AI Service (`:8000/api/v1/face/*`)**: Chạy mô hình SCRFD + ArcFace để trích xuất vector khuôn mặt, kiểm tra trùng lặp danh tính sinh trắc và mô phỏng quét mặt qua cổng chấm công (Gate Check-in).
 * 3. **Tối ưu băng thông phía trình duyệt**: Hàm `compressImageBlob` tự động thu nhỏ ảnh lớn từ webcam/điện thoại trước khi upload.
 */

import { apiRequest, apiFetch } from './apiClient';
import type {
  Department,
  Employee,
  CreateEmployeeInput,
  RegisterBiometricVectorInput,
  BiometricMediaUploadResponse,
  BiometricVectorResponse,
  AiExtractFeaturesResponse,
  AiVerifyDuplicateResponse,
  AiGateCheckinResponse,
} from '../types/biometrics.types';

/** Địa chỉ gốc của dịch vụ Python AI phục vụ trích xuất và so khớp khuôn mặt. */
const AI_BASE_URL = import.meta.env.VITE_AI_SERVICE_URL || 'http://localhost:8000';

/**
 * Thu nhỏ và nén ảnh ngay trên trình duyệt (Client-side Image Compression)
 * nếu kích thước vượt quá maxDimension hoặc dung lượng > 180KB,
 * giúp tốc độ tải ảnh từ Điện thoại/Webcam lên VPS nhanh gấp 5-10 lần.
 */
export async function compressImageBlob(
  fileOrBlob: File | Blob,
  maxDimension = 960,
  quality = 0.85
): Promise<Blob> {
  if (typeof document === 'undefined' || typeof createImageBitmap === 'undefined') {
    return fileOrBlob;
  }
  // Bỏ qua bước vẽ lại Canvas nếu ảnh đầu vào đã là JPEG nhỏ gọn (<= 140KB) để giữ nguyên chất lượng gốc
  if (fileOrBlob.size <= 140 * 1024 && fileOrBlob.type === 'image/jpeg') {
    return fileOrBlob;
  }

  try {
    const bitmap = await createImageBitmap(fileOrBlob);
    const { width, height } = bitmap;
    const maxSide = Math.max(width, height);
    // Giữ nguyên tỷ lệ khung hình (aspect ratio), chỉ thu nhỏ khi cạnh dài nhất vượt ngưỡng maxDimension
    const scale = maxSide > maxDimension ? maxDimension / maxSide : 1;
    const targetW = Math.max(1, Math.round(width * scale));
    const targetH = Math.max(1, Math.round(height * scale));

    const canvas = document.createElement('canvas');
    canvas.width = targetW;
    canvas.height = targetH;
    const ctx = canvas.getContext('2d');
    if (!ctx) {
      bitmap.close();
      return fileOrBlob;
    }

    ctx.drawImage(bitmap, 0, 0, targetW, targetH);
    bitmap.close();

    return await new Promise<Blob>((resolve) => {
      canvas.toBlob(
        (blob) => resolve(blob || fileOrBlob),
        'image/jpeg',
        quality
      );
    });
  } catch {
    return fileOrBlob;
  }
}

/** Lấy danh sách toàn bộ phòng ban trong công ty. */
export async function listDepartments(token: string, signal?: AbortSignal): Promise<Department[]> {
  return apiRequest<Department[]>('/biometrics/departments', {
    method: 'GET',
    token,
    signal,
  });
}

/** Tạo mới một phòng ban kèm mã định danh (`departmentCode`) và tên hiển thị. */
export async function createDepartment(
  token: string,
  input: { departmentCode: string; departmentName: string; description?: string },
  signal?: AbortSignal
): Promise<Department> {
  return apiRequest<Department>('/biometrics/departments', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Lấy danh sách hồ sơ nhân sự, hỗ trợ lọc theo `departmentId` cho Trưởng phòng hoặc bộ lọc UI. */
export async function listEmployees(
  token: string,
  departmentId?: string,
  signal?: AbortSignal
): Promise<Employee[]> {
  const query = departmentId ? `?departmentId=${encodeURIComponent(departmentId)}` : '';
  return apiRequest<Employee[]>(`/biometrics/employees${query}`, {
    method: 'GET',
    token,
    signal,
  });
}

/** Truy vấn chi tiết hồ sơ và trạng thái đăng ký sinh trắc của một nhân viên theo `id`. */
export async function getEmployee(
  token: string,
  id: string,
  signal?: AbortSignal
): Promise<Employee> {
  return apiRequest<Employee>(`/biometrics/employees/${encodeURIComponent(id)}`, {
    method: 'GET',
    token,
    signal,
  });
}

/** Khởi tạo hồ sơ nhân viên mới (chưa bao gồm vector khuôn mặt — bước đăng ký mặt thực hiện nối tiếp). */
export async function createEmployee(
  token: string,
  input: CreateEmployeeInput,
  signal?: AbortSignal
): Promise<Employee> {
  return apiRequest<Employee>('/biometrics/employees', {
    method: 'POST',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Vô hiệu hóa mềm (Soft-delete / Nghỉ việc) nhân viên: ngừng nhận diện cổng nhưng vẫn bảo toàn lịch sử chấm công. */
export async function deactivateEmployee(
  token: string,
  id: string,
  signal?: AbortSignal
): Promise<{ success: boolean; message: string }> {
  return apiRequest<{ success: boolean; message: string }>(
    `/biometrics/employees/${encodeURIComponent(id)}`,
    {
      method: 'DELETE',
      token,
      signal,
    }
  );
}

/** Cập nhật thông tin hành chính (họ tên, email, số điện thoại, chức danh, phòng ban) của nhân viên. */
export async function updateEmployee(
  token: string,
  id: string,
  input: import('../types/biometrics.types').UpdateEmployeeInput,
  signal?: AbortSignal
): Promise<Employee> {
  return apiRequest<Employee>(`/biometrics/employees/${encodeURIComponent(id)}`, {
    method: 'PUT',
    token,
    body: JSON.stringify(input),
    signal,
  });
}

/** Xóa vĩnh viễn (Hard-delete) hồ sơ nhân sự và toàn bộ mẫu sinh trắc khỏi cơ sở dữ liệu — thao tác không thể hoàn tác. */
export async function deleteEmployeePermanently(
  token: string,
  id: string,
  signal?: AbortSignal
): Promise<void> {
  return apiRequest<void>(`/biometrics/employees/${encodeURIComponent(id)}/permanent`, {
    method: 'DELETE',
    token,
    signal,
  });
}

/** Kích hoạt lại tài khoản nhân sự từng bị vô hiệu hóa mềm. */
export async function reactivateEmployee(
  token: string,
  id: string,
  signal?: AbortSignal
): Promise<void> {
  return apiRequest<void>(`/biometrics/employees/${encodeURIComponent(id)}/reactivate`, {
    method: 'POST',
    token,
    signal,
  });
}

/** Lấy danh sách các mẫu vector và ảnh góc mặt đã đăng ký của một nhân viên cụ thể. */
export async function listEmployeeSamples(
  token: string,
  employeeId: string,
  signal?: AbortSignal
): Promise<BiometricVectorResponse[]> {
  return apiRequest<BiometricVectorResponse[]>(
    `/biometrics/employees/${encodeURIComponent(employeeId)}/samples`,
    {
      method: 'GET',
      token,
      signal,
    }
  );
}

/** Lưu một vector đặc trưng khuôn mặt (512 float) gắn với góc chụp (`FRONTAL`, `LEFT`, `RIGHT`...) vào hồ sơ nhân viên. */
export async function registerBiometricVector(
  token: string,
  employeeId: string,
  input: RegisterBiometricVectorInput,
  signal?: AbortSignal
): Promise<{ success: boolean; message: string; vectorCount: number }> {
  return apiRequest<{ success: boolean; message: string; vectorCount: number }>(
    `/biometrics/employees/${encodeURIComponent(employeeId)}/vectors`,
    {
      method: 'POST',
      token,
      body: JSON.stringify(input),
      signal,
    }
  );
}

/** Nén ảnh tới cạnh tối đa 720px và tải lên làm ảnh đại diện (`avatarUrl`) cho nhân viên. */
export async function uploadEmployeeAvatar(
  token: string,
  employeeId: string,
  file: File | Blob,
  signal?: AbortSignal
): Promise<BiometricMediaUploadResponse> {
  const compressed = await compressImageBlob(file, 720, 0.85);
  const formData = new FormData();
  formData.append('file', compressed, 'avatar.jpg');

  const response = await apiFetch(
    `/biometrics/employees/${encodeURIComponent(employeeId)}/avatar`,
    {
      method: 'POST',
      token,
      body: formData,
      signal,
    }
  );

  return response.json() as Promise<BiometricMediaUploadResponse>;
}

/** Tải ảnh chụp mẫu khuôn mặt theo tư thế (`poseLabel`) lên kho đối tượng để đối chiếu hậu kiểm sinh trắc. */
export async function uploadBiometricSampleImage(
  token: string,
  employeeId: string,
  file: File | Blob,
  poseLabel: string = 'FRONTAL',
  signal?: AbortSignal
): Promise<BiometricMediaUploadResponse> {
  const compressed = await compressImageBlob(file, 960, 0.85);
  const formData = new FormData();
  formData.append('file', compressed, `${poseLabel.toLowerCase()}_sample.jpg`);

  const response = await apiFetch(
    `/biometrics/employees/${encodeURIComponent(employeeId)}/sample-image?poseLabel=${encodeURIComponent(poseLabel)}`,
    {
      method: 'POST',
      token,
      body: formData,
      signal,
    }
  );

  return response.json() as Promise<BiometricMediaUploadResponse>;
}

// ==========================================
// AI Service APIs (Port 8000)
// ==========================================

/**
 * Gửi khung hình tới Python AI Service để phát hiện khuôn mặt, kiểm tra chất lượng ảnh (độ mờ, ánh sáng, góc nghiêng)
 * và trích xuất vector nhúng ArcFace 512 chiều.
 *
 * Lưu ý đặc biệt: Khi ảnh không đạt chuẩn sinh trắc (không thấy mặt, có nhiều mặt, bị lóa...), FastAPI trả `HTTP 422`
 * kèm object chẩn đoán chi tiết trong `detail`; hàm sẽ trả nguyên object này về UI để hiển thị hướng dẫn chụp lại thay vì ném lỗi chung.
 */
export async function extractFaceFeatures(
  file: File | Blob,
  signal?: AbortSignal
): Promise<AiExtractFeaturesResponse> {
  const compressed = await compressImageBlob(file, 960, 0.85);
  const formData = new FormData();
  formData.append('file', compressed, 'face.jpg');

  const response = await fetch(`${AI_BASE_URL}/api/v1/face/extract-features`, {
    method: 'POST',
    body: formData,
    signal,
  });

  if (!response.ok) {
    if (response.status === 422) {
      try {
        const errorJson = (await response.json()) as { detail?: AiExtractFeaturesResponse };
        if (errorJson?.detail && typeof errorJson.detail === 'object') {
          return errorJson.detail;
        }
      } catch {
        // fall through
      }
    }
    const errorText = await response.text();
    try {
      const errorJson = JSON.parse(errorText) as { detail?: AiExtractFeaturesResponse | string };
      if (errorJson.detail && typeof errorJson.detail === 'object') {
        return errorJson.detail;
      }
      throw new Error(typeof errorJson.detail === 'string' ? errorJson.detail : errorText);
    } catch (parseErr) {
      if (parseErr instanceof Error && parseErr.message !== errorText) {
        throw parseErr;
      }
      throw new Error(`AI Service error (${response.status}): ${errorText}`);
    }
  }

  return response.json() as Promise<AiExtractFeaturesResponse>;
}

/**
 * Đối chiếu vector khuôn mặt mới với tập hồ sơ hiện có để ngăn chặn gian lận đăng ký 1 khuôn mặt cho 2 mã nhân viên khác nhau.
 *
 * @param newEmbedding Vector 512 chiều vừa trích xuất.
 * @param existingRecords Danh sách vector hiện có trong hệ thống để tính độ tương đồng Cosine.
 * @param threshold Ngưỡng tương đồng cảnh báo trùng lặp (mặc định `0.65`).
 */
export async function verifyDuplicateFace(
  newEmbedding: number[],
  existingRecords: Array<{ employee_id: string; embedding: number[] }>,
  threshold = 0.65,
  signal?: AbortSignal
): Promise<AiVerifyDuplicateResponse> {
  const response = await fetch(`${AI_BASE_URL}/api/v1/face/verify-duplicate`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      new_embedding: newEmbedding,
      existing_records: existingRecords,
      threshold,
    }),
    signal,
  });

  if (!response.ok) {
    const errorText = await response.text();
    throw new Error(`AI Duplicate Check error (${response.status}): ${errorText}`);
  }

  return response.json() as Promise<AiVerifyDuplicateResponse>;
}

/**
 * Gửi ảnh chụp từ webcam/camera cổng vào endpoint nhận diện chấm công trực tiếp (`gate-checkin`) của AI Service.
 * AI Service sẽ tự động so khớp vector, kiểm tra chống giả mạo (liveness/anti-spoofing) và đẩy kết quả chấm công sang Backend .NET.
 */
export async function testGateCheckin(
  file: File | Blob,
  gateCameraId = 'GATE_MAIN_CAM_01',
  isCheckinAttempt = false,
  signal?: AbortSignal
): Promise<AiGateCheckinResponse> {
  const compressed = await compressImageBlob(file, 720, 0.82);
  const formData = new FormData();
  formData.append('file', compressed, 'checkin.jpg');
  formData.append('camera_id', gateCameraId);
  formData.append('is_checkin_attempt', String(isCheckinAttempt));

  const response = await fetch(`${AI_BASE_URL}/api/v1/face/gate-checkin`, {
    method: 'POST',
    body: formData,
    signal,
  });

  if (!response.ok) {
    let errorDetail = '';
    try {
      const errorJson = (await response.json()) as { detail?: string };
      errorDetail = errorJson.detail || '';
    } catch {
      errorDetail = await response.text();
    }
    const err = new Error(errorDetail || `AI Gate Check-in error (${response.status})`);
    (err as unknown as { status: number }).status = response.status;
    throw err;
  }

  return response.json() as Promise<AiGateCheckinResponse>;
}
