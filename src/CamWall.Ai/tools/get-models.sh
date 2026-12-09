#!/bin/sh
# Downloads the CamWall AI models into src/CamWall.Ai/models (or the folder given), from their official releases.
#   tools/get-models.sh [--memryx] [--no-search] [dest]
# YOLOX-S: Apache-2.0, Megvii (https://github.com/Megvii-BaseDetection/YOLOX). See models/README.md.
# Face watch: YuNet (MIT) and SFace (Apache-2.0) from the OpenCV Zoo (https://github.com/opencv/opencv_zoo).
# Body pose: RTMPose-S (Apache-2.0, OpenMMLab MMPose, https://github.com/open-mmlab/mmpose), from OpenMMLab's ONNX zip.
# Search: SigLIP base-patch16-224 (Apache-2.0, Google; int8 ONNX export by Xenova, pinned revision) for text and
# attribute search, and Intel Open Model Zoo person-reidentification-retail-0277 (Apache-2.0 by Intel's designation; Intel
# does not disclose its training data) for find-everywhere, converted from Intel's OpenVINO IR to ONNX by
# omz-reid-to-onnx.py (needs python3 with numpy and onnx; skipped with a warning otherwise).
# Needs curl and unzip. Debian/Ubuntu: sudo apt install curl unzip python3-numpy python3-onnx (pip refuses to install
# into the system Python there); elsewhere, numpy and onnx can come from a venv (see docs/building.md).
# --no-search skips both.
# --memryx also fetches the prebuilt MemryX MX3 DFPs (yolox_s.dfp + _pre/_post.onnx, and yolox_s_rtmpose_s.dfp +
# rtmpose_s_post.onnx for pose on the module) into models/memryx/, from a CamWall
# GitHub release asset. That release is TO BE PUBLISHED: until then the default URL is a placeholder and --memryx only
# says so; compile the DFP yourself as models/README.md describes, or set CAMWALL_MX_MODELS_URL to the release base URL.
set -eu
MEMRYX=0; SEARCH=1
while [ $# -gt 0 ]; do case "$1" in --memryx) MEMRYX=1; shift;; --no-search) SEARCH=0; shift;; *) break;; esac; done
DEST=${1:-"$(dirname "$0")/../models"}
missing=""
for t in curl unzip; do command -v "$t" >/dev/null || missing="$missing $t"; done
if [ -n "$missing" ]; then
  echo "get-models.sh needs:$missing. Debian/Ubuntu: sudo apt install curl unzip python3-numpy python3-onnx" >&2
  exit 1
fi
mkdir -p "$DEST"
# On failure or Ctrl+C, remove half-downloaded files (*.part) so the next run starts clean.
cleanup() { find "$DEST" -name '*.part' -type f -exec rm -f {} + 2>/dev/null || true; }
trap 'status=$?; [ "$status" = 0 ] || cleanup; exit "$status"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Placeholder: the release that will carry the DFP (compiled with MemryX SDK 2.0.1, DFP v6.1, 4 chips). To be published.
MX_PLACEHOLDER=https://github.com/OWNER/CamWall/releases/download/models-memryx-2.0.1
MX_URL=${CAMWALL_MX_MODELS_URL:-$MX_PLACEHOLDER}

sha() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }

get() { # name url sha256-or-empty
  out="$DEST/$1"
  mkdir -p "$(dirname "$out")"
  if [ -f "$out" ] && [ -n "$3" ] && [ "$(sha "$out")" = "$3" ]; then echo "$1: already here"; return; fi
  echo "$1: downloading $2"
  curl -fsSL -o "$out.part" "$2"
  if [ -n "$3" ] && [ "$(sha "$out.part")" != "$3" ]; then rm -f "$out.part"; echo "$1: checksum mismatch" >&2; exit 1; fi
  mv -f "$out.part" "$out"
}

get yolox_s.onnx https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_s.onnx \
    c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063
get LICENSE-YOLOX.txt https://raw.githubusercontent.com/Megvii-BaseDetection/YOLOX/main/LICENSE ""
get face_detection_yunet_2023mar.onnx https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx \
    8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4
get face_recognition_sface_2021dec.onnx https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx \
    0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79
get LICENSE-YuNet.txt https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_detection_yunet/LICENSE ""
get LICENSE-SFace.txt https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_recognition_sface/LICENSE ""
get LICENSE-RTMPose.txt https://raw.githubusercontent.com/open-mmlab/mmpose/main/LICENSE ""
# RTMPose-S comes inside OpenMMLab's ONNX SDK zip: fetch it, check it, keep only the model (as rtmpose_s.onnx).
if [ -f "$DEST/rtmpose_s.onnx" ] && [ "$(sha "$DEST/rtmpose_s.onnx")" = 9aeb635b83f86aea45cf45d85798f7eba1a162de8e0d721c44e54fe5eebaf47d ]; then echo "rtmpose_s.onnx: already here"
else
  echo "rtmpose_s.onnx: downloading https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504.zip"
  curl -fsSL -o "$DEST/rtmpose_s.zip.part" "https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504.zip"
  if [ "$(sha "$DEST/rtmpose_s.zip.part")" != 7673922e531014906ca4f0f239b7e233b740146a10b632deaa2a28d45470d802 ]; then rm -f "$DEST/rtmpose_s.zip.part"; echo "rtmpose_s zip: checksum mismatch" >&2; exit 1; fi
  unzip -p "$DEST/rtmpose_s.zip.part" "20230831/rtmpose_onnx/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504/end2end.onnx" > "$DEST/rtmpose_s.onnx.part"
  rm -f "$DEST/rtmpose_s.zip.part"
  if [ "$(sha "$DEST/rtmpose_s.onnx.part")" != 9aeb635b83f86aea45cf45d85798f7eba1a162de8e0d721c44e54fe5eebaf47d ]; then rm -f "$DEST/rtmpose_s.onnx.part"; echo "rtmpose_s.onnx: checksum mismatch" >&2; exit 1; fi
  mv -f "$DEST/rtmpose_s.onnx.part" "$DEST/rtmpose_s.onnx"
