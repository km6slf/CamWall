# CamWall AI models

Model files are not kept in the repository. `tools/get-models.ps1` (Windows) or `tools/get-models.sh`
(Linux, macOS) downloads them into this folder; release builds include them. CamWall AI never downloads
anything by itself.

CamWall AI looks for models in, first match wins:

1. the folder named by `CAMWALL_AI_MODELS`,
2. `<home>/models` (files an admin adds or replaces),
3. `models/` next to the program (shipped with the release).

## Files

| File | Used by | Source | Licence |
|---|---|---|---|
| `yolox_s.onnx` | ONNX Runtime backend (CPU, DirectML, CUDA, OpenVINO, CoreML) | [YOLOX 0.1.1rc0 release](https://github.com/Megvii-BaseDetection/YOLOX/releases/tag/0.1.1rc0), Megvii | Apache-2.0 |
| `memryx/yolox_s.dfp` | MemryX MX3 backend | compiled from `yolox_s.onnx` with the MemryX Neural Compiler (see below) | Apache-2.0 (the weights); the DFP is a derived work |
| `memryx/yolox_s_pre.onnx`, `memryx/yolox_s_post.onnx` | MemryX backend, host side (ONNX Runtime, CPU) | written by the compiler's `--autocrop` | as above |

`yolox_s.onnx`: SHA-256 `c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063`, 35,858,002 bytes.
Input `images` 1x3x640x640, BGR 0-255 (no normalisation), letterboxed top-left with grey 114; output
1x8400x85 (grid offsets, log sizes, objectness, 80 COCO class scores), decoded in `Inference.cs`.

Classes kept: person, bicycle, car, motorcycle, bus and truck (reported as truck), dog, and backpack,
handbag and suitcase (reported as bag).

## Licences: what may and may not ship

- YOLOX code and weights are Apache-2.0 (Copyright Megvii Inc.). Keep the licence notice with the files;
  `tools/get-models` saves it as `LICENSE-YOLOX.txt`.
- Do **not** ship Ultralytics YOLO weights (YOLOv5/v8/v11: AGPL-3.0) or YOLO-NAS weights (restrictive
  licence) as defaults. An admin may put their own model in `<home>/models` under their own licence terms,
  if it has the same input and output format.
- Later milestones add RTMPose (Apache-2.0), OSNet, SigLIP/OpenCLIP, YuNet and SFace; check each weight
  file's licence before adding it here.

## Compiling the MemryX DFP

The DFP must be compiled by the Neural Compiler release that matches the MemryX runtime installed with the module
(DFP format and runtime go together). Built and tested with:

| | Version |
|---|---|
| Windows runtime | MemryX SDK 2.0 installer ("MemryX Installer version 2.0"), `udriver` 2.10.1 (`MEMX_LIBRARY_VERSION` in `include/memx/memx.h`); accepts DFP v5 and v6 |
| Neural Compiler | `memryx` 2.0.1 (pip, Python 3.12, `--extra-index-url https://developer.memryx.com/pip`) |
| Module | MX3 M.2, 4 chips (Cascade+), 600 MHz |
| Result | `yolox_s.dfp` DFP v6.1, 9,458,503 bytes, SHA-256 `7fdc7fac9ea02377d42e54c537b9a2da58380b96a99b61a21f1d6f35b71ad628` |

The DFP embeds its compile time, so every compile has a different SHA-256; the hash above is the build measured below
(the one to publish). `yolox_s_pre.onnx` (`b9b44aff038fd765...`) and `yolox_s_post.onnx` (`c8a83f7aaa2d45f8...`) come out
byte-identical each time.

Find the runtime version with `findstr MEMX_LIBRARY_VERSION "C:\Program Files\MemryX\include\memx\memx.h"` (Windows) or
`dpkg -l memx-accl` (Linux), and install the `memryx` wheel of the same SDK release (2.0.x for runtime 2.10.x; a newer
compiler may write a DFP the older runtime rejects with "Invalid file or unsupported DFP version").

The compiler is published for Linux only (x86-64 and ARM64, Python 3.9-3.12). On Windows use WSL, and keep the venv on
the Linux file system (not under `/mnt/c`): the install pulls TensorFlow, PyTorch and CUDA wheels, about 7 GB.

```sh
python3 -m venv ~/mx
~/mx/bin/pip install --extra-index-url https://developer.memryx.com/pip 'memryx==2.0.1'
mkdir -p ~/mxbuild && cd ~/mxbuild
cp /mnt/c/<repo>/src/CamWall.Ai/models/yolox_s.onnx .      # tools/get-models fetches it (SHA-256 above)
echo N | ~/mx/bin/mx_nc -v -m yolox_s.onnx --autocrop -c 4 --dfp_fname yolox_s   # about 75 s
```

`echo N` answers the compiler's first-run question about sharing diagnostic data (it otherwise stops with an
`EOFError` when not run in a terminal). `-c 4` is the module's chip count. YOLOX-S does not fit one chip ("Resource
Mapping failed ... try using more chips"); a 2-chip build compiles (estimated 88 fps) but would not load on the 4-chip
module in direct mode, so use `-c 4`.

