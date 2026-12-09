"""
Kiểm thử tự động cho Module Occupancy (Giám sát chỗ ngồi) và Cầu nối BackendSyncClient:
- Thuật toán Point-in-Box và Ray-Casting.
- FSM 4 trạng thái (EMPTY, PRESENT, TEMP_AWAY, PROLONGED_AWAY).
- Đồng bộ đa giác chuẩn hóa [0.0, 1.0] và tạo payload State-Sync gửi về Backend .NET 10.
- Mô hình RT-DETR-L ONNX trên ảnh dummy.
"""

import os
import sys
import unittest
import numpy as np
from pathlib import Path

SERVICE_DIR = Path(__file__).resolve().parent.parent
if str(SERVICE_DIR) not in sys.path:
    sys.path.insert(0, str(SERVICE_DIR))

from shared.config import settings, SeatBox
from shared.backend_client import BackendSyncClient
from modules.occupancy.geometry import is_point_in_box, is_point_in_polygon
from modules.occupancy.fsm import SeatStatus
from modules.occupancy.detector import RTDETRHeadDetector, HeadDetection
from modules.occupancy.pipeline import OccupancyPipeline


class TestOccupancyModule(unittest.TestCase):
    def test_point_in_box(self):
        box = [0.2, 0.2, 0.8, 0.8]
        self.assertTrue(is_point_in_box((0.5, 0.5), box))
        self.assertFalse(is_point_in_box((0.1, 0.5), box))

    def test_ray_casting_polygon(self):
        polygon = [(10, 10), (100, 10), (100, 100), (10, 100)]
        self.assertTrue(is_point_in_polygon((50, 50), polygon))
        self.assertFalse(is_point_in_polygon((5, 50), polygon))

    def test_fsm_transitions_and_backend_payload_mapping(self):
        test_seat = SeatBox(
            seat_id="SEAT_IT_01",
            seat_name="Bàn Test",
            normalized_box=[0.1, 0.2, 0.3, 0.5],
            polygon_points=[(0.1, 0.2), (0.3, 0.2), (0.3, 0.5), (0.1, 0.5)]
        )
        pipeline = OccupancyPipeline(seats=[test_seat], away_alert_sec=10.0)

        # Ban đầu: EMPTY
        res = pipeline.process_frame([])
        self.assertEqual(res[0]["status"], SeatStatus.EMPTY.value)

        # Xuất hiện đầu người nằm trong đa giác chuẩn hóa (0.2, 0.35)
        mock_head = HeadDetection(
            bbox_pixel=(150, 200, 250, 300),
            bbox_normalized=(0.15, 0.25, 0.25, 0.45),
            center_pixel=(200, 250),
            center_normalized=(0.20, 0.35),
            confidence=0.92,
            class_id=0
        )
        res = pipeline.process_frame([mock_head])
        self.assertEqual(res[0]["status"], SeatStatus.PRESENT.value)
        self.assertTrue(res[0]["has_occupant"])

        # Kiểm tra đóng gói payload khớp 100% với POST /api/v1/occupancy/state-sync của C# Backend
        payload = BackendSyncClient.build_state_sync_payload(
            camera_code="CAM_DESK_IT",
            frame_sequence=150,
            seat_statuses=res,
            captured_at_utc="2026-11-06T09:00:00Z"
        )
        self.assertEqual(payload["cameraCode"], "CAM_DESK_IT")
        self.assertEqual(payload["frameSequence"], 150)
        self.assertEqual(len(payload["observations"]), 1)
        obs = payload["observations"][0]
        self.assertEqual(obs["seatCode"], "SEAT_IT_01")
        self.assertTrue(obs["isOccupied"])
        self.assertEqual(obs["unoccupiedContinuousFrames"], 0)
        self.assertAlmostEqual(obs["detectionConfidence"], 0.92, places=2)

    def test_dynamic_seat_state_sync_in_routes(self):
        from api.routes_occupancy import occupancy_pipeline, SeatState, SeatStatus
        test_seats = [
            {
                "id": "BAN_99",
                "seatCode": "BAN_99",
                "seatName": "Bàn Test 99",
                "polygonPoints": [{"x": 0.1, "y": 0.1}, {"x": 0.3, "y": 0.1}, {"x": 0.3, "y": 0.3}, {"x": 0.1, "y": 0.3}]
            }
        ]
        s_id = test_seats[0]["id"]
        pts = test_seats[0]["polygonPoints"]
        poly_tuples = [(float(p["x"]), float(p["y"])) for p in pts]
        occupancy_pipeline.seats_state[s_id] = SeatState(
            seat_id=s_id,
            seat_name=test_seats[0]["seatName"],
            normalized_polygon=poly_tuples,
            status=SeatStatus.EMPTY
        )
        self.assertIn(s_id, occupancy_pipeline.seats_state)
        self.assertEqual(occupancy_pipeline.seats_state[s_id].status, SeatStatus.EMPTY)
        occupancy_pipeline.seats_state.pop(s_id, None)

    def test_rtdetr_inference(self):
        model_path = settings.occupancy.model_path
        if not os.path.exists(model_path):
            self.skipTest(f"Chưa có file trọng số RT-DETR tại {model_path}, bỏ qua kiểm thử suy luận.")
        detector = RTDETRHeadDetector(model_path=model_path, conf_threshold=0.45)
        dummy = np.zeros((720, 1280, 3), dtype=np.uint8)
        detections = detector.predict(dummy)
        self.assertIsInstance(detections, list)

    def test_lunchtime_mute_freezes_away_duration_utc_plus_7(self):
        from datetime import datetime, timezone
        test_seat = SeatBox(
            seat_id="SEAT_LUNCH",
            seat_name="Bàn Ăn Trưa",
            normalized_box=[0.1, 0.1, 0.5, 0.5],
        )
        pipeline = OccupancyPipeline(
            seats=[test_seat],
            away_alert_sec=10.0,
            lunch_start="12:00",
            lunch_end="13:30",
        )
        t_morning = datetime(2026, 11, 10, 4, 59, 0, tzinfo=timezone.utc).timestamp()  # 11:59 VN
        head = HeadDetection(
            bbox_pixel=(100, 100, 150, 150),
            bbox_normalized=(0.2, 0.2, 0.4, 0.4),
            center_pixel=(125, 125),
            center_normalized=(0.3, 0.3),
            confidence=0.95,
            class_id=0,
        )
        pipeline.process_frame([head], current_time=t_morning)

        # 12:30 VN (05:30 UTC) -> vắng 120s nhưng đang giờ nghỉ trưa -> đóng băng TEMP_AWAY, is_alert=False
        t_lunch_1 = datetime(2026, 11, 10, 5, 30, 0, tzinfo=timezone.utc).timestamp()
        t_lunch_2 = t_lunch_1 + 120.0
        res1 = pipeline.process_frame([], current_time=t_lunch_1)
        res2 = pipeline.process_frame([], current_time=t_lunch_2)
        self.assertTrue(res2[0]["is_lunch_muted"])
        self.assertEqual(res2[0]["status"], SeatStatus.TEMP_AWAY.value)
        self.assertFalse(res2[0]["is_alert"])
        self.assertEqual(res1[0]["away_duration_sec"], res2[0]["away_duration_sec"])

    def test_night_guard_scanner_and_ring_buffer_clip(self):
        from shared.utils.ring_buffer import CircularRingBuffer
        from modules.occupancy.night_guard import NightGuardScanner

        buf = CircularRingBuffer(capacity=10)
        for _ in range(5):
            buf.append(np.zeros((120, 160, 3), dtype=np.uint8))
        clip_bytes = buf.export_clip_bytes(fps=10.0)
        self.assertIsNotNone(clip_bytes)
        self.assertGreater(len(clip_bytes), 0)

        class FakeBackend:
            def __init__(self):
                self.reported = []
                self.uploads = []

            def get_night_guard_status(self):
                return {"isNightGuardActive": True}

            def report_security_incident(self, **kwargs):
                self.reported.append(kwargs)
                return {"id": "11111111-1111-1111-1111-111111111111", "alertLevel": "LEVEL_3_BREACH"}

            def upload_security_incident_evidence_async(self, inc_id, data, ev_type):
                self.uploads.append((inc_id, ev_type, len(data)))

        class FakePipeline:
            class _Det:
                @staticmethod
                def detect(_frame):
                    return []
            detector = _Det()

        fake_backend = FakeBackend()
        scanner = NightGuardScanner(
            backend_client=fake_backend,
            cooldown_seconds=60.0,
            face_pipeline_factory=lambda: FakePipeline(),
        )
        level3_callbacks = []
        frame = np.zeros((120, 160, 3), dtype=np.uint8)
        det = HeadDetection((10, 10, 40, 40), (0.1, 0.1, 0.3, 0.3), (25, 25), (0.2, 0.2), 0.9, 0)
        res = scanner.scan_if_active(
            frame=frame,
            detections=[det],
            camera_code="CAM_LOBBY",
            on_level3_incident=lambda inc_id, cam: level3_callbacks.append((inc_id, cam)),
        )
        self.assertIsNotNone(res)
        self.assertEqual(len(fake_backend.reported), 1)
        self.assertEqual(len(level3_callbacks), 1)
        self.assertEqual(fake_backend.uploads[0][1], "SNAPSHOT")

    def test_total_away_accumulates_on_return(self):
        from datetime import datetime, timezone
        test_seat = SeatBox(
            seat_id="SEAT_RET",
            seat_name="Bàn Quay Lại",
            normalized_box=[0.1, 0.1, 0.5, 0.5],
        )
        pipeline = OccupancyPipeline(
            seats=[test_seat],
            away_alert_sec=15.0,
            has_lunch_break=False,
        )
        head = HeadDetection((10, 10, 40, 40), (0.2, 0.2, 0.4, 0.4), (25, 25), (0.3, 0.3), 0.95, 0)
        t0 = datetime(2026, 12, 9, 2, 0, 0, tzinfo=timezone.utc).timestamp()

        # Ngồi tại bàn
        res0 = pipeline.process_frame([head], current_time=t0)
        self.assertEqual(res0[0]["status"], SeatStatus.PRESENT.value)
        self.assertEqual(res0[0]["total_away_seconds_today"], 0.0)

        # Rời bàn lúc t0+5, đến t0+25 là PROLONGED_AWAY (20s >= 15s)
        pipeline.process_frame([], current_time=t0 + 5)
        res_away = pipeline.process_frame([], current_time=t0 + 25)
        self.assertEqual(res_away[0]["status"], SeatStatus.PROLONGED_AWAY.value)
        self.assertAlmostEqual(res_away[0]["away_duration_sec"], 20.0, places=1)

        # Quay lại bàn lúc t0+45 (tổng phiên rời 40s từ t0+5 -> t0+45)
        res_ret = pipeline.process_frame([head], current_time=t0 + 45)
        self.assertEqual(res_ret[0]["status"], SeatStatus.PRESENT.value)
        self.assertTrue(res_ret[0]["returned_from_away"])
        self.assertAlmostEqual(res_ret[0]["last_away_duration_sec"], 40.0, places=1)
        self.assertAlmostEqual(res_ret[0]["total_away_seconds_today"], 40.0, places=1)


if __name__ == "__main__":
    unittest.main()