fi
if [ "$SEARCH" = 1 ]; then
  SIGLIP=https://huggingface.co/Xenova/siglip-base-patch16-224/resolve/4649052661e53c7000355844105f8a1792088239
  OMZ=https://storage.openvinotoolkit.org/repositories/open_model_zoo/2023.0/models_bin/1/person-reidentification-retail-0277/FP32
  get siglip_vision.onnx "$SIGLIP/onnx/vision_model_quantized.onnx" ef14a954f3d57e1806666432bd9785004c1dc27100aa260eee0cb0f10a5de058
  get siglip_text.onnx "$SIGLIP/onnx/text_model_quantized.onnx" ad0329b1f35acc66d8953ff2559ce358da8eb0a7011794cf951523d63a4dbce2
  get siglip_tokenizer.json "$SIGLIP/tokenizer.json" 4a17c975210be5ab4c36b47d8dae4eefb866dbfb1e676e394aad85dc30a3ae08
  get LICENSE-SigLIP.txt https://www.apache.org/licenses/LICENSE-2.0.txt ""
  get omz/person-reidentification-retail-0277.xml "$OMZ/person-reidentification-retail-0277.xml" 5adcc4ff114737479ee16c1a7f525a7e8e1487d86c7ee7a1b50fcd68ee71f596
  get omz/person-reidentification-retail-0277.bin "$OMZ/person-reidentification-retail-0277.bin" 1968d1f91878813b632441c65c9d9147010d225828ae6acdbda364a2e3337315
  get LICENSE-OpenModelZoo.txt https://raw.githubusercontent.com/openvinotoolkit/open_model_zoo/master/LICENSE ""
  # Intel publishes the re-identification model as OpenVINO IR: convert it to ONNX (exact; checked against OpenVINO).
  REID="$DEST/person-reidentification-retail-0277.onnx"; REID_SHA=6f51cb819b4f99e5e12985bcbdf953af5c3c9beccce8e75d636a19ffa6e0166e
  if [ -f "$REID" ] && [ "$(sha "$REID")" = "$REID_SHA" ]; then echo "person-reidentification-retail-0277.onnx: already here"
  elif command -v python3 >/dev/null && python3 -c "import numpy, onnx" 2>/dev/null; then
    python3 -I "$(dirname "$0")/omz-reid-to-onnx.py" "$DEST/omz/person-reidentification-retail-0277.xml" "$DEST/omz/person-reidentification-retail-0277.bin" "$REID.part"
    if [ "$(sha "$REID.part")" != "$REID_SHA" ]; then echo "person-reidentification-retail-0277.onnx: converted from the checked IR, but its bytes differ from the reference build (another onnx version?). Keeping it." >&2; fi
    mv -f "$REID.part" "$REID"
  else
    echo "person-reidentification-retail-0277.onnx: needs python3 with numpy and onnx to convert Intel's IR (Debian/Ubuntu: sudo apt install python3-numpy python3-onnx; elsewhere a venv, see docs/building.md). Without it, find-everywhere compares SigLIP embeddings and colours." >&2
  fi
fi
if [ "$MEMRYX" = 1 ]; then
  if [ "$MX_URL" = "$MX_PLACEHOLDER" ]; then
    echo "The prebuilt MemryX DFP is not published yet; compile it as models/README.md describes, or set CAMWALL_MX_MODELS_URL." >&2
  else
    # SHA-256 of the build to publish (memryx 2.0.1, mx_nc --autocrop -c 4). A DFP embeds its compile time, so a
    # recompiled one has another hash; publish this build or update these hashes with the release.
    get memryx/yolox_s_rtmpose_s.dfp "$MX_URL/yolox_s_rtmpose_s.dfp" 4e69d9014a9f32f516e1a1bac06093fdb2655cf1dc3eee59886ab9e551d7434a
    get memryx/rtmpose_s_post.onnx "$MX_URL/rtmpose_s_post.onnx" ac21d01f4ec4f47334cd8d98051df7ad0d2e2cef0dec396b9adcfbb51a392a97
    get memryx/yolox_s.dfp "$MX_URL/yolox_s.dfp" 7fdc7fac9ea02377d42e54c537b9a2da58380b96a99b61a21f1d6f35b71ad628
    get memryx/yolox_s_pre.onnx "$MX_URL/yolox_s_pre.onnx" b9b44aff038fd76525b3d368987d728514ed50fdc4e551b77e1a49d3013a2f7c
    get memryx/yolox_s_post.onnx "$MX_URL/yolox_s_post.onnx" c8a83f7aaa2d45f88108341e5099a6f0dac034f3b095e44c03462aa2f6498607
  fi
fi
echo "Models are in $DEST. For the MemryX MX3, models/memryx/yolox_s.dfp comes from --memryx or from compiling it as models/README.md describes."