`--autocrop` writes:

- `yolox_s.dfp`: the network body, input `503` 1x12x320x320, nine outputs (per stride 8/16/32: class scores 80,
  box 4, objectness 1; e.g. `785` 1x80x80x80). Compiler estimate 229 fps.
- `yolox_s_pre.onnx`: YOLOX's Focus space-to-depth (8 Slice + Concat), `images` 1x3x640x640 -> `503`.
- `yolox_s_post.onnx`: Sigmoid on scores and objectness, Concat, Reshape, Transpose -> `output` 1x8400x85, the same
  tensor the full ONNX model produces, so `Yolox.Decode` is shared with the ONNX backend.
- `yolox_s_crop.onnx` (not needed at run time).

Copy `yolox_s.dfp`, `yolox_s_pre.onnx` and `yolox_s_post.onnx` into `models/memryx/`. `tools/get-models -MemryX`
(`--memryx`) will download these three from a CamWall release once one is published (to be published; the URL in the
scripts is a placeholder until then).

## Measured (MX3 4-chip, Windows 11, SDK 2.0)

- `acclBench -d yolox_s.dfp -f 1000`: 183.7 fps (about 200 fps while cool, 184 fps at 55 C). `-s` (shared through
  mxa_manager): 163.3 fps.
- `-c 1`: does not compile (see above), so there is no 1-chip figure.
- CamWall AI (`tools/mxbench`, direct mode, 640x360 frames, including host pre/post-processing and decoding): 21.5 ms
  per frame for one camera; 8 streams in flight 209 fps (4 streams 139 fps), enough for about 41 cameras at 5 fps.
  ONNX Runtime on the CPU on the same laptop: 48.7 ms per frame, 16-21 fps.
- Agreement with ONNX Runtime CPU on 50 frames of a CC0 clip with many people (Wikimedia Commons,
  "DiagonalCrosswalkYongeDundas.webm" by Raysonho, CC0): 97.1% of the CPU's 1195 boxes matched (same label, IoU >= 0.5),
  mean IoU 0.968, mean score difference 0.014; 16 MemryX-only boxes, 1 label disagreement (8-bit weights on the MX3).

`tools/mxbench` repeats the comparison: see `tools/mxbench/mxbench.csproj`.

## Shared and direct mode

CamWall AI opens the DFP in shared mode through mxa_manager (`MxaManagerSvc` on Windows, 127.0.0.1:10000), so other
programs can use the module too. When the manager cannot be reached it falls back to direct mode (the runtime's
`ignore_server`), which uses the module exclusively; `CAMWALL_AI_MX_MODE=direct|shared|shared-only` forces a mode and
`CAMWALL_AI_MX_STREAMS` sets the frames in flight (default 8 direct, 1 shared). Shared mode uses one stream because
mxa_manager from SDK 2.0 on Windows crashed (access violation in MSVCP140.dll) when `acclBench -s -m -n 4` ran four
streams through it; the service then stays stopped until restarted (`Start-Service MxaManagerSvc`, as administrator).
