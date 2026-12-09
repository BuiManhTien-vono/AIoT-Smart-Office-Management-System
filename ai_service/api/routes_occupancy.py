"""
REST API Endpoints cho Module Occupancy (Giám sát Chỗ ngồi) và đồng bộ hai chiều với Backend .NET 10.
"""

import json
import time
import re
import urllib.request
import base64
import cv2
import numpy as np
from fastapi import APIRouter, HTTPException, UploadFile, File, Form
from typing import List, Dict, Any, Optional
from pydantic import BaseModel

from shared.config import settings, SeatBox
from shared.backend_client import BackendSyncClient
from modules.occupancy.fsm import SeatStatus, SeatState
from modules.occupancy.pipeline import OccupancyPipeline
from modules.occupancy.geometry import is_point_in_polygon
from modules.occupancy.night_guard import NightGuardScanner
from shared.utils.ring_buffer import CircularRingBuffer

router = APIRouter(prefix="/api/v1/occupancy", tags=["Occupancy Monitoring"])

# --- Khởi tạo các thành phần dùng chung ở cấp module ---
# Pipeline FSM theo dõi trạng thái từng ghế (EMPTY -> PRESENT -> TEMP_AWAY -> PROLONGED_AWAY)
occupancy_pipeline = OccupancyPipeline(
    seats=settings.occupancy.default_seats,
    away_alert_sec=settings.occupancy.away_alert_seconds,
    anti_flicker_frames=settings.occupancy.anti_flicker_frames,
    prolonged_away_sec=settings.occupancy.prolonged_away_sec,
    lunch_start=settings.occupancy.lunch_start,
    lunch_end=settings.occupancy.lunch_end,
    tz_offset_hours=settings.occupancy.timezone_offset_hours,
)
# Client giao tiếp HTTP/Async với Backend .NET để lấy cấu hình vùng và đẩy trạng thái
backend_client = BackendSyncClient()
# Bộ quét an ninh ngoài giờ làm việc / ngày nghỉ / lễ
night_guard_scanner = NightGuardScanner(backend_client=backend_client)
# Bộ đệm vòng lưu các frame gần nhất nhằm trích xuất clip bằng chứng khi có cảnh báo mức 3
inference_ring_buffer = CircularRingBuffer(capacity=settings.occupancy.ring_buffer_capacity)


class SeatConfigurationRequest(BaseModel):
    """Payload cấu hình danh sách vùng ghế."""
    seats: List[SeatBox]


class SimulatedOccupancyObservation(BaseModel):
    """Dữ liệu quan sát giả lập cho từng ghế (dùng khi test hoặc đẩy state-sync thủ công)."""
    seat_code: str
    is_occupied: bool
    consecutive_absent_frames: int = 0
    away_duration_sec: float = 0.0
    detected_employee_id: Optional[str] = None
    confidence: float = 0.92


class PushStateSyncRequest(BaseModel):
    """Payload yêu cầu đồng bộ trạng thái chỗ ngồi lên Backend .NET."""
    camera_code: Optional[str] = None
    frame_sequence: int = 1
    captured_at_utc: Optional[str] = None
    observations: Optional[List[SimulatedOccupancyObservation]] = None
    snapshot_base64: Optional[str] = None


@router.get("/seats")
def get_configured_seats():
    """Lấy danh sách các bàn làm việc đang được cấu hình trong AI Service."""
    seats_info = []
    for seat_id, state in occupancy_pipeline.seats_state.items():
        seats_info.append({
            "seat_id": state.seat_id,
            "seat_name": state.seat_name,
            "status": state.status.value,
            "normalized_box": state.normalized_box,
            "normalized_polygon": state.normalized_polygon,
            "assigned_employee_id": state.assigned_employee_id,
            "consecutive_absent_frames": state.consecutive_absent_frames,
            "away_duration_sec": round(state.away_duration_sec, 1),
            "total_away_seconds_today": round(state.total_away_seconds_today, 1),
            "last_away_duration_sec": round(state.last_away_duration_sec, 1)
        })
    return {
        "status": "success",
        "backend_api_url": backend_client.base_api_url,
        "seats": seats_info
    }


