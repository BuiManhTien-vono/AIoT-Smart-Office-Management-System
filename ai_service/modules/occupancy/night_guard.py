"""
Máy quét chế độ Trực đêm (Night Guard Mode - FR-SEC-01..03):
- Hỏi Backend trạng thái Night Guard (19:00-06:30 UTC+7, cuối tuần, ngày lễ).
- Khi đang bật Night Guard và camera trong nhà phát hiện có người (kể cả ngoài vùng bàn làm việc):
  + Chạy nhận diện khuôn mặt 1:N để xác định danh tính (hoặc UNKNOWN nếu là người lạ).
  + Gửi sự cố về Backend (POST /api/v1/security/incidents) kèm ảnh hiện trường SNAPSHOT để Backend tự phân cấp Mức 1 (OT) / Mức 2 (Ngoài giờ không OT) / Mức 3 (Người lạ đột nhập).
"""

import threading
import time
import uuid
from typing import Any, Callable, Dict, List, Optional

import cv2
import numpy as np


class NightGuardScanner:
    def __init__(
        self,
        backend_client: Any,
        cooldown_seconds: float = 60.0,
        face_pipeline_factory: Optional[Callable[[], Any]] = None,
    ) -> None:
        self.backend_client = backend_client
        self.cooldown_seconds = cooldown_seconds
        self._face_pipeline_factory = face_pipeline_factory
        self._face_pipeline: Any = None
        self._lock = threading.Lock()
        self._last_scan_by_camera: Dict[str, float] = {}

    def _get_face_pipeline(self) -> Any:
        if self._face_pipeline is not None:
            return self._face_pipeline
        if self._face_pipeline_factory is not None:
            self._face_pipeline = self._face_pipeline_factory()
            return self._face_pipeline
        from modules.face_recognition.pipeline import FaceRecognitionPipeline
        self._face_pipeline = FaceRecognitionPipeline()
        return self._face_pipeline

    def _identify_employee(self, frame: np.ndarray) -> Optional[str]:
        try:
            pipeline = self._get_face_pipeline()
            faces = pipeline.detector.detect(frame)
            if not faces:
                return None

            # Lấy khuôn mặt lớn nhất / rõ nhất trong khung hình
            face = max(
                faces,
                key=lambda f: max(1, (f.bbox_pixel[2] - f.bbox_pixel[0]) * (f.bbox_pixel[3] - f.bbox_pixel[1])),
            )
            if hasattr(face, "landmarks") and face.landmarks is not None and len(face.landmarks) == 5:
                aligned = pipeline.aligner.align(frame, face.landmarks, output_size=112)
            else:
                x1, y1, x2, y2 = face.bbox_pixel
                crop = frame[max(0, y1):max(1, y2), max(0, x1):max(1, x2)]
                if crop.size == 0:
                    return None
                aligned = cv2.resize(crop, (112, 112))

            embedding = pipeline.recognizer.extract_features(aligned)
            ident = self.backend_client.identify_employee_on_backend(embedding.tolist())
            if ident.get("isMatched") or ident.get("matched"):
                emp = ident.get("employee") or {}
                return ident.get("employeeId") or emp.get("id") or emp.get("employeeId")
            return None
        except Exception as exc:
            print(f"[NightGuard] Không thể nhận diện khuôn mặt trong khung hình trực đêm: {exc}")
            return None

    def scan_if_active(
        self,
        frame: Optional[np.ndarray],
        detections: List[Any],
        camera_code: str,
        camera_id: Optional[str] = None,
        department_id: Optional[str] = None,
        on_level3_incident: Optional[Callable[[str, str], None]] = None,
    ) -> Optional[Dict[str, Any]]:
        """
        Kiểm tra Night Guard và báo cáo sự cố nếu phát hiện có người trong khung giờ trực đêm.
        Trả về response từ Backend nếu vừa gửi sự cố, ngược lại trả None.
        """
        if frame is None or not detections or self.backend_client is None:
            return None

        try:
            status = self.backend_client.get_night_guard_status()
        except Exception:
            return None

        if not status.get("isNightGuardActive"):
            return None

        cam_key = (camera_code or "CAM-OFFICE-01").strip().upper()
        now = time.time()
        with self._lock:
            last_ts = self._last_scan_by_camera.get(cam_key, 0.0)
            if now - last_ts < self.cooldown_seconds:
                return None
            self._last_scan_by_camera[cam_key] = now

        detected_emp_id = self._identify_employee(frame)
        resolved_cam_id = camera_id or str(uuid.uuid5(uuid.NAMESPACE_DNS, cam_key))

        try:
            incident = self.backend_client.report_security_incident(
                camera_id=resolved_cam_id,
                department_id=department_id,
                detected_employee_id=detected_emp_id,
                is_spoofing_attempt=False,
                incident_type=None,
            )
            incident_id = incident.get("id")
            alert_level = incident.get("alertLevel")
            if incident_id and alert_level != "LEVEL_1_OT":
                ok, enc = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), 85])
                if ok:
                    self.backend_client.upload_security_incident_evidence_async(
                        incident_id,
                        enc.tobytes(),
                        "SNAPSHOT",
                    )
                if alert_level == "LEVEL_3_BREACH" and on_level3_incident is not None:
                    on_level3_incident(str(incident_id), cam_key)
            return incident
        except Exception as exc:
            print(f"[NightGuard] Lỗi gửi báo cáo sự cố trực đêm: {exc}")
            return None
