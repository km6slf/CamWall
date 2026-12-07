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
| `rtmpose_s.onnx` | body pose on ONNX Runtime (GPU or CPU), `Pose.cs` | [RTMPose-S body7 256x192, OpenMMLab ONNX SDK zip](https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504.zip) ([MMPose RTMPose](https://github.com/open-mmlab/mmpose/tree/main/projects/rtmpose)) | Apache-2.0 |
| `memryx/yolox_s_rtmpose_s.dfp` | MemryX backend: YOLOX-S (model 0) and the RTMPose-S body (model 1) in one DFP | compiled together with the Neural Compiler (see below) | Apache-2.0 (both weights); derived work |
| `memryx/rtmpose_s_post.onnx` | RTMPose-S's SimCC head on the host (ONNX Runtime, CPU), after the MX3 part | cut from `rtmpose_s.onnx` (see below) | Apache-2.0 |

`yolox_s.onnx`: SHA-256 `c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063`, 35,858,002 bytes.
Input `images` 1x3x640x640, BGR 0-255 (no normalisation), letterboxed top-left with grey 114; output
1x8400x85 (grid offsets, log sizes, objectness, 80 COCO class scores), decoded in `Inference.cs`.

Classes kept: person, bicycle, car, motorcycle, bus and truck (reported as truck), dog, and backpack,
handbag and suitcase (reported as bag).

`rtmpose_s.onnx`: `end2end.onnx` from the zip above (zip SHA-256
`7673922e531014906ca4f0f239b7e233b740146a10b632deaa2a28d45470d802`, 20,496,303 bytes; inside it
`20230831/rtmpose_onnx/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504/end2end.onnx`), saved as
`rtmpose_s.onnx`: SHA-256 `9aeb635b83f86aea45cf45d85798f7eba1a162de8e0d721c44e54fe5eebaf47d`, 21,890,172 bytes.
Exported by MMDeploy from MMPose 1.1.0 (opset 11). Input `input` Nx3x256x192 RGB, normalised with mean 123.675,
116.28, 103.53 and std 58.395, 57.12, 57.375, from a crop around the person box padded 1.25x and widened or heightened
to 3:4; outputs `simcc_x` Nx17x384 and `simcc_y` Nx17x512 (17 COCO keypoints, half-pixel bins), decoded in `Pose.cs`.
`tools/get-models` fetches the zip, checks both hashes and keeps only the model.

## Licences: what may and may not ship

- YOLOX code and weights are Apache-2.0 (Copyright Megvii Inc.). Keep the licence notice with the files;
  `tools/get-models` saves it as `LICENSE-YOLOX.txt`.
- Do **not** ship Ultralytics YOLO weights (YOLOv5/v8/v11: AGPL-3.0) or YOLO-NAS weights (restrictive
  licence) as defaults. An admin may put their own model in `<home>/models` under their own licence terms,
  if it has the same input and output format.
- RTMPose code and weights are Apache-2.0 (Copyright OpenMMLab, the MMPose repository's licence, which covers its
  model zoo); `tools/get-models` saves the notice as `LICENSE-RTMPose.txt` (SHA-256 at download time
  `aa2c6f3408169b96e5547c875deb481c91502514c1885fa0acb4b596c8909cb9`). The "body7" weights were trained on seven public
  pose datasets (COCO, AI Challenger, CrowdPose, MPII, sub-JHMDB, Halpe, PoseTrack18); OpenMMLab publishes the weights
  under Apache-2.0, but some of those datasets carry their own (some non-commercial) terms for the data itself. Do not
  use Ultralytics YOLO-pose weights (AGPL-3.0).
- Later milestones add OSNet and SigLIP/OpenCLIP; check each weight file's licence before adding it here.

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

## Pose on the MX3: one DFP with both models

The MX3 runs RTMPose-S next to YOLOX-S when both are compiled into one DFP (in direct mode one process owns the
module, so a second DFP cannot be opened beside the detector's). The MX3 does not run RTMPose's SimCC head (its GAU
attention multiplies two activations: "unsupported configuration for operator 'MatMul'"), so the model is cut after the
backbone's final convolution (`head.final_layer`, output `440`, 17x8x6): the body goes on the module, the head
(`rtmpose_s_post.onnx`, 2.7 MB) runs on the CPU. Needs memx_shim 2 (`mxs_model_*`).

```sh
cd ~/mxbuild
cp /mnt/c/<models>/rtmpose_s.onnx .
~/mx/bin/python - <<'EOF'
import onnx, onnx.utils
onnx.utils.extract_model("rtmpose_s.onnx", "rtmpose_s_body.onnx", ["input"], ["440"])
onnx.utils.extract_model("rtmpose_s.onnx", "rtmpose_s_post.onnx", ["440"], ["simcc_x", "simcc_y"])
m = onnx.load("rtmpose_s_body.onnx")                       # the module needs a fixed batch of 1
for t in list(m.graph.input) + list(m.graph.output): t.type.tensor_type.shape.dim[0].dim_value = 1
onnx.save(onnx.shape_inference.infer_shapes(m), "rtmpose_s_body.onnx")
EOF
# yolox_s_crop.onnx is what --autocrop wrote when compiling yolox_s.dfp (same yolox_s_pre/_post.onnx)
echo N | ~/mx/bin/mx_nc -v -m yolox_s_crop.onnx rtmpose_s_body.onnx -c 4 --dfp_fname yolox_s_rtmpose_s   # about 5 min
```

Model order matters: YOLOX must be model 0 and RTMPose model 1. Copy `yolox_s_rtmpose_s.dfp` and `rtmpose_s_post.onnx`
into `models/memryx/` (next to `yolox_s_pre.onnx` and `yolox_s_post.onnx`). Built with memryx 2.0.1: DFP 15,533,097
bytes, SHA-256 `4e69d9014a9f32f516e1a1bac06093fdb2655cf1dc3eee59886ab9e551d7434a` (each compile differs);
`rtmpose_s_post.onnx` SHA-256 `ac21d01f4ec4f47334cd8d98051df7ad0d2e2cef0dec396b9adcfbb51a392a97`. Compiler estimate
208.6 fps for the pair (YOLOX-S alone: 229). RTMPose-S's body alone fits on one chip.

With the combined DFP present and `"pose"` auto or memryx, CamWall AI opens it instead of `yolox_s.dfp`; with
`"pose": "off"`, `"onnx"` or `"onnx-cpu"` it opens `yolox_s.dfp` (full detector speed).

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

Pose (RTMPose-S, 40 frames of the same kind of crowd clip, 640x360, about 5 people a frame, crop preparation included):

| Where | One person | Per person, the people of a frame together |
|---|---|---|
| MX3 (`yolox_s_rtmpose_s.dfp`, direct mode) + head on the CPU | 16.6 ms | 8.4 ms (6 people: 37 ms; the module pipelines them) |
| ONNX Runtime DirectML 1.24.4, RTX 5070 Laptop (shared with a language model) | 3.7 ms | 5.5 ms (one person per run: a free batch size made DirectML 7x slower) |
| ONNX Runtime CPU (4 threads) | 10.7 ms | 11.9 ms |

Keypoints from DirectML and the CPU were identical. Detection with the combined DFP: 188 fps with 8 streams (yolox_s.dfp
alone: 219 fps, so -14%), 152 fps while pose runs flat out beside it (102 people/s); one frame 27.6 ms (25.4 ms). In
CamWall AI with two cameras at 5 fps: about 14 ms a person, 40 people/s, the pose worker about half busy.

## Shared and direct mode

CamWall AI opens the DFP in shared mode through mxa_manager (`MxaManagerSvc` on Windows, 127.0.0.1:10000), so other
programs can use the module too. When the manager cannot be reached it falls back to direct mode (the runtime's
`ignore_server`), which uses the module exclusively; `CAMWALL_AI_MX_MODE=direct|shared|shared-only` forces a mode and
`CAMWALL_AI_MX_STREAMS` sets the frames in flight (default 8 direct, 1 shared). Shared mode uses one stream because
mxa_manager from SDK 2.0 on Windows crashed (access violation in MSVCP140.dll) when `acclBench -s -m -n 4` ran four
streams through it; the service then stays stopped until restarted (`Start-Service MxaManagerSvc`, as administrator).
