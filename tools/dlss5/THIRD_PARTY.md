# DLSS5 runtime attribution and integration boundary

The adapter imports the frame-stream Python interface from **DLSS 5 Visual Enhancer v7.0**, by Merserk:

- Source: https://github.com/Merserk/dlss5-visual-enhancer
- Release: https://github.com/Merserk/dlss5-visual-enhancer/releases/tag/v7.0
- Upstream Python interface: `src/core/runtime.py` (`DLSSFrameSession`, `verify_feature_18`).

The upstream project source is MIT licensed. Keep its `LICENSE` with any packaged copy. This notice does not relicense NVIDIA runtime binaries, ReShade, or RenoDX components; retain their original notices and applicable terms separately.

This is a community runtime adapter using a 1× DLAA carrier and feature-18 Neural Rendering. The bundled community universal FP16 `nvngx_dlssnr.dll` used in local experiments is **NotSigned**. The word `signed` in an upstream diagnostic line is not Authenticode verification and must not be displayed as a claim of an official, unmodified NVIDIA integration.

Runtime locations must be explicit parameters. Each helper creates a private host directory and therefore private `ReShade.ini` and `ReShade.log`; model DLLs are shared as immutable hard links when possible, with copies as the cross-volume fallback. The adapter never changes the shared model's data, attributes, or configuration. A fresh worker's initialization/create/evaluate log triplet is session-level NR evidence, not a per-frame NR counter.

The ready probe processes one synthetic 512×288 RGBA sample at native size with NR intensity 1, no extra color correction or sharpening, and verifies its returned pixels plus fresh feature-18 evidence. Passing the probe establishes current runtime readiness, not a frame-rate guarantee, animation quality, or compatibility with every Ren'Py version. The caller owns timeout and cancellation of its process tree.

Version 1.4.22 replaces the mandatory full-frame wait with asynchronous scene enhancement. Standard Ren'Py master-layer scenery and ordinary/fullscreen movies are processed while screens, text, menus and cursors use their native drawing paths. Custom content placed in screens stays native because its semantic separation from UI cannot safely be inferred. Original scenery can remain visible while a new result is prepared. A static scene reuses its verified result without recapturing pixels or running NR again. Dynamic work is bounded and stale results are discarded. Pausing displays the original scene; resuming can reuse a verified cache entry with a new presentation-control revision.

On supported Windows x64 GL2 contexts, TranslatorLab.Dlss5.Gpu.dll shares D3D12 textures with OpenGL and the existing unmodified worker through its DLS5 v1 named-pipe protocol. Pixel transfer stays on the GPU; a separate authenticated helper owns the worker, independently checks the output fence and requires fresh Feature 18 initialization/create/evaluate evidence before accepting output. Initial DLAA-only warmup is not an NR result. The protocol is not an official NVIDIA integration or cryptographic per-frame NR attestation. Contexts unable to initialize this path may use the bounded CPU RGBA compatibility transport. Native code attribution, pinned upstream revisions, the copied MIT license and remaining integration boundaries are in native/PROVENANCE.md and native/LICENSE.feeder.txt. Compiled native binaries are hash-bound to their source in the build report.

The render connection remains independent of the translation lookahead plan, media discovery and story generation. A real runtime failure ends enhancement and is reported, with bounded diagnostic journals retained for troubleshooting; it is never described as successfully enhanced original output. No engine motion vectors or depth are available in this adapter: current processing uses flat depth, zero motion and independent frame reset. Reusing static output prevents repeated static relighting, but animation/video temporal consistency and arbitrary game performance are not guaranteed.

The older asset protocol remains available for compatibility, but is not used by the 1.4.22 render connection. Working frames and recent scene caches have explicit limits; the render path does not preload or keep an entire decompressed game. These limits are not a promise about total process RSS or the driver's memory use. The following optional clip-preparation limits apply only to that older asset protocol; the render path enhances frames decoded by the game's own player.

Optional movie preparation uses the explicitly bundled FFmpeg and FFprobe executables under `bin/ffmpeg/bin`, with the original GPL license at `bin/ffmpeg/LICENSE`. It accepts only bounded silent opaque CFR clips (at most 8 seconds and 256 frames). It verifies source timestamps, processes one frame at a time and encodes a complete WebM for the engine's original playback clock. Audio, alpha, variable timing, oversized clips and late results stay on the original playback path. Bounded compressed input and output are temporarily staged in the helper's private jobs directory so the demuxer can seek and the encoder can finalize duration/index metadata. Both are removed on completion/cancellation. The output's actual frame count, timestamps, dimensions and duration are checked before complete enhanced bytes are returned to the game's RAM cache. Video processing still lacks engine motion vectors; independent per-frame NR can change lighting across frames and is not a guarantee of temporal visual consistency.

MIT License

Copyright (c) 2026 Merserk

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
