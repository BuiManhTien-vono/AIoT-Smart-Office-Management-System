"""
Pipeline Giám sát Hiện diện Chỗ ngồi (Occupancy Pipeline).
Kết hợp RT-DETR-L Head Detection, Ray-Casting đa giác bàn và máy trạng thái FSM.
"""

import cv2
import time
from datetime import datetime, time as dt_time, timedelta, timezone
import numpy as np
from typing import List, Dict, Tuple, Optional

try:
    from zoneinfo import ZoneInfo
except ImportError:
    ZoneInfo = None  # type: ignore

from shared.config import SeatBox, settings
from .geometry import is_point_in_box, is_point_in_polygon
from .fsm import SeatStatus, SeatState, STATUS_COLORS_BGR
from .detector import HeadDetection

class OccupancyPipeline:
    def __init__(
        self,
        seats: Optional[List[SeatBox]] = None,
        custom_polygons: Optional[List[np.ndarray]] = None,
        away_alert_sec: float = 15.0,
        anti_flicker_frames: int = 5,
        prolonged_away_sec: Optional[float] = None,
        lunch_start: Optional[str] = "12:00",
        lunch_end: Optional[str] = "13:30",
        has_lunch_break: bool = True,
        tz_offset_hours: float = 7.0,
    ):
        self.away_alert_sec = prolonged_away_sec if prolonged_away_sec is not None else away_alert_sec
        self.anti_flicker_frames = anti_flicker_frames
        self.lunch_start = lunch_start
        self.lunch_end = lunch_end
        self.has_lunch_break = has_lunch_break
        self.tz_offset_hours = tz_offset_hours
        self.seats_state: Dict[str, SeatState] = {}

        if custom_polygons:
            for idx, poly in enumerate(custom_polygons):
                s_id = f"SEAT_IT_{idx + 1:02d}"
                self.seats_state[s_id] = SeatState(
                    seat_id=s_id,
                    seat_name=f"Bàn {idx + 1}",
                    polygon_pixel=poly
                )
        else:
            configured_seats = seats or settings.default_seats
            self.update_seats(configured_seats)

    def update_seats(self, configured_seats: List[SeatBox]):
        """Cập nhật danh sách vùng bàn ảo (ví dụ sau khi đồng bộ từ Backend .NET)."""
        new_states: Dict[str, SeatState] = {}
        for seat in configured_seats:
            existing = self.seats_state.get(seat.seat_id)
            new_states[seat.seat_id] = SeatState(
                seat_id=seat.seat_id,
                seat_name=seat.seat_name,
                normalized_polygon=seat.polygon_points,
                normalized_box=seat.normalized_box,
                assigned_employee_id=seat.assigned_employee_id,
                status=existing.status if existing else SeatStatus.EMPTY,
                consecutive_absent_frames=existing.consecutive_absent_frames if existing else 0,
                consecutive_present_frames=existing.consecutive_present_frames if existing else 0,
                away_start_time=existing.away_start_time if existing else None,
                away_duration_sec=existing.away_duration_sec if existing else 0.0,
                total_away_seconds_today=existing.total_away_seconds_today if existing else 0.0,
                last_away_duration_sec=existing.last_away_duration_sec if existing else 0.0
            )
        self.seats_state = new_states

    @staticmethod
    def _parse_hhmm(value: Optional[str], fallback: dt_time) -> dt_time:
        if not value:
            return fallback
        try:
            parts = value.strip().split(":")
            return dt_time(int(parts[0]), int(parts[1]))
        except (ValueError, IndexError):
            return fallback

    def is_lunch_window(self, timestamp_sec: float) -> bool:
        """Kiểm tra giờ địa phương (UTC+7 / Asia/Ho_Chi_Minh) có đang trong khung giờ nghỉ trưa hay không."""
        if not self.has_lunch_break:
            return False
        start_t = self._parse_hhmm(self.lunch_start, dt_time(12, 0))
        end_t = self._parse_hhmm(self.lunch_end, dt_time(13, 30))

        tz = timezone(timedelta(hours=self.tz_offset_hours))
        if ZoneInfo is not None:
            try:
                tz = ZoneInfo("Asia/Ho_Chi_Minh")
            except Exception:
                pass

        local_time = datetime.fromtimestamp(timestamp_sec, tz=timezone.utc).astimezone(tz).time()
        if start_t <= end_t:
            return start_t <= local_time <= end_t
        return local_time >= start_t or local_time <= end_t

    def process_frame(
        self,
        detections: List[HeadDetection],
        frame_shape: Optional[Tuple[int, int]] = None,
        current_time: Optional[float] = None
    ) -> List[Dict]:
        now = current_time or time.time()
        results = []

        for seat_id, state in self.seats_state.items():
            matched_head: Optional[HeadDetection] = None

            # 1. Kiểm tra tâm đầu bằng cv2.pointPolygonTest, Ray-Casting chuẩn hóa hoặc is_point_in_box
            for det in detections:
                cx_px, cy_px = det.center_pixel

                if state.polygon_pixel is not None:
                    if cv2.pointPolygonTest(state.polygon_pixel, (float(cx_px), float(cy_px)), False) >= 0:
                        matched_head = det
                        break
                elif state.normalized_polygon is not None and len(state.normalized_polygon) >= 3:
                    if is_point_in_polygon(det.center_normalized, state.normalized_polygon):
                        matched_head = det
                        break
                elif state.normalized_box is not None:
                    if is_point_in_box(det.center_normalized, state.normalized_box):
                        matched_head = det
                        break

            # 2. Cập nhật máy trạng thái FSM
            prev_status = state.status
            lunch_muted_now = self.is_lunch_window(now)
            returned_from_away = False
            if matched_head is not None:
                if prev_status in (SeatStatus.TEMP_AWAY, SeatStatus.PROLONGED_AWAY):
                    elapsed_away = state.away_duration_sec
                    if state.away_start_time is not None and not state.is_lunch_muted:
                        elapsed_away = max(elapsed_away, now - state.away_start_time)
                    if elapsed_away > 0 and not state.is_lunch_muted:
                        state.last_away_duration_sec = round(elapsed_away, 1)
                        state.total_away_seconds_today += elapsed_away
                        returned_from_away = True
                state.consecutive_present_frames += 1
                state.consecutive_absent_frames = 0
                state.away_start_time = None
                state.away_duration_sec = 0.0
                state.status = SeatStatus.PRESENT
                state.occupant_head = matched_head
                state.is_alert = False
                state.is_lunch_muted = lunch_muted_now
            else:
                state.consecutive_absent_frames += 1
                state.occupant_head = None
                state.is_lunch_muted = lunch_muted_now

                if lunch_muted_now and (state.status in (SeatStatus.PRESENT, SeatStatus.TEMP_AWAY, SeatStatus.PROLONGED_AWAY) or state.away_start_time is not None):
                    # Đóng băng đồng hồ đếm vắng mặt và tắt cảnh báo trong giờ nghỉ trưa (Lunchtime Mute)
                    if state.away_start_time is None:
                        state.away_start_time = now
                        state.away_duration_sec = 0.0
                    else:
                        state.away_start_time = now - state.away_duration_sec
                    state.status = SeatStatus.TEMP_AWAY
                    state.is_alert = False
                elif state.status == SeatStatus.PRESENT or state.away_start_time is not None:
                    if state.away_start_time is None:
                        state.away_start_time = now

                    state.away_duration_sec = now - state.away_start_time

                    if state.away_duration_sec >= self.away_alert_sec:
                        state.status = SeatStatus.PROLONGED_AWAY
                        state.is_alert = True
                    else:
                        state.status = SeatStatus.TEMP_AWAY
                        state.is_alert = False
                else:
                    state.status = SeatStatus.EMPTY
                    state.is_alert = False

            results.append({
                "seat_id": state.seat_id,
                "seat_name": state.seat_name,
                "status": state.status.value,
                "status_changed": (state.status != prev_status),
                "color_bgr": STATUS_COLORS_BGR[state.status],
                "polygon_pixel": state.polygon_pixel,
                "normalized_polygon": state.normalized_polygon,
                "normalized_box": state.normalized_box,
                "assigned_employee_id": state.assigned_employee_id,
                "has_occupant": (state.status == SeatStatus.PRESENT),
                "consecutive_absent_frames": state.consecutive_absent_frames,
                "consecutive_present_frames": state.consecutive_present_frames,
                "away_duration_sec": round(state.away_duration_sec, 1),
                "total_away_seconds_today": round(state.total_away_seconds_today, 1),
                "last_away_duration_sec": round(state.last_away_duration_sec, 1),
                "returned_from_away": returned_from_away,
                "is_alert": state.is_alert,
                "is_lunch_muted": state.is_lunch_muted,
                "occupant_head": state.occupant_head
            })

        return results
