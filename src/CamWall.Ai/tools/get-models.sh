#!/bin/sh
# Downloads the CamWall AI models into src/CamWall.Ai/models (or the folder given), from their official releases.
#   tools/get-models.sh [--memryx] [dest]
# YOLOX-S: Apache-2.0, Megvii (https://github.com/Megvii-BaseDetection/YOLOX). See models/README.md.
# Face watch: YuNet (MIT) and SFace (Apache-2.0) from the OpenCV Zoo (https://github.com/opencv/opencv_zoo).
# --memryx also fetches the prebuilt MemryX MX3 DFP (yolox_s.dfp + _pre/_post.onnx) into models/memryx/, from a CamWall
# GitHub release asset. That release is TO BE PUBLISHED: until then the default URL is a placeholder and --memryx only
# says so; compile the DFP yourself as models/README.md describes, or set CAMWALL_MX_MODELS_URL to the release base URL.
set -eu
MEMRYX=0
if [ "${1:-}" = "--memryx" ]; then MEMRYX=1; shift; fi
DEST=${1:-"$(dirname "$0")/../models"}
mkdir -p "$DEST"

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
get face_detection_yunet_2023mar.onnx https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx \n    8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4
get face_recognition_sface_2021dec.onnx https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx \n    0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79
get LICENSE-YuNet.txt https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_detection_yunet/LICENSE ""
get LICENSE-SFace.txt https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_recognition_sface/LICENSE ""
if [ "$MEMRYX" = 1 ]; then
  if [ "$MX_URL" = "$MX_PLACEHOLDER" ]; then
    echo "The prebuilt MemryX DFP is not published yet; compile it as models/README.md describes, or set CAMWALL_MX_MODELS_URL." >&2
  else
    # SHA-256 of the build to publish (memryx 2.0.1, mx_nc --autocrop -c 4). A DFP embeds its compile time, so a
    # recompiled one has another hash; publish this build or update these hashes with the release.
    get memryx/yolox_s.dfp "$MX_URL/yolox_s.dfp" 7fdc7fac9ea02377d42e54c537b9a2da58380b96a99b61a21f1d6f35b71ad628
    get memryx/yolox_s_pre.onnx "$MX_URL/yolox_s_pre.onnx" b9b44aff038fd76525b3d368987d728514ed50fdc4e551b77e1a49d3013a2f7c
    get memryx/yolox_s_post.onnx "$MX_URL/yolox_s_post.onnx" c8a83f7aaa2d45f88108341e5099a6f0dac034f3b095e44c03462aa2f6498607
  fi
fi
echo "Models are in $DEST. For the MemryX MX3, models/memryx/yolox_s.dfp comes from --memryx or from compiling it as models/README.md describes."