@router.get("/status")
def get_occupancy_status():
    """Lấy trạng thái tổng quan các ghế (EMPTY, PRESENT, TEMP_AWAY, PROLONGED_AWAY)."""
    return {
        "status": "success",
        "active_mode": "ASYNC_STREAM",
        "seats_count": len(occupancy_pipeline.seats_state),
        "alert_threshold_sec": settings.away_alert_seconds,
        "prolonged_away_sec": settings.prolonged_away_sec,
        "backend_api_url": backend_client.base_api_url,
        "last_sync_error": backend_client.last_sync_error
    }


@router.post("/sync-zones-from-backend")
def sync_zones_from_backend(camera_code: Optional[str] = None):
    """
    Kéo cấu hình đa giác vùng bàn chuẩn hóa [0.0, 1.0] từ Backend .NET
    (GET /api/v1/occupancy/cameras/{cameraCode}/zones) về nạp vào OccupancyPipeline.
    """
    target_cam = camera_code or settings.occupancy.default_camera_code
    try:
        seats = backend_client.fetch_camera_zones(target_cam)
        if seats:
            occupancy_pipeline.update_seats(seats)
        return {
            "status": "success",
            "camera_code": target_cam,
            "synced_seats_count": len(seats),
            "seats": [s.model_dump() if hasattr(s, "model_dump") else s.dict() for s in seats]
        }
    except Exception as exc:
        raise HTTPException(status_code=502, detail=str(exc))


@router.post("/push-state-sync")
def push_state_sync_to_backend(request: PushStateSyncRequest):
    """
    Đẩy trạng thái chỗ ngồi từ AI Service sang Backend .NET (POST /api/v1/occupancy/state-sync)
    để kích hoạt máy trạng thái C#, cập nhật SignalR Live Seat Map và đồng bộ sang Module Reporting.
    """
    target_cam = request.camera_code or settings.occupancy.default_camera_code

    # Ưu tiên dùng danh sách quan sát giả lập nếu caller truyền vào; ngược lại lấy state thực tế trong RAM
    if request.observations:
        seat_statuses = [
            {
                "seat_id": obs.seat_code,
                "has_occupant": obs.is_occupied,
                "consecutive_absent_frames": obs.consecutive_absent_frames,
                "away_duration_sec": obs.away_duration_sec,
                "detected_employee_id": obs.detected_employee_id,
                "occupant_head": {"confidence": obs.confidence}
            }
            for obs in request.observations
        ]
    else:
        seat_statuses = [
            {
                "seat_id": st.seat_id,
                "has_occupant": st.status == SeatStatus.PRESENT,
                "consecutive_absent_frames": st.consecutive_absent_frames,
                "away_duration_sec": st.away_duration_sec,
                "detected_employee_id": st.assigned_employee_id,
                "occupant_head": st.occupant_head
            }
            for st in occupancy_pipeline.seats_state.values()
        ]

    try:
        backend_resp = backend_client.sync_occupancy_state(
            camera_code=target_cam,
            frame_sequence=request.frame_sequence,
            seat_statuses=seat_statuses,
            captured_at_utc=request.captured_at_utc,
            snapshot_base64=request.snapshot_base64
        )
        return {
            "status": "success",
            "camera_code": target_cam,
            "backend_response": backend_resp
        }
    except Exception as exc:
        raise HTTPException(status_code=502, detail=str(exc))


# Cache singleton cho detector để tránh nạp lại trọng số ONNX/RT-DETR nhiều lần gây tốn RAM/VRAM
_detector_instance: Optional[Any] = None


def get_head_detector():
    """Lấy hoặc khởi tạo lazy singleton detector HybridOccupancyDetector (SCRFD siêu tốc + RT-DETR)."""
    global _detector_instance
    if _detector_instance is None:
        from modules.occupancy.detector import HybridOccupancyDetector
        model_file = settings.occupancy.ensure_model_exists()
        _detector_instance = HybridOccupancyDetector(
            rtdetr_model_path=model_file,
            conf_threshold=settings.confidence_threshold,
            rtdetr_imgsz=settings.imgsz
        )
    return _detector_instance


