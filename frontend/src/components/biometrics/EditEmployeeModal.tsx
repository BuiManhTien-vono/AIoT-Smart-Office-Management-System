/**
 * @file EditEmployeeModal.tsx
 * @description Hộp thoại cập nhật hồ sơ hành chính và trạng thái làm việc của nhân sự hiện có.
 *
 * Giữ cố định mã định danh `employeeCode` (chỉ đọc) để bảo toàn khóa tham chiếu liên phân hệ,
 * đồng bộ lại state biểu mẫu mỗi khi prop `employee` thay đổi và chuẩn hóa chữ thường cho địa chỉ email trước khi gửi API `PUT`.
 */

import { useEffect, useRef, useState } from 'react';
import { Icon } from '../common/Icon';
import type { Department, Employee, UpdateEmployeeInput } from '../../types/biometrics.types';
import { updateEmployee, uploadEmployeeAvatar } from '../../services/biometricsService';

interface EditEmployeeModalProps {
  isOpen: boolean;
  onClose: () => void;
  employee: Employee | null;
  departments: Department[];
  token: string;
  onSuccess: () => void;
}

export function EditEmployeeModal({
  isOpen,
  onClose,
  employee,
  departments,
  token,
  onSuccess,
}: EditEmployeeModalProps) {
  const dialogRef = useRef<HTMLDialogElement>(null);

  // State biểu mẫu hồ sơ nhân sự và ảnh đại diện tạm (preview trước khi upload lên R2)
  const [fullName, setFullName] = useState<string>('');
  const [email, setEmail] = useState<string>('');
  const [phone, setPhone] = useState<string>('');
  const [deptId, setDeptId] = useState<string>('');
  const [isActive, setIsActive] = useState<boolean>(true);
  const [avatarFile, setAvatarFile] = useState<File | null>(null);
  const [avatarPreviewUrl, setAvatarPreviewUrl] = useState<string | null>(null);

  const [isSubmitting, setIsSubmitting] = useState<boolean>(false);
  const [error, setError] = useState<string | null>(null);

  // Nạp lại dữ liệu biểu mẫu mỗi khi chuyển sang nhân viên khác
  useEffect(() => {
    if (employee) {
      setFullName(employee.fullName || '');
      setEmail(employee.email || '');
      setPhone(employee.phoneNumber || '');
      setDeptId(employee.departmentId || '');
      setIsActive(employee.isActive);
      setAvatarFile(null);
      setAvatarPreviewUrl(employee.avatarPresignedUrl || null);
      setError(null);
    }
  }, [employee]);

  // Giải phóng blob URL tạm trên trình duyệt khi đổi ảnh hoặc đóng modal để tránh rò rỉ RAM
  useEffect(() => {
    return () => {
      if (avatarPreviewUrl && avatarPreviewUrl.startsWith('blob:')) {
        URL.revokeObjectURL(avatarPreviewUrl);
      }
    };
  }, [avatarPreviewUrl]);

  // Đồng bộ trạng thái đóng/mở của thẻ native <dialog> theo prop isOpen
  useEffect(() => {
    const el = dialogRef.current;
    if (isOpen) {
      if (!el?.open) el?.showModal();
    } else {
      if (el?.open) el?.close();
    }
  }, [isOpen]);

  /**
   * Kiểm tra dữ liệu đầu vào, gửi PUT cập nhật hồ sơ hành chính lên Backend,
   * sau đó tải ảnh đại diện mới lên Cloudflare R2 (nếu người dùng có chọn tệp ảnh).
   */
  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!employee) return;

    if (!fullName.trim()) {
      setError('Họ và tên không được để trống.');
      return;
    }

    if (!deptId) {
      setError('Vui lòng chọn phòng ban.');
      return;
    }

    setIsSubmitting(true);
    setError(null);

    try {
      const payload: UpdateEmployeeInput = {
        fullName: fullName.trim(),
        email: email.trim().toLowerCase() || undefined,
        phoneNumber: phone.trim() || undefined,
        departmentId: deptId,
        isActive,
      };

      await updateEmployee(token, employee.id, payload);
      if (avatarFile) {
        await uploadEmployeeAvatar(token, employee.id, avatarFile);
      }
      onSuccess();
      onClose();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Lỗi khi cập nhật thông tin nhân viên');
    } finally {
      setIsSubmitting(false);
    }
  };

  if (!isOpen || !employee) return null;

  return (
    <dialog
      ref={dialogRef}
      className="app-dialog"
      aria-labelledby="edit-emp-title"
      onClose={onClose}
    >
      <div className="app-dialog-heading">
        <div>
          <p className="eyebrow">HỒ SƠ NHÂN SỰ</p>
          <h2 id="edit-emp-title">Chỉnh sửa thông tin nhân viên</h2>
          <p className="muted">Cập nhật họ tên, phòng ban, thông tin liên hệ và trạng thái hoạt động.</p>
        </div>
        <button
          type="button"
          className="button button-secondary app-dialog-close"
          onClick={onClose}
          aria-label="Đóng"
        >
          <Icon name="close" size={18} />
        </button>
      </div>

      <form onSubmit={handleSubmit} style={{ display: 'grid', gap: '16px' }}>
        {error && (
          <div className="alert alert-error">
            <Icon name="warning" size={18} />
            <span>{error}</span>
          </div>
        )}

        {/* Ảnh đại diện Cloudflare R2 */}
        <div className="field">
          <span style={{ fontWeight: 600, fontSize: '0.875rem', marginBottom: '6px', display: 'block' }}>
            Ảnh đại diện (Lưu trên Cloudflare R2)
          </span>
          <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
            <div
              style={{
                width: 54,
                height: 54,
                borderRadius: '50%',
                overflow: 'hidden',
                border: '1px solid var(--color-border)',
                background: 'var(--color-surface-subtle, #f1f5f9)',
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                flexShrink: 0,
              }}
            >
              {avatarPreviewUrl ? (
                <img
                  src={avatarPreviewUrl}
                  alt={employee.fullName}
                  style={{ width: '100%', height: '100%', objectFit: 'cover' }}
                />
              ) : (
                <span style={{ fontWeight: 700, color: 'var(--color-primary)' }}>
                  {employee.fullName.charAt(0).toUpperCase()}
                </span>
              )}
            </div>
            <div style={{ flex: 1 }}>
              <input
                type="file"
                accept="image/*"
                onChange={(e) => {
                  const file = e.target.files?.[0] || null;
                  setAvatarFile(file);
                  if (file) {
                    setAvatarPreviewUrl(URL.createObjectURL(file));
                  }
                }}
              />
              <small className="muted" style={{ display: 'block', marginTop: '4px', fontSize: '0.75rem' }}>
                Chọn ảnh mới để cập nhật ảnh đại diện trên Cloudflare R2.
              </small>
            </div>
          </div>
        </div>

        {/* Mã nhân viên (Readonly) */}
        <label className="field">
          <span>Mã nhân viên (Định danh hệ thống)</span>
          <input
            type="text"
            value={employee.employeeCode}
            disabled
            readOnly
            style={{ backgroundColor: 'var(--color-surface-subtle, #f3f4f6)', cursor: 'not-allowed' }}
          />
        </label>

        {/* Họ và tên */}
        <label className="field">
          <span>Họ và tên *</span>
          <input
            type="text"
            required
            placeholder="Ví dụ: Nguyễn Văn A"
            value={fullName}
            onChange={(e) => setFullName(e.target.value)}
          />
        </label>

        {/* Phòng ban */}
        <label className="field">
          <span>Phòng ban *</span>
          <select
            required
            value={deptId}
            onChange={(e) => setDeptId(e.target.value)}
          >
            <option value="">-- Chọn phòng ban --</option>
            {departments.map((d) => (
              <option key={d.id} value={d.id}>
                {d.departmentName} ({d.departmentCode})
              </option>
            ))}
          </select>
        </label>

        {/* Email & Số điện thoại */}
        <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: '12px' }}>
          <label className="field">
            <span>Email (Gmail nhận cảnh báo bàn làm việc)</span>
            <input
              type="email"
              placeholder="ten.nhanvien@gmail.com"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
            />
            <small style={{ color: 'var(--color-text-muted, #6b7280)', fontSize: '0.75rem', marginTop: '4px' }}>
              Hệ thống tự động gửi cảnh báo về địa chỉ Gmail này khi rời chỗ quá lâu hoặc có sự cố bàn làm việc.
            </small>
          </label>

          <label className="field">
            <span>Số điện thoại</span>
            <input
              type="tel"
              placeholder="0912345678"
              value={phone}
              onChange={(e) => setPhone(e.target.value)}
            />
          </label>
        </div>

        {/* Trạng thái hoạt động */}
        <div className="field">
          <span style={{ fontWeight: 600, fontSize: '0.875rem', marginBottom: '6px', display: 'block' }}>
            Trạng thái hoạt động
          </span>
          <div style={{ display: 'flex', gap: '16px', alignItems: 'center', marginTop: '4px' }}>
            <label style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', cursor: 'pointer' }}>
              <input
                type="radio"
                name="empStatus"
                checked={isActive}
                onChange={() => setIsActive(true)}
              />
              <span className="badge badge-success" style={{ fontWeight: 500 }}>
                Đang làm việc (Hoạt động)
              </span>
            </label>
            <label style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', cursor: 'pointer' }}>
              <input
                type="radio"
                name="empStatus"
                checked={!isActive}
                onChange={() => setIsActive(false)}
              />
              <span className="badge badge-danger" style={{ fontWeight: 500 }}>
                Ngưng hoạt động (Tạm khóa)
              </span>
            </label>
          </div>
          <p className="muted" style={{ fontSize: '0.75rem', marginTop: '6px' }}>
            * Nhân viên ngưng hoạt động sẽ không thể điểm danh tại cổng quét mặt và sơ đồ chỗ ngồi.
          </p>
        </div>

        <div className="app-dialog-actions" style={{ marginTop: '8px' }}>
          <button
            type="button"
            className="button button-secondary"
            onClick={onClose}
            disabled={isSubmitting}
          >
            Hủy bỏ
          </button>
          <button
            type="submit"
            className="button button-primary"
            disabled={isSubmitting}
          >
            {isSubmitting ? 'Đang lưu...' : 'Lưu thay đổi'}
          </button>
        </div>
      </form>
    </dialog>
  );
}
