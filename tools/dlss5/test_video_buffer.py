import sys
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from video_buffer import VideoUnsupported, _validate_metadata


def fixture():
    return ({"streams": [{"codec_type": "video", "width": 640, "height": 360,
                          "pix_fmt": "yuv420p", "avg_frame_rate": "32/1", "r_frame_rate": "32/1"}],
             "format": {"duration": "1.0"}},
            {"frames": [{"best_effort_timestamp_time": str(round(i / 32, 3))} for i in range(32)]})


class VideoTimingTests(unittest.TestCase):
    def test_millisecond_quantized_cfr_is_accepted(self):
        self.assertEqual(_validate_metadata(*fixture())[3], 32)

    def test_audio_is_not_silently_dropped(self):
        metadata, timing = fixture()
        metadata["streams"].append({"codec_type": "audio"})
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_webm_alpha_tag_is_not_lost(self):
        metadata, timing = fixture()
        metadata["streams"][0]["tags"] = {"alpha_mode": "1"}
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_vfr_timestamps_cannot_masquerade_as_cfr(self):
        metadata, timing = fixture()
        timing["frames"][7]["best_effort_timestamp_time"] = "0.230"
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_truncated_probe_cannot_approve_long_video(self):
        metadata, timing = fixture()
        metadata["format"]["duration"] = "8.0"
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_nonzero_start_is_not_retimed(self):
        metadata, timing = fixture()
        timing["frames"][0]["best_effort_timestamp_time"] = "0.1"
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_dimensions_fail_before_decode_allocation(self):
        metadata, timing = fixture()
        metadata["streams"][0]["width"] = 7680
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)

    def test_nonfinite_timing_fails(self):
        metadata, timing = fixture()
        timing["frames"][7]["best_effort_timestamp_time"] = "nan"
        with self.assertRaises(VideoUnsupported):
            _validate_metadata(metadata, timing)


if __name__ == "__main__":
    unittest.main()