@router.post("/detect-preview")
def detect_preview(
    file: Optional[UploadFile] = File(None),
    stream_url: Optional[str] = Form(None),
    seats_json: Optional[str] = Form(None),
    conf_threshold: Optional[float] = Form(None),
    away_alert_sec: Optional[float] = Form(None),
    reset_fsm: Optional[bool] = Form(False),
    camera_code: Optional[str] = Form(None),
    sync_backend: Optional[bool] = Form(True)
):
    """
    Chạy thử nghiệm mô hình RT-DETR trên 1 khung hình chụp từ Canvas (Phương án 1)
    hoặc kéo trực tiếp từ luồng stream_url của IP Camera/Điện thoại để vượt qua rào cản CORS trình duyệt.
    Chạy trên Worker ThreadPool (def) để không khóa Event Loop chính của FastAPI.
    """
    try:
        frame = None

        # 1. Giải mã từ tệp tải lên nếu có
        if file is not None:
            try:
                contents = file.file.read()
                if len(contents) > 0:
                    nparr = np.frombuffer(contents, np.uint8)
                    frame = cv2.imdecode(nparr, cv2.IMREAD_COLOR)
            except Exception:
                frame = None

        # 2. Nếu không có file (hoặc canvas bị CORS tainted ở client), kéo khung hình trực tiếp từ stream_url
        if frame is None and stream_url:
            s_url = stream_url.strip()
            shot_candidates = []
            # Nhận diện các cổng phổ biến của app biến điện thoại thành IP Camera để lấy ảnh tĩnh nhanh hơn đọc stream
            if ":8080" in s_url:
                # IP Webcam (Android) thường cung cấp endpoint /shot.jpg
                shot_candidates.append(re.sub(r"/video.*$", "/shot.jpg", s_url))
                shot_candidates.append(s_url.rstrip("/") + "/shot.jpg")
            elif ":4747" in s_url:
                # DroidCam thường cung cấp endpoint /cam/1/frame.jpg
                shot_candidates.append(re.sub(r"/video.*$", "/cam/1/frame.jpg", s_url))
                shot_candidates.append(s_url.rstrip("/") + "/cam/1/frame.jpg")

            for cand in shot_candidates:
                try:
                    req = urllib.request.Request(cand, headers={"User-Agent": "SmartOffice-AI/1.0"})
                    with urllib.request.urlopen(req, timeout=2.0) as resp:
                        data = resp.read()
                        if len(data) > 0:
                            f = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
                            if f is not None:
                                frame = f
                                break
                except Exception:
                    continue

            # Fallback sang cv2.VideoCapture (MJPEG stream hoặc RTSP)
            if frame is None:
                try:
                    cap = cv2.VideoCapture(s_url)
                    if cap.isOpened():
                        ret, f = cap.read()
                        if ret and f is not None:
                            frame = f
                    cap.release()
                except Exception as exc:
                    print(f"[!] Lỗi đọc frame từ stream_url: {exc}")

        if frame is None:
            raise HTTPException(
                status_code=400,
                detail="Không thể lấy khung hình để suy luận AI. Vui lòng kiểm tra kết nối IP camera hoặc tải file ảnh mẫu."
            )

        # 3. Chạy suy luận phát hiện người/đầu; tạm thời ghi đè ngưỡng tin cậy nếu request yêu cầu rồi khôi phục lại
        detector = get_head_detector()
        old_conf = detector.conf_threshold
        if conf_threshold is not None:
            detector.conf_threshold = conf_threshold

        t0 = time.perf_counter()
        detections = detector.predict(frame)
        latency_ms = round((time.perf_counter() - t0) * 1000, 1)

        # Khôi phục ngưỡng mặc định để không làm thay đổi cấu hình cho các request khác
        if conf_threshold is not None:
            detector.conf_threshold = old_conf

        # 4. Cập nhật tham số ngưỡng vắng mặt hoặc reset toàn bộ FSM nếu client bật cờ reset_fsm
        if away_alert_sec is not None and away_alert_sec > 0:
            occupancy_pipeline.away_alert_sec = away_alert_sec

        if reset_fsm:
            for st in occupancy_pipeline.seats_state.values():
                st.status = SeatStatus.EMPTY
                st.consecutive_absent_frames = 0
                st.consecutive_present_frames = 0
                st.away_start_time = None
                st.away_duration_sec = 0.0
                st.occupant_head = None
                st.is_alert = False

        # 5. Parse danh sách ghế từ client (nếu có) và đồng bộ cấu hình ghế động vào occupancy_pipeline
        seats_data = []
        if seats_json:
            try:
                seats_data = json.loads(seats_json)
            except Exception:
                seats_data = []

        current_seat_ids = set()
        for seat in seats_data:
            s_id = str(seat.get("seatCode") or seat.get("id") or "")
            if not s_id:
                continue
            current_seat_ids.add(s_id)
            s_name = str(seat.get("seatName") or seat.get("seatCode") or s_id)
            pts = seat.get("polygonPoints") or seat.get("polygon_points") or []
            poly_tuples = [(float(p["x"]), float(p["y"])) for p in pts] if len(pts) >= 3 else None
            emp_id = seat.get("assignedEmployeeId")

            if s_id not in occupancy_pipeline.seats_state:
                occupancy_pipeline.seats_state[s_id] = SeatState(
                    seat_id=s_id,
                    seat_name=s_name,
                    normalized_polygon=poly_tuples,
                    assigned_employee_id=emp_id,
                    status=SeatStatus.EMPTY
                )
            else:
                st = occupancy_pipeline.seats_state[s_id]
                # Nếu nhân viên được gán hoặc vùng đa giác thay đổi, reset FSM để tránh giữ trạng thái cũ sai lệch
                if st.assigned_employee_id != emp_id or st.normalized_polygon != poly_tuples:
                    st.status = SeatStatus.EMPTY
                    st.away_start_time = None
                    st.away_duration_sec = 0.0
                    st.consecutive_absent_frames = 0
                    st.consecutive_present_frames = 0
                    st.is_alert = False
                st.normalized_polygon = poly_tuples
                st.seat_name = s_name
                st.assigned_employee_id = emp_id

        # Loại bỏ các ghế đã bị xóa nếu seats_data được cung cấp
        if seats_data:
            to_remove = [sid for sid in occupancy_pipeline.seats_state if sid not in current_seat_ids]
            for sid in to_remove:
                occupancy_pipeline.seats_state.pop(sid, None)

        # 6. Chạy máy trạng thái FSM (EMPTY, PRESENT, TEMP_AWAY, PROLONGED_AWAY) và tổng hợp dữ liệu trả về
        pipeline_results = occupancy_pipeline.process_frame(
            detections,
            frame_shape=(frame.shape[0], frame.shape[1])
        )

        detected_heads = []
        occupied_seat_ids = set()
        seat_states = []

        for res in pipeline_results:
            seat_states.append({
                "seat_id": res["seat_id"],
                "seat_code": res["seat_name"],
                "status": res["status"],
                "away_duration_sec": res["away_duration_sec"],
                "total_away_seconds_today": res.get("total_away_seconds_today", 0.0),
                "last_away_duration_sec": res.get("last_away_duration_sec", 0.0),
                "returned_from_away": res.get("returned_from_away", False),
                "has_occupant": res["has_occupant"],
                "is_alert": res["is_alert"]
            })
            if res["has_occupant"]:
                occupied_seat_ids.add(res["seat_id"])

        # Gắn mã ghế khớp với từng detection để frontend vẽ bounding box đúng màu/nhãn
        for det in detections:
            matched_id = None
            for res in pipeline_results:
                if res["occupant_head"] == det:
                    matched_id = res["seat_id"]
                    break

            detected_heads.append({
                "bbox_normalized": [float(v) for v in det.bbox_normalized],
                "center_normalized": [float(det.center_normalized[0]), float(det.center_normalized[1])],
                "confidence": round(float(det.confidence), 3),
                "matched_seat_id": matched_id,
                "is_in_zone": matched_id is not None
            })

        # 7. Tự động đẩy đồng bộ trạng thái FSM sang Backend .NET để kích hoạt SignalR thời gian thực
        if sync_backend and backend_client and len(pipeline_results) > 0:
            target_cam = (camera_code or settings.occupancy.default_camera_code).strip().upper()
            prolonged_thresh = int(occupancy_pipeline.away_alert_sec) if occupancy_pipeline.away_alert_sec else None

            # Luôn nén ảnh hiện trường bàn làm việc nếu có frame để sẵn sàng đính kèm bằng chứng an ninh
            snapshot_b64 = None
            if frame is not None:
                try:
                    # Nén JPEG chất lượng 80 (~80KB) để gửi kèm trạng thái mà không gây nghẽn mạng
                    _, enc = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), 80])
                    snapshot_b64 = base64.b64encode(enc.tobytes()).decode("utf-8")
                except Exception as enc_err:
                    print(f"[!] Không thể nén ảnh snapshot bàn làm việc: {enc_err}")

            # Gửi ngay lập tức (bỏ qua debounce) nếu có cảnh báo mới hoặc trạng thái ghế vừa đổi
            has_alerts = any(res.get("is_alert") or res.get("status_changed") for res in pipeline_results)
            try:
                backend_client.submit_occupancy_state_async(
                    camera_code=target_cam,
                    frame_sequence=int(time.time() * 1000) % 1_000_000,
                    seat_statuses=pipeline_results,
                    prolonged_absence_threshold_seconds=prolonged_thresh,
                    snapshot_base64=snapshot_b64,
                    force_immediate=has_alerts
                )
            except Exception as exc:
                print(f"[!] Lỗi đồng bộ state-sync sang backend: {exc}")

        # 8. Lưu frame vào ring buffer và quét chế độ Trực đêm (Night Guard) khi phát hiện có người ngoài giờ
        if frame is not None:
            inference_ring_buffer.append(frame)

        if sync_backend and backend_client and detections:
            target_cam = (camera_code or settings.occupancy.default_camera_code).strip().upper()
            first_dept_id = next(
                (str(s.get("departmentId")) for s in seats_data if s.get("departmentId")),
                None,
            )
            first_cam_id = next(
                (str(s.get("cameraId")) for s in seats_data if s.get("cameraId")),
                None,
            )

            # Callback trích xuất clip ngắn từ ring buffer và tải lên làm bằng chứng khi có sự cố mức 3
            def _upload_infer_level3_clip(inc_id: str, _cam: str) -> None:
                clip_bytes = inference_ring_buffer.export_clip_bytes(fps=10.0)
                if clip_bytes:
                    backend_client.upload_security_incident_evidence_async(
                        inc_id, clip_bytes, "VIDEO_CLIP"
                    )

            try:
                night_guard_scanner.scan_if_active(
                    frame=frame,
                    detections=detections,
                    camera_code=target_cam,
                    camera_id=first_cam_id,
                    department_id=first_dept_id,
                    on_level3_incident=_upload_infer_level3_clip,
                )
            except Exception as ng_exc:
                print(f"[!] Lỗi quét Night Guard: {ng_exc}")

        return {
            "status": "success",
            "inference_time_ms": latency_ms,
            "detections_count": len(detected_heads),
            "detections": detected_heads,
            "occupied_seat_ids": list(occupied_seat_ids),
            "seat_states": seat_states
        }
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(status_code=500, detail=f"Lỗi khi suy luận RT-DETR: {str(exc)}")



@router.post("/reset-fsm")
async def reset_fsm_endpoint():
    """Reset toàn bộ bộ nhớ FSM của các bàn về trạng thái EMPTY trong RAM của AI Service."""
    for st in occupancy_pipeline.seats_state.values():
        st.status = SeatStatus.EMPTY
        st.consecutive_absent_frames = 0
        st.consecutive_present_frames = 0
        st.away_start_time = None
        st.away_duration_sec = 0.0
        st.occupant_head = None
        st.is_alert = False
    return {"status": "success", "message": "Đã reset bộ nhớ FSM các bàn về EMPTY."}
