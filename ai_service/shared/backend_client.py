"""
Bộ cầu nối giao tiếp HTTP/REST giữa Python AI Service và Backend .NET 10 (Modular Monolith):
1. Kéo cấu hình đa giác vùng ảo từ Backend: GET /api/v1/occupancy/cameras/{cameraCode}/zones
2. Đẩy đồng bộ trạng thái chỗ ngồi (FSM State-Sync): POST /api/v1/occupancy/state-sync
3. Định danh khuôn mặt 1:N & Chấm công tự động:
   - POST /api/v1/biometrics/identify
   - POST /api/v1/attendance/check
4. Báo cáo sự cố an ninh ngoài giờ / Giả mạo sinh trắc học:
   - POST /api/v1/security/incidents
"""

import json
import time
import uuid
import threading
import urllib.request
import urllib.error
from datetime import datetime, timezone
from typing import List, Dict, Any, Optional

from .config import settings, SeatBox


class BackendHttpError(RuntimeError):
    """Lỗi HTTP từ Backend .NET có kèm status_code, error_code và error_message."""

    def __init__(
        self,
        status_code: int,
        message: str,
        error_code: Optional[str] = None,
        error_message: Optional[str] = None
    ):
        super().__init__(message)
        self.status_code = status_code
        self.error_code = error_code
        self.error_message = error_message


