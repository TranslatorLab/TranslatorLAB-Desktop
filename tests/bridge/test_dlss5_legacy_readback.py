"""Legacy GL tile readback and failure cleanup, without a game or native GPU."""
import ctypes
import sys
import types
import unittest
from unittest import mock
from test_dlss5_legacy_layers import LayerBoundaryTests


class LegacyReadbackTests(unittest.TestCase):
    def fixture(self, tiles=None, failure=None):
        compat, *_ = LayerBoundaryTests().load()
        compat.version = (7, 3, 2, 320)
        renpy = compat.capture_surface.__globals__["renpy"]
        gl_state = {0x8CA6: 7, 0x8CAA: 9, 0x88ED: 17, 0x0D05: 8,
                    0x0D02: 101, 0x0D03: 3, 0x0D04: 2}
        saved = gl_state.copy()
        active = [None]
        order = []

        def set_buffer(name, value): gl_state[0x88ED] = value
        def framebuffer(name, value): gl_state[{0x8CA9: 0x8CA6, 0x8CA8: 0x8CAA}[name]] = value
        def read(x, y, width, height, format, kind, dest):
            if failure == "read": raise ValueError("injected read failure")
            self.assertEqual(0, gl_state[0x88ED])
            self.assertEqual([1, 0, 0, 0], [gl_state[n] for n in (0x0D05, 0x0D02, 0x0D03, 0x0D04)])
            tx, ty = active[0]
            data = bytearray()
            for row in range(height):
                for col in range(width):
                    data.extend((tx + x + col, ty + y + row, 30, 128))
            ctypes.memmove(dest, bytes(data), len(data))

        gl = {"glGetIntegerv": lambda name, p: setattr(p._obj, "value", gl_state[name]),
              "glPixelStorei": lambda name, value: gl_state.__setitem__(name, value),
              "glBindBuffer": set_buffer, "glBindFramebuffer": framebuffer, "glReadPixels": read}
        compat._gl = lambda: gl

        class Rtt:
            def get_size_limit(self, dimension): return 64
            def render(self, environ, texture, x, y, w, h, callback):
                active[0] = (x, y)
                gl_state[0x8CA6] = gl_state[0x8CAA] = 42
                callback(x, y, w, h)
                gl_state[0x8CA6] = gl_state[0x8CAA] = 0

        rtt = Rtt()
        draw = types.SimpleNamespace(rtt=rtt, draw_per_virt=1.5, virt_to_draw=object(), draw_to_virt=object())
        old_scale = draw.draw_per_virt, draw.virt_to_draw, draw.draw_to_virt
        def preload(original, unused):
            self.assertIs(rtt, draw.rtt)
            order.append("preload")
            if failure == "preload": raise ValueError("injected preload failure")
        def render(original, alpha):
            self.assertEqual(["opaque", "preload"], order)
            self.assertEqual(1.0, draw.draw_per_virt)
            self.assertTrue(alpha)
            self.assertEqual(64, draw.rtt.get_size_limit(100))
            for x, y, w, h in (tiles or [(-1, -1, 64, 64), (62, -1, 64, 64), (-1, 62, 64, 64), (62, 62, 64, 64)]):
                def native(*unused):
                    if failure == "native": raise ValueError("injected native failure")
                    if failure == "nested": draw.rtt.render(None, 0, x, y, w, h, lambda *args: None)
                draw.rtt.render(None, 10, x, y, w, h, native)
        draw.draw_render_textures, draw.render_to_texture = preload, render
        renpy.display.draw = draw
        renpy.display.render = types.SimpleNamespace(Matrix2D=lambda *args: args)
        original = types.SimpleNamespace(width=100, height=80, is_opaque=lambda: order.append("opaque"))
        compat.straight_surface = lambda data, w, h: (bytes(data), w, h)
        return compat, renpy, draw, original, rtt, old_scale, gl_state, saved

    def assert_restored(self, fixture):
        _, _, draw, _, rtt, scale, state, saved = fixture
        self.assertIs(rtt, draw.rtt)
        self.assertEqual(scale, (draw.draw_per_virt, draw.virt_to_draw, draw.draw_to_virt))
        self.assertEqual(saved, state)

    def test_overlap_tiles_keep_top_down_rows_alpha_and_virtual_dpi_size(self):
        fixture = self.fixture()
        compat, _, _, original, *_ = fixture
        data, width, height = compat.capture_surface(original)
        self.assertEqual((100, 80), (width, height))
        expected = bytes(value for y in range(height) for x in range(width) for value in (x, y, 30, 128))
        self.assertEqual(expected, data)
        self.assert_restored(fixture)

    def test_every_error_restores_engine_owner_dpi_and_gl_pack_state(self):
        for failure in ("preload", "native", "read", "nested"):
            with self.subTest(failure=failure):
                fixture = self.fixture(failure=failure)
                compat, _, _, original, *_ = fixture
                with self.assertRaises((ValueError, compat.Error)):
                    compat.capture_surface(original)
                self.assert_restored(fixture)

    def test_incomplete_canvas_is_rejected_instead_of_returning_black_gaps(self):
        fixture = self.fixture(tiles=[(0, 0, 64, 64)])
        compat, _, _, original, *_ = fixture
        with self.assertRaisesRegex(compat.Error, "complete canvas"):
            compat.capture_surface(original)
        self.assert_restored(fixture)

    def test_legacy_capability_requires_gl_api_and_disables_shared_gpu_transport(self):
        compat, renpy, draw, *_ = self.fixture()
        self.assertEqual("renpy7_legacy_gl", compat.capability()["adapterName"])
        self.assertFalse(compat.capability()["gpuEligible"])
        self.assertTrue(compat.supports_renderer("gl"))
        self.assertFalse(compat.supports_renderer("gl2"))
        self.assertFalse(compat.supports_renderer("angle2"))
        draw.rtt = None
        self.assertFalse(compat.supports_renderer("gl"))
        compat.version = (7, 4, 5)
        self.assertTrue(compat.supports_renderer("gl2"))
        self.assertFalse(compat.supports_renderer("gl"))

    def test_legacy_surface_upload_uses_rgba_without_double_unpremultiplication(self):
        compat, renpy, *_ = self.fixture()
        renpy.display.pgrender = types.SimpleNamespace(surface=lambda *args: object())
        image = types.SimpleNamespace(fromstring=lambda data, size, mode: (data, size, mode))
        with mock.patch.dict(sys.modules, pygame_sdl2=types.SimpleNamespace(image=image)):
            value = bytes((100, 80, 60, 128))
            self.assertEqual((value, (1, 1), "RGBA"), compat.surface_from_rgba(value, 1, 1))
            # Invoke production alpha conversion (fixture normally captures raw).
            result = type(compat).straight_surface(compat, bytes((50, 40, 30, 128)), 1, 1)
            self.assertEqual((value, (1, 1), "RGBA"), result)

    def test_legacy_raw_upload_respects_channel_order_pitch_and_unlocks(self):
        compat, renpy, *_ = self.fixture()
        memory = ctypes.create_string_buffer(bytes([77] * 24))
        locks = []
        surface = types.SimpleNamespace(_pixels_address=ctypes.addressof(memory),
            get_pitch=lambda: 12, get_shifts=lambda: (16, 8, 0, 24),
            get_masks=lambda: (0xff0000, 0xff00, 0xff, -16777216), get_bytesize=lambda: 4,
            lock=lambda: locks.append(True), unlock=lambda: locks.append(False))
        renpy.display.pgrender = types.SimpleNamespace(surface=lambda *args: surface)
        value = bytes((10, 20, 30, 128, 40, 50, 60, 255)) * 2
        with mock.patch.dict(sys.modules, pygame_sdl2=types.SimpleNamespace(image=object())):
            self.assertIs(surface, compat.surface_from_rgba(value, 2, 2))
            self.assertEqual([True, False], locks)
            row = bytes((30, 20, 10, 128, 60, 50, 40, 255)) + bytes([77] * 4)
            self.assertEqual(row * 2, memory.raw[:24])
            with self.assertRaises(compat.Error): compat.surface_from_rgba(value[:-1], 2, 2)


if __name__ == "__main__": unittest.main()
