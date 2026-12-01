import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Icon } from '../../components/common/Icon';
import type { Session } from '../../types/auth.types';
import type { BiometricVectorResponse, Department, Employee } from '../../types/biometrics.types';
import type { Seat } from '../../types/occupancy.types';
import {
  listDepartments,
  listEmployees,
  createDepartment,
  reactivateEmployee,
  listEmployeeSamples,
} from '../../services/biometricsService';
import { listSeats } from '../../services/occupancyService';
import { FaceEnrollmentModal } from '../../components/biometrics/FaceEnrollmentModal';
import { CreateEmployeeWithBiometricsModal } from '../../components/biometrics/CreateEmployeeWithBiometricsModal';
import { EditEmployeeModal } from '../../components/biometrics/EditEmployeeModal';
import { DeleteEmployeeConfirmModal } from '../../components/biometrics/DeleteEmployeeConfirmModal';
import { LiveGateCheckinCard } from '../../components/biometrics/LiveGateCheckinCard';
import './biometrics.css';

interface EmployeeDirectoryPageProps {
  session: Session;
}

export function EmployeeDirectoryPage({ session }: EmployeeDirectoryPageProps) {
  const [departments, setDepartments] = useState<Department[]>([]);
  const [employees, setEmployees] = useState<Employee[]>([]);
  const [seats, setSeats] = useState<Seat[]>([]);
  const [selectedDeptId, setSelectedDeptId] = useState<string>('');
  const [searchQuery, setSearchQuery] = useState<string>('');
  const [loading, setLoading] = useState<boolean>(true);
  const [error, setError] = useState<string | null>(null);

  // Active view tab: 'directory' (Đăng ký & Quản lý nhân viên) or 'gate_test' (Quét mặt Chấm công)
  const [activeTab, setActiveTab] = useState<'directory' | 'gate_test'>('directory');
  const [tabSlideDir, setTabSlideDir] = useState<'subtab-slide-right' | 'subtab-slide-left'>('subtab-slide-right');

  const handleTabChange = (nextTab: 'directory' | 'gate_test') => {
    if (nextTab === activeTab) return;
    setTabSlideDir(nextTab === 'gate_test' ? 'subtab-slide-right' : 'subtab-slide-left');
    setActiveTab(nextTab);
  };

  // Modals state
  const [showAddDeptModal, setShowAddDeptModal] = useState<boolean>(false);
  const [showAddEmpModal, setShowAddEmpModal] = useState<boolean>(false);
  const [enrollingEmployee, setEnrollingEmployee] = useState<Employee | null>(null);
  const [editingEmployee, setEditingEmployee] = useState<Employee | null>(null);
  const [deletingEmployee, setDeletingEmployee] = useState<Employee | null>(null);
  const [samplesEmployee, setSamplesEmployee] = useState<Employee | null>(null);
  const [employeeSamples, setEmployeeSamples] = useState<BiometricVectorResponse[]>([]);
  const [loadingSamples, setLoadingSamples] = useState<boolean>(false);
  const [samplesError, setSamplesError] = useState<string | null>(null);

  const addDeptDialogRef = useRef<HTMLDialogElement>(null);
  const samplesDialogRef = useRef<HTMLDialogElement>(null);

  // Add Department Form state
  const [newDeptCode, setNewDeptCode] = useState<string>('');
  const [newDeptName, setNewDeptName] = useState<string>('');
  const [newDeptDesc, setNewDeptDesc] = useState<string>('');
  const [isSubmittingDept, setIsSubmittingDept] = useState<boolean>(false);

  // Dialog open triggers
  useEffect(() => {
    const el = addDeptDialogRef.current;
    if (showAddDeptModal) {
      if (!el?.open) el?.showModal();
    } else {
      if (el?.open) el?.close();
    }
  }, [showAddDeptModal]);

  useEffect(() => {
    const el = samplesDialogRef.current;
    if (samplesEmployee) {
      if (!el?.open) el?.showModal();
    } else {
      if (el?.open) el?.close();
    }
  }, [samplesEmployee]);

  // Fetch initial data
  const fetchData = useCallback(
    async (signal?: AbortSignal) => {
      setLoading(true);
      setError(null);
      try {
        const [deptsData, empsData, seatsData] = await Promise.all([
          listDepartments(session.accessToken, signal).catch(() => [] as Department[]),
          listEmployees(session.accessToken, selectedDeptId || undefined, signal).catch(
            () => [] as Employee[]
          ),
          listSeats(session.accessToken, undefined, signal).catch(() => [] as Seat[]),
        ]);
        setDepartments(deptsData);
        setEmployees(empsData);
        setSeats(seatsData);
      } catch (err: unknown) {
        if (err instanceof DOMException && err.name === 'AbortError') return;
        const msg = err instanceof Error ? err.message : 'Lỗi khi tải danh sách nhân viên';
        setError(msg);
      } finally {
        setLoading(false);
      }
    },
    [session.accessToken, selectedDeptId]
  );

  useEffect(() => {
    const controller = new AbortController();
    void fetchData(controller.signal);
    return () => controller.abort();
  }, [fetchData]);

  // Filtered employees
  const filteredEmployees = useMemo(() => {
    const query = searchQuery.trim().toLowerCase();
    return employees.filter((emp) => {
      const matchDept = !selectedDeptId || emp.departmentId === selectedDeptId;
      const matchSearch =
        !query ||
        emp.fullName.toLowerCase().includes(query) ||
        emp.employeeCode.toLowerCase().includes(query) ||
        (emp.email && emp.email.toLowerCase().includes(query));
      return matchDept && matchSearch;
    });
  }, [employees, selectedDeptId, searchQuery]);

  // Handle Add Department
  const handleCreateDepartment = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newDeptCode || !newDeptName) return;

    setIsSubmittingDept(true);
    try {
      await createDepartment(session.accessToken, {
        departmentCode: newDeptCode.trim().toUpperCase(),
        departmentName: newDeptName.trim(),
        description: newDeptDesc.trim() || undefined,
      });
      setShowAddDeptModal(false);
      setNewDeptCode('');
      setNewDeptName('');
      setNewDeptDesc('');
      void fetchData();
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Không thể tạo phòng ban');
    } finally {
      setIsSubmittingDept(false);
    }
  };

  const seatByEmployeeId = useMemo(() => {
    const map = new Map<string, Seat>();
    for (const seat of seats) {
      if (seat.assignedEmployeeId && !map.has(seat.assignedEmployeeId)) {
        map.set(seat.assignedEmployeeId, seat);
      }
    }
    return map;
  }, [seats]);

  const handleOpenSamplesModal = async (emp: Employee) => {
    setSamplesEmployee(emp);
    setEmployeeSamples([]);
    setSamplesError(null);
    setLoadingSamples(true);
    try {
      const items = await listEmployeeSamples(session.accessToken, emp.id);
      setEmployeeSamples(items);
    } catch (err: unknown) {
      setSamplesError(err instanceof Error ? err.message : 'Không thể tải danh sách ảnh mẫu R2.');
    } finally {
      setLoadingSamples(false);
    }
  };

  // Handle Quick Reactivate Employee
  const handleQuickReactivate = async (emp: Employee) => {
    try {
      await reactivateEmployee(session.accessToken, emp.id);
      void fetchData();
    } catch (err: unknown) {
      alert(err instanceof Error ? err.message : 'Lỗi khi kích hoạt lại nhân viên');
    }
  };

  return (
    <div className="biometrics-page">
      {/* Page Header */}
      <header className="page-heading">
        <div>
          <p className="eyebrow">SINH TRẮC HỌC & NHÂN SỰ</p>
          <h1>Quản lý Sinh trắc & Chấm công</h1>
          <p className="muted">
            Bao gồm 2 phân hệ cốt lõi: Đăng ký nhân viên tích hợp quét khuôn mặt AI lưu vào CSDL, và Cổng quét mặt chấm công trực tiếp.
          </p>
        </div>

        <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap' }}>
          <button
            type="button"
            className="button button-secondary"
            onClick={() => setShowAddDeptModal(true)}
          >
            <Icon name="office" size={17} /> Thêm phòng ban
          </button>
          <button
            type="button"
            className="button button-primary"
            onClick={() => setShowAddEmpModal(true)}
          >
            <Icon name="userPlus" size={17} /> Đăng ký nhân viên (Quét mặt AI)
          </button>
        </div>
      </header>

      {/* Tabs navigation: Rõ ràng 2 phần Đăng ký nhân viên & Quét mặt Chấm công */}
      <div className="subnav-tabs">
        <button
          type="button"
          className={`subnav-tab ${activeTab === 'directory' ? 'active' : ''}`}
          onClick={() => handleTabChange('directory')}
        >
          <Icon name="users" size={18} /> 1. Đăng ký & Danh bạ nhân viên ({filteredEmployees.length})
        </button>
        <button
          type="button"
          className={`subnav-tab ${activeTab === 'gate_test' ? 'active' : ''}`}
          onClick={() => handleTabChange('gate_test')}
        >
          <Icon name="camera" size={18} /> 2. Quét mặt Chấm công (Camera Kiosk)
        </button>
      </div>

      {/* Nội dung Tab có hiệu ứng chuyển cảnh theo hướng */}
      <div key={`${activeTab}-${selectedDeptId}`} className={`subtab-stage ${tabSlideDir}`}>
        {activeTab === 'gate_test' ? (
          <LiveGateCheckinCard />
        ) : (
          <>
            {/* Filters Bar */}
            <div className="panel biometrics-filter-toolbar">
              <label className="field" style={{ minWidth: '220px' }}>
                <span className="field-caption">PHÒNG BAN</span>
                <select
                  value={selectedDeptId}
                  onChange={(e) => setSelectedDeptId(e.target.value)}
                >
                  <option value="">Tất cả phòng ban ({departments.length})</option>
                  {departments.map((dept) => (
                    <option key={dept.id} value={dept.id}>
                      {dept.departmentName} ({dept.departmentCode})
                    </option>
                  ))}
                </select>
              </label>

              <label className="field" style={{ flex: 1, minWidth: '260px' }}>
                <span className="field-caption">TÌM KIẾM NHÂN VIÊN</span>
                <input
                  type="search"
                  placeholder="Nhập tên, mã nhân viên, email..."
                  value={searchQuery}
                  onChange={(e) => setSearchQuery(e.target.value)}
                />
              </label>

              <button
                type="button"
                className="button button-secondary"
                onClick={() => void fetchData()}
                title="Tải lại danh sách"
              >
                <Icon name="refresh" size={16} /> Làm mới
              </button>
            </div>

            {/* Error Banner */}
            {error && (
              <div className="alert alert-error" style={{ marginBottom: '16px' }}>
                <Icon name="warning" size={18} />
                <span>{error}</span>
              </div>
            )}

            {/* Table Container */}
            <div className="panel" style={{ padding: 0, overflow: 'hidden' }}>
              <div className="table-wrap">
                {loading ? (
                  <div className="empty-state">
                    <p>Đang tải dữ liệu nhân viên...</p>
                  </div>
                ) : filteredEmployees.length === 0 ? (
                  <div className="empty-state">
                    <Icon name="users" size={48} style={{ opacity: 0.4, margin: '0 auto 8px' }} />
                    <p>Không tìm thấy nhân viên nào phù hợp tiêu chí lọc.</p>
                  </div>
                ) : (
                  <table>
                    <thead>
                      <tr>
                        <th>Mã NV</th>
                        <th>Họ và tên</th>
                        <th>Phòng ban</th>
                        <th>Vị trí bàn</th>
                        <th>Liên hệ</th>
                        <th>Dữ liệu Sinh trắc khuôn mặt</th>
                        <th>Trạng thái</th>
                        <th style={{ textAlign: 'right' }}>Thao tác</th>
                      </tr>
                    </thead>
                    <tbody>
                      {filteredEmployees.map((emp) => {
                        const deptObj = departments.find((d) => d.id === emp.departmentId);
                        const deptDisplay = deptObj
                          ? `${deptObj.departmentName} (${deptObj.departmentCode})`
                          : emp.departmentCode || '---';
                        const vectorCount = emp.registeredVectorCount || 0;
                        const assignedSeat = seatByEmployeeId.get(emp.id);

                        return (
                          <tr key={emp.id}>
                            <td>
                              <strong>{emp.employeeCode}</strong>
                            </td>
                            <td>
                              <div className="emp-name-cell">
                                <span className="emp-avatar" style={{ overflow: 'hidden' }}>
                                  {emp.avatarPresignedUrl ? (
                                    <img
                                      src={emp.avatarPresignedUrl}
                                      alt={emp.fullName}
                                      style={{ width: '100%', height: '100%', objectFit: 'cover' }}
                                    />
                                  ) : (
                                    emp.fullName.charAt(0).toUpperCase()
                                  )}
                                </span>
                                <span style={{ fontWeight: 600 }}>{emp.fullName}</span>
                              </div>
                            </td>
                            <td>{deptDisplay}</td>
                            <td>
                              {assignedSeat ? (
                                <a
                                  href={`#/occupancy/seat-map?seat=${encodeURIComponent(assignedSeat.seatCode)}`}
                                  className="badge"
                                  style={{
                                    textDecoration: 'none',
                                    background: 'rgba(37, 99, 235, 0.1)',
                                    color: 'var(--color-primary)',
                                    fontWeight: 600,
                                  }}
                                  title={`Mở camera và định vị bàn ${assignedSeat.seatCode} (${assignedSeat.seatName})`}
                                >
                                  📍 {assignedSeat.seatCode}
                                </a>
                              ) : (
                                <span className="muted" style={{ fontSize: '0.8125rem' }}>Chưa gán</span>
                              )}
                            </td>
                            <td>
                              <div style={{ fontSize: '0.875rem' }}>{emp.email || '---'}</div>
                              {emp.phoneNumber && (
                                <div className="muted" style={{ fontSize: '0.75rem' }}>{emp.phoneNumber}</div>
                              )}
                            </td>
                            <td>
                              {vectorCount > 0 ? (
                                <div style={{ display: 'inline-flex', alignItems: 'center', gap: '6px', flexWrap: 'wrap' }}>
                                  <span className="badge badge-success">
                                    <Icon name="check" size={14} /> {vectorCount} góc đã lưu
                                  </span>
                                  <button
                                    type="button"
                                    className="button button-secondary"
                                    style={{ minHeight: '26px', padding: '2px 8px', fontSize: '0.75rem' }}
                                    onClick={() => void handleOpenSamplesModal(emp)}
                                    title="Xem các ảnh mẫu đã lưu trên Cloudflare R2"
                                  >
                                    Xem ảnh R2
                                  </button>
                                </div>
                              ) : (
                                <span className="badge badge-warning">Chưa nạp khuôn mặt</span>
                              )}
                            </td>
                            <td>
                              <span
                                className={`badge ${
                                  emp.isActive ? 'badge-success' : 'badge-danger'
                                }`}
                              >
                                {emp.isActive ? 'Đang làm việc' : 'Ngưng hoạt động'}
                              </span>
                            </td>
                            <td style={{ textAlign: 'right' }}>
                              <div style={{ display: 'inline-flex', gap: '6px', alignItems: 'center' }}>
                                {/* Nút Sửa thông tin */}
                                <button
                                  type="button"
                                  className="button button-secondary"
                                  style={{ minHeight: '32px', padding: '4px 8px', fontSize: '0.8125rem' }}
                                  onClick={() => setEditingEmployee(emp)}
                                  title="Chỉnh sửa thông tin nhân viên"
                                >
                                  <Icon name="edit" size={14} /> Sửa
                                </button>

                                {/* Nút Quét thêm góc */}
                                <button
                                  type="button"
                                  className="button button-secondary"
                                  style={{ minHeight: '32px', padding: '4px 8px', fontSize: '0.8125rem' }}
                                  onClick={() => setEnrollingEmployee(emp)}
                                  title="Quét thêm góc mặt (Chính diện / Trái / Phải)"
                                >
                                  <Icon name="camera" size={14} /> Quét mặt
                                </button>

                                {/* Hành động trạng thái & xóa */}
                                {emp.isActive ? (
                                  <button
                                    type="button"
                                    className="button button-secondary"
                                    style={{
                                      minHeight: '32px',
                                      padding: '4px 8px',
                                      color: 'var(--status-danger-text)',
                                    }}
                                    onClick={() => setDeletingEmployee(emp)}
                                    title="Ngưng hoạt động hoặc xóa vĩnh viễn"
                                  >
                                    <Icon name="trash" size={14} />
                                  </button>
                                ) : (
                                  <>
                                    <button
                                      type="button"
                                      className="button button-secondary"
                                      style={{
                                        minHeight: '32px',
                                        padding: '4px 8px',
                                        color: 'var(--status-success-text, #10b981)',
                                        borderColor: 'rgba(16, 185, 129, 0.4)',
                                      }}
                                      onClick={() => void handleQuickReactivate(emp)}
                                      title="Kích hoạt lại nhân viên"
                                    >
                                      <Icon name="check" size={14} /> Kích hoạt lại
                                    </button>
                                    <button
                                      type="button"
                                      className="button button-secondary"
                                      style={{
                                        minHeight: '32px',
                                        padding: '4px 8px',
                                        color: 'var(--status-danger-text)',
                                      }}
                                      onClick={() => setDeletingEmployee(emp)}
                                      title="Xóa vĩnh viễn khỏi CSDL"
                                    >
                                      <Icon name="trash" size={14} />
                                    </button>
                                  </>
                                )}
                              </div>
                            </td>
                          </tr>
                        );
                      })}
                    </tbody>
                  </table>
                )}
              </div>
            </div>
          </>
        )}
      </div>

      {/* Modal Đăng ký nhân viên 2 bước (Thông tin + Quét mặt AI lưu DB) */}
      <CreateEmployeeWithBiometricsModal
        isOpen={showAddEmpModal}
        onClose={() => setShowAddEmpModal(false)}
        token={session.accessToken}
        departments={departments}
        onSuccess={() => void fetchData()}
      />

      {/* Modal Quét thêm góc mặt cho nhân viên đã có */}
      {enrollingEmployee && (
        <FaceEnrollmentModal
          isOpen={Boolean(enrollingEmployee)}
          onClose={() => setEnrollingEmployee(null)}
          employee={enrollingEmployee}
          token={session.accessToken}
          onSuccess={() => void fetchData()}
        />
      )}

      {/* Modal Chỉnh sửa thông tin nhân viên */}
      {editingEmployee && (
        <EditEmployeeModal
          isOpen={Boolean(editingEmployee)}
          onClose={() => setEditingEmployee(null)}
          employee={editingEmployee}
          departments={departments}
          token={session.accessToken}
          onSuccess={() => void fetchData()}
        />
      )}

      {/* Modal Xác nhận ngưng hoạt động / Xóa vĩnh viễn nhân viên */}
      {deletingEmployee && (
        <DeleteEmployeeConfirmModal
          isOpen={Boolean(deletingEmployee)}
          onClose={() => setDeletingEmployee(null)}
          employee={deletingEmployee}
          token={session.accessToken}
          onSuccess={() => void fetchData()}
        />
      )}

      {/* Add Department Modal */}
      <dialog
        ref={addDeptDialogRef}
        className="app-dialog"
        onClose={() => setShowAddDeptModal(false)}
      >
        <div className="app-dialog-heading">
          <div>
            <p className="eyebrow">CƠ CẤU TỔ CHỨC</p>
            <h2>Thêm phòng ban mới</h2>
            <p className="muted">Tạo mới đơn vị quản trị và phân quyền phòng ban.</p>
          </div>
          <button
            type="button"
            className="button button-secondary app-dialog-close"
            onClick={() => setShowAddDeptModal(false)}
          >
            <Icon name="close" size={18} />
          </button>
        </div>

        <form onSubmit={handleCreateDepartment}>
          <div style={{ display: 'grid', gap: '14px' }}>
            <label className="field">
              <span>Mã phòng ban *</span>
              <input
                type="text"
                required
                placeholder="VD: IT, HR, MKT"
                value={newDeptCode}
                onChange={(e) => setNewDeptCode(e.target.value)}
              />
            </label>
            <label className="field">
              <span>Tên phòng ban *</span>
              <input
                type="text"
                required
                placeholder="VD: Phòng Công nghệ Thông tin"
                value={newDeptName}
                onChange={(e) => setNewDeptName(e.target.value)}
              />
            </label>
            <label className="field">
              <span>Mô tả</span>
              <textarea
                placeholder="Ghi chú về chức năng của phòng ban..."
                value={newDeptDesc}
                onChange={(e) => setNewDeptDesc(e.target.value)}
                rows={2}
              />
            </label>
          </div>
          <div className="app-dialog-actions">
            <button
              type="button"
              className="button button-secondary"
              onClick={() => setShowAddDeptModal(false)}
            >
              Hủy
            </button>
            <button
              type="submit"
              className="button button-primary"
              disabled={isSubmittingDept}
            >
              {isSubmittingDept ? 'Đang lưu...' : 'Tạo phòng ban'}
            </button>
          </div>
        </form>
      </dialog>

      {/* Modal Thư viện ảnh mẫu khuôn mặt Cloudflare R2 */}
      <dialog
        ref={samplesDialogRef}
        className="app-dialog app-dialog-lg"
        onClose={() => setSamplesEmployee(null)}
      >
        <div className="app-dialog-heading">
          <div>
            <p className="eyebrow">LƯU TRỮ CLOUDFLARE R2</p>
            <h2>
              Ảnh mẫu khuôn mặt: {samplesEmployee?.fullName} ({samplesEmployee?.employeeCode})
            </h2>
            <p className="muted">
              Danh sách các ảnh mẫu sinh trắc học đã lưu trên Cloudflare R2 kèm góc mặt và điểm chất lượng.
            </p>
          </div>
          <button
            type="button"
            className="button button-secondary app-dialog-close"
            onClick={() => setSamplesEmployee(null)}
          >
            <Icon name="close" size={18} />
          </button>
        </div>

        <div style={{ display: 'grid', gap: '14px' }}>
          {loadingSamples ? (
            <div className="empty-state" style={{ padding: '24px' }}>
              <p className="muted">Đang tải ảnh mẫu từ Cloudflare R2...</p>
            </div>
          ) : samplesError ? (
            <div className="alert alert-error">
              <Icon name="warning" size={18} />
              <span>{samplesError}</span>
            </div>
          ) : employeeSamples.length === 0 ? (
            <div className="empty-state" style={{ padding: '24px' }}>
              <p className="muted">Nhân viên chưa có ảnh mẫu khuôn mặt nào trong hệ thống.</p>
            </div>
          ) : (
            <div
              style={{
                display: 'grid',
                gridTemplateColumns: 'repeat(auto-fill, minmax(190px, 1fr))',
                gap: '12px',
              }}
            >
              {employeeSamples.map((sample) => (
                <div
                  key={sample.id}
                  style={{
                    border: '1px solid var(--color-border)',
                    borderRadius: '10px',
                    overflow: 'hidden',
                    background: 'var(--color-surface)',
                    display: 'flex',
                    flexDirection: 'column',
                  }}
                >
                  <div
                    style={{
                      height: 160,
                      background: '#0f172a',
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'center',
                    }}
                  >
                    {sample.sampleImagePresignedUrl ? (
                      <img
                        src={sample.sampleImagePresignedUrl}
                        alt={sample.poseLabel}
                        style={{ width: '100%', height: '100%', objectFit: 'cover' }}
                      />
                    ) : (
                      <span className="muted" style={{ fontSize: '0.75rem' }}>
                        Không có URL ảnh R2
                      </span>
                    )}
                  </div>
                  <div style={{ padding: '10px', fontSize: '0.8rem', display: 'grid', gap: '4px' }}>
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                      <strong>Góc: {sample.poseLabel}</strong>
                      <span className="badge badge-success">{sample.vectorDimension}D</span>
                    </div>
                    <div className="muted">Chất lượng: {Math.round(sample.qualityScore)}</div>
                    <div className="muted" style={{ fontSize: '0.72rem' }}>
                      {new Date(sample.createdAt).toLocaleString('vi-VN')}
                    </div>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>

        <div className="app-dialog-actions" style={{ marginTop: '14px' }}>
          <button
            type="button"
            className="button button-secondary"
            onClick={() => setSamplesEmployee(null)}
          >
            Đóng
          </button>
        </div>
      </dialog>
    </div>
  );
}