class BackendSyncClient:
    """
    Client giao tiếp bất đồng bộ & đồng bộ với SmartOffice.WebApi (.NET 10).
    Sử dụng urllib chuẩn của Python để không phụ thuộc cứng vào thư viện ngoài,
    kèm cơ chế gửi ngầm (Background Worker) không làm nghẽn luồng Video 30 FPS.
    """

    def __init__(
        self,
        base_api_url: Optional[str] = None,
        timeout_sec: float = 10.0,
        sync_interval_sec: Optional[float] = None
    ):
        raw_url = base_api_url or settings.backend_api_url
        self.base_api_url = raw_url.rstrip("/")
        self.timeout_sec = timeout_sec
        self.sync_interval_sec = (
            sync_interval_sec if sync_interval_sec is not None else settings.occupancy.state_sync_interval_sec
        )

        self._lock = threading.Lock()
        self._last_sync_timestamp = 0.0
        self._is_syncing = False
        self._ng_cache_ts = 0.0
        self._ng_cache_status: Optional[Dict[str, Any]] = None
        self.last_sync_response: Optional[Dict[str, Any]] = None
        self.last_sync_error: Optional[str] = None

    def _request_json(
        self,
        method: str,
        relative_path: str,
        payload: Optional[Dict[str, Any]] = None
    ) -> Dict[str, Any]:
        url = f"{self.base_api_url}/{relative_path.lstrip('/')}"
        headers = {
            "Accept": "application/json",
            "Content-Type": "application/json; charset=utf-8",
            "User-Agent": "SmartOffice-AIService/1.0"
        }

        data = None
        if payload is not None:
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")

        req = urllib.request.Request(url=url, data=data, headers=headers, method=method.upper())
        try:
            with urllib.request.urlopen(req, timeout=self.timeout_sec) as resp:
                raw_body = resp.read().decode("utf-8")
                if not raw_body:
                    return {"success": True, "status_code": resp.status}
                parsed = json.loads(raw_body)
                if isinstance(parsed, dict):
                    return parsed
                return {"data": parsed}
        except urllib.error.HTTPError as http_err:
            err_body = ""
            error_code = None
            error_message = None
            try:
                err_body = http_err.read().decode("utf-8")
                if err_body:
                    parsed_err = json.loads(err_body)
                    if isinstance(parsed_err, dict):
                        error_code = parsed_err.get("code")
                        error_message = parsed_err.get("message")
            except Exception:
                pass
            raise BackendHttpError(
                status_code=http_err.code,
                message=f"HTTP {http_err.code} từ Backend ({url}): {err_body or http_err.reason}",
                error_code=error_code,
                error_message=error_message
            )
        except urllib.error.URLError as url_err:
            raise RuntimeError(f"Không thể kết nối tới Backend ({url}): {url_err.reason}")

    def _upload_multipart_file(
        self,
        relative_path: str,
        file_bytes: bytes,
        filename: str = "snapshot.jpg",
        content_type: str = "image/jpeg"
    ) -> Dict[str, Any]:
        url = f"{self.base_api_url}/{relative_path.lstrip('/')}"
        boundary = f"----SmartOfficeBoundary{uuid.uuid4().hex}"
        body = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{filename}"\r\n'
            f"Content-Type: {content_type}\r\n\r\n"
        ).encode("utf-8") + file_bytes + f"\r\n--{boundary}--\r\n".encode("utf-8")

        headers = {
            "Accept": "application/json",
            "Content-Type": f"multipart/form-data; boundary={boundary}",
            "User-Agent": "SmartOffice-AIService/1.0"
        }

        req = urllib.request.Request(url=url, data=body, headers=headers, method="POST")
        with urllib.request.urlopen(req, timeout=max(self.timeout_sec, 10.0)) as resp:
            raw_body = resp.read().decode("utf-8")
            if not raw_body:
                return {"success": True, "status_code": resp.status}
            parsed = json.loads(raw_body)
            return parsed if isinstance(parsed, dict) else {"data": parsed}

    # =========================================================================
    # 1. MODULE OCCUPANCY: Kéo cấu hình đa giác vùng bàn & Đẩy State-Sync
    # =========================================================================

    def fetch_camera_zones(self, camera_code: Optional[str] = None) -> List[SeatBox]:
        """
        Gọi GET /api/v1/occupancy/cameras/{cameraCode}/zones từ Backend .NET
        và chuyển đổi thành danh sách SeatBox chuẩn hóa [0.0, 1.0] cho OccupancyPipeline.
        """
        cam_code = (camera_code or settings.occupancy.default_camera_code).strip().upper()
        resp = self._request_json("GET", f"occupancy/cameras/{cam_code}/zones")
        zones = resp.get("zones") or []

        seats: List[SeatBox] = []
        for z in zones:
            seat_code = z.get("seatCode") or z.get("seat_code")
            seat_name = z.get("seatName") or z.get("seat_name") or seat_code
            assigned_emp_id = z.get("assignedEmployeeId")
            poly_points = z.get("polygonPoints") or []

            normalized_poly = []
            xs, ys = [], []
            for pt in poly_points:
                px = float(pt.get("x", 0.0))
                py = float(pt.get("y", 0.0))
                normalized_poly.append((px, py))
                xs.append(px)
                ys.append(py)

            if xs and ys:
                norm_box = [min(xs), min(ys), max(xs), max(ys)]
            else:
                norm_box = [0.1, 0.1, 0.5, 0.5]

            seats.append(SeatBox(
                seat_id=seat_code,
                seat_name=seat_name,
                normalized_box=norm_box,
                polygon_points=normalized_poly if len(normalized_poly) >= 3 else None,
                assigned_employee_id=str(assigned_emp_id) if assigned_emp_id else None
            ))

        return seats

    @staticmethod
    def build_state_sync_payload(
        camera_code: str,
        frame_sequence: int,
        seat_statuses: List[Dict[str, Any]],
        captured_at_utc: Optional[str] = None,
        prolonged_absence_threshold_seconds: Optional[int] = None,
        snapshot_base64: Optional[str] = None
    ) -> Dict[str, Any]:
        """
        Chuyển đổi kết quả từ OccupancyPipeline.process_frame() sang đúng hợp đồng JSON
        của POST /api/v1/occupancy/state-sync trên Backend .NET 10.
        """
        timestamp_str = captured_at_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        observations = []

        for s in seat_statuses:
            head = s.get("occupant_head")
            confidence = 0.0
            if head is not None and hasattr(head, "confidence"):
                confidence = float(head.confidence)
            elif isinstance(head, dict) and "confidence" in head:
                confidence = float(head["confidence"])
            elif s.get("has_occupant"):
                confidence = 0.90

            observations.append({
                "seatCode": s["seat_id"],
                "isOccupied": bool(s.get("has_occupant", False)),
                "unoccupiedContinuousFrames": int(s.get("consecutive_absent_frames", 0)),
                "unoccupiedContinuousSeconds": int(round(float(s.get("away_duration_sec", 0.0)))),
                "detectedEmployeeId": s.get("detected_employee_id"),
                "detectionConfidence": round(confidence, 4)
            })

        payload: Dict[str, Any] = {
            "cameraCode": camera_code.strip().upper(),
            "capturedAtUtc": timestamp_str,
            "frameSequence": int(frame_sequence),
            "observations": observations
        }
        if prolonged_absence_threshold_seconds is not None:
            payload["prolongedAbsenceThresholdSeconds"] = int(prolonged_absence_threshold_seconds)
        if snapshot_base64:
            payload["snapshotBase64"] = snapshot_base64
        return payload

    def sync_occupancy_state(
        self,
        camera_code: str,
        frame_sequence: int,
        seat_statuses: List[Dict[str, Any]],
        captured_at_utc: Optional[str] = None,
        prolonged_absence_threshold_seconds: Optional[int] = None,
        snapshot_base64: Optional[str] = None
    ) -> Dict[str, Any]:
        """Gửi đồng bộ trạng thái chỗ ngồi sang POST /api/v1/occupancy/state-sync."""
        payload = self.build_state_sync_payload(
            camera_code=camera_code,
            frame_sequence=frame_sequence,
            seat_statuses=seat_statuses,
            captured_at_utc=captured_at_utc,
            prolonged_absence_threshold_seconds=prolonged_absence_threshold_seconds,
            snapshot_base64=snapshot_base64
        )
        result = self._request_json("POST", "occupancy/state-sync", payload)
        with self._lock:
            self.last_sync_response = result
            self.last_sync_error = None
        return result

    def submit_occupancy_state_async(
        self,
        camera_code: str,
        frame_sequence: int,
        seat_statuses: List[Dict[str, Any]],
        prolonged_absence_threshold_seconds: Optional[int] = None,
        snapshot_base64: Optional[str] = None,
        force_immediate: bool = False
    ) -> bool:
        """
        Đẩy dữ liệu state-sync sang Backend trong một luồng ngầm (non-blocking)
        theo chu kỳ `sync_interval_sec` để giữ nguyên tốc độ 30 FPS cho luồng Video.
        Nếu `force_immediate=True` (khi có cảnh báo), bỏ qua rate limit để đồng bộ ngay.
        """
        now = time.time()
        with self._lock:
            if not force_immediate:
                if self._is_syncing or (now - self._last_sync_timestamp < self.sync_interval_sec):
                    return False
            self._is_syncing = True
            self._last_sync_timestamp = now

        snapshot_statuses = list(seat_statuses)

        def _worker():
            try:
                self.sync_occupancy_state(
                    camera_code=camera_code,
                    frame_sequence=frame_sequence,
                    seat_statuses=snapshot_statuses,
                    prolonged_absence_threshold_seconds=prolonged_absence_threshold_seconds,
                    snapshot_base64=snapshot_base64
                )
            except Exception as exc:
                with self._lock:
                    self.last_sync_error = str(exc)
            finally:
                with self._lock:
                    self._is_syncing = False

        threading.Thread(target=_worker, daemon=True).start()
        return True

    # =========================================================================
    # 2. MODULE BIOMETRICS & ATTENDANCE: Nhận diện 1:N & Chấm công tự động
    # =========================================================================

    def identify_employee_on_backend(
        self,
        embedding: List[float],
        threshold: float = 0.65
    ) -> Dict[str, Any]:
        """Gọi POST /api/v1/biometrics/identify trên Backend .NET."""
        vec = [float(x) for x in embedding]
        payload = {
            "queryVector": vec,
            "embedding": vec,
            "threshold": float(threshold)
        }
        return self._request_json("POST", "biometrics/identify", payload)

    @staticmethod
    def _resolve_camera_guid(camera_id: Optional[str]) -> str:
        if camera_id:
            try:
                return str(uuid.UUID(str(camera_id).strip()))
            except ValueError:
                pass
        return settings.face.default_gate_camera_id

    def check_in_out_on_backend(
        self,
        employee_id: str,
        match_confidence: float,
        gate_camera_id: Optional[str] = None,
        snapshot_object_key: Optional[str] = None
    ) -> Dict[str, Any]:
        """Gọi POST /api/v1/attendance/check trên Backend .NET."""
        import uuid
        valid_camera_guid = None
        if gate_camera_id:
            try:
                valid_camera_guid = str(uuid.UUID(str(gate_camera_id)))
            except (ValueError, AttributeError):
                valid_camera_guid = None

        payload = {
            "employeeId": str(employee_id),
            "gateCameraId": valid_camera_guid,
            "matchConfidence": float(match_confidence),
            "snapshotObjectKey": snapshot_object_key
        }
        return self._request_json("POST", "attendance/check", payload)

    def upload_attendance_snapshot(
        self,
        attendance_log_id: str,
        image_bytes: bytes,
        filename: str = "checkin.jpg"
    ) -> Dict[str, Any]:
        """Gọi POST /api/v1/attendance/logs/{id}/snapshot để đẩy ảnh chấm công lên R2/S3."""
        return self._upload_multipart_file(
            f"attendance/logs/{attendance_log_id}/snapshot",
            image_bytes,
            filename=filename,
            content_type="image/jpeg"
        )

    def upload_attendance_snapshot_async(
        self,
        attendance_log_id: str,
        image_bytes: bytes,
        filename: str = "checkin.jpg"
    ) -> None:
        """Đẩy ảnh chấm công lên R2/S3 ở luồng ngầm (Background Thread) để không làm chậm phản hồi Kiosk."""
        def _worker():
            try:
                self.upload_attendance_snapshot(attendance_log_id, image_bytes, filename)
            except Exception as exc:
                self.last_sync_error = f"Upload attendance snapshot failed: {exc}"

        threading.Thread(target=_worker, daemon=True).start()

    # =========================================================================
    # 3. MODULE SECURITY: Báo cáo sự cố trực đêm & Giả mạo sinh trắc học
    # =========================================================================

    def get_night_guard_status(
        self,
        check_time_utc: Optional[str] = None,
        cache_ttl_sec: float = 30.0
    ) -> Dict[str, Any]:
        """Gọi GET /api/v1/security/night-guard/status (kèm cache TTL 30s cho luồng video)."""
        now = time.time()
        if check_time_utc is None:
            with self._lock:
                if (
                    self._ng_cache_status is not None
                    and (now - self._ng_cache_ts) < cache_ttl_sec
                ):
                    return self._ng_cache_status

        path = "security/night-guard/status"
        if check_time_utc:
            from urllib.parse import quote
            path = f"{path}?checkTimeUtc={quote(check_time_utc)}"

        result = self._request_json("GET", path)
        if check_time_utc is None:
            with self._lock:
                self._ng_cache_status = result
                self._ng_cache_ts = time.time()
        return result

    def report_security_incident(
        self,
        camera_id: Optional[str] = None,
        department_id: Optional[str] = None,
        detected_employee_id: Optional[str] = None,
        is_spoofing_attempt: bool = False,
        incident_type: Optional[str] = None,
        seat_code: Optional[str] = None,
        severity: Optional[str] = None,
        snapshot_object_key: Optional[str] = None,
        video_clip_object_key: Optional[str] = None,
        detected_at_utc: Optional[str] = None
    ) -> Dict[str, Any]:
        """Gọi POST /api/v1/security/incidents trên Backend .NET."""
        import uuid
        cam_id_str = camera_id or settings.face.default_gate_camera_id
        try:
            valid_cam_guid = str(uuid.UUID(str(cam_id_str)))
        except (ValueError, AttributeError):
            valid_cam_guid = str(uuid.uuid5(uuid.NAMESPACE_DNS, str(cam_id_str)))

        valid_dept_guid = None
        if department_id:
            try:
                valid_dept_guid = str(uuid.UUID(str(department_id)))
            except (ValueError, AttributeError):
                valid_dept_guid = None

        valid_emp_guid = None
        if detected_employee_id:
            try:
                valid_emp_guid = str(uuid.UUID(str(detected_employee_id)))
            except (ValueError, AttributeError):
                valid_emp_guid = None

        payload = {
            "cameraId": valid_cam_guid,
            "departmentId": valid_dept_guid,
            "detectedEmployeeId": valid_emp_guid,
            "isSpoofingAttempt": bool(is_spoofing_attempt),
            "incidentType": incident_type,
            "seatCode": seat_code,
            "severity": severity,
            "snapshotObjectKey": snapshot_object_key,
            "videoClipObjectKey": video_clip_object_key,
            "detectedAtUtc": detected_at_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        }
        return self._request_json("POST", "security/incidents", payload)

    def upload_security_incident_evidence(
        self,
        incident_id: str,
        file_bytes: bytes,
        evidence_type: str = "SNAPSHOT"
    ) -> Dict[str, Any]:
        """Gọi POST /api/v1/security/incidents/{id}/evidence để đẩy bằng chứng sự cố lên R2/S3."""
        is_video = evidence_type.upper() == "VIDEO_CLIP"
        return self._upload_multipart_file(
            f"security/incidents/{incident_id}/evidence?evidenceType={evidence_type}",
            file_bytes,
            filename="clip10s.mp4" if is_video else "incident_snapshot.jpg",
            content_type="video/mp4" if is_video else "image/jpeg"
        )

    def upload_incident_evidence(
        self,
        incident_id: str,
        image_bytes: bytes,
        evidence_type: str = "SNAPSHOT",
        content_type: str = "image/jpeg"
    ) -> Dict[str, Any]:
        """Tải tệp ảnh hiện trường lên POST /api/v1/security/incidents/{id}/evidence"""
        return self.upload_security_incident_evidence(incident_id, image_bytes, evidence_type)

    def upload_security_incident_evidence_async(
        self,
        incident_id: str,
        file_bytes: bytes,
        evidence_type: str = "SNAPSHOT"
    ) -> None:
        """Đẩy bằng chứng sự cố an ninh lên R2/S3 ở luồng ngầm."""
        def _worker():
            try:
                self.upload_security_incident_evidence(incident_id, file_bytes, evidence_type)
            except Exception as exc:
                self.last_sync_error = f"Upload incident evidence failed: {exc}"

        threading.Thread(target=_worker, daemon=True).start()

