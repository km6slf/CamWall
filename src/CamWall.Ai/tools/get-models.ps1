# Downloads the CamWall AI models into src/CamWall.Ai/models (or the folder given), from their official releases.
#   powershell -ExecutionPolicy Bypass -File tools\get-models.ps1 [-Dest <folder>] [-MemryX] [-MemryXUrl <base url>]
# YOLOX-S: Apache-2.0, Megvii (https://github.com/Megvii-BaseDetection/YOLOX). See models/README.md.
# Face watch: YuNet (MIT) and SFace (Apache-2.0) from the OpenCV Zoo (https://github.com/opencv/opencv_zoo).
# -MemryX also fetches the prebuilt MemryX MX3 DFP (yolox_s.dfp + _pre/_post.onnx) into models/memryx/, from a CamWall
# GitHub release asset. That release is TO BE PUBLISHED: until then the default URL is a placeholder and -MemryX only
# says so; compile the DFP yourself as models/README.md describes, or pass -MemryXUrl (or CAMWALL_MX_MODELS_URL).
param([string]$Dest = (Join-Path $PSScriptRoot "..\models"), [switch]$MemryX, [string]$MemryXUrl = $env:CAMWALL_MX_MODELS_URL)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
New-Item -ItemType Directory -Force $Dest | Out-Null

# Placeholder: the release that will carry the DFP (compiled with MemryX SDK 2.0.1, DFP v6.1, 4 chips). To be published.
$MemryXPlaceholder = "https://github.com/OWNER/CamWall/releases/download/models-memryx-2.0.1"
if (-not $MemryXUrl) { $MemryXUrl = $MemryXPlaceholder }

$files = @(
  @{ Name = "yolox_s.onnx"; Url = "https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_s.onnx";
     Sha256 = "c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063" },
  @{ Name = "LICENSE-YOLOX.txt"; Url = "https://raw.githubusercontent.com/Megvii-BaseDetection/YOLOX/main/LICENSE"; Sha256 = $null },
  @{ Name = "face_detection_yunet_2023mar.onnx"; Url = "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx";
     Sha256 = "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4" },
  @{ Name = "face_recognition_sface_2021dec.onnx"; Url = "https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx";
     Sha256 = "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79" },
  @{ Name = "LICENSE-YuNet.txt"; Url = "https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_detection_yunet/LICENSE"; Sha256 = $null },
  @{ Name = "LICENSE-SFace.txt"; Url = "https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_recognition_sface/LICENSE"; Sha256 = $null }
)
if ($MemryX) {
  if ($MemryXUrl -eq $MemryXPlaceholder) {
    Write-Warning "The prebuilt MemryX DFP is not published yet; compile it as models/README.md describes, or pass -MemryXUrl."
  } else {
    # SHA-256 of the build to publish (memryx 2.0.1, mx_nc --autocrop -c 4). A DFP embeds its compile time, so a
    # recompiled one has another hash; publish this build or update these hashes with the release.
    $files += @(
      @{ Name = "memryx/yolox_s.dfp"; Url = "$MemryXUrl/yolox_s.dfp"; Sha256 = "7fdc7fac9ea02377d42e54c537b9a2da58380b96a99b61a21f1d6f35b71ad628" },
      @{ Name = "memryx/yolox_s_pre.onnx"; Url = "$MemryXUrl/yolox_s_pre.onnx"; Sha256 = "b9b44aff038fd76525b3d368987d728514ed50fdc4e551b77e1a49d3013a2f7c" },
      @{ Name = "memryx/yolox_s_post.onnx"; Url = "$MemryXUrl/yolox_s_post.onnx"; Sha256 = "c8a83f7aaa2d45f88108341e5099a6f0dac034f3b095e44c03462aa2f6498607" }
    )
  }
}

foreach ($f in $files) {
  $out = Join-Path $Dest $f.Name
  New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
  if ((Test-Path $out) -and $f.Sha256 -and ((Get-FileHash $out -Algorithm SHA256).Hash.ToLower() -eq $f.Sha256)) {
    Write-Host "$($f.Name): already here"; continue
  }
  Write-Host "$($f.Name): downloading $($f.Url)"
  $tmp = "$out.part"
  Invoke-WebRequest -Uri $f.Url -OutFile $tmp -UseBasicParsing
  if ($f.Sha256) {
    $h = (Get-FileHash $tmp -Algorithm SHA256).Hash.ToLower()
    if ($h -ne $f.Sha256) { Remove-Item $tmp; throw "$($f.Name): checksum mismatch ($h)" }
  }
  Move-Item -Force $tmp $out
}
Write-Host "Models are in $((Resolve-Path $Dest).Path). For the MemryX MX3, models/memryx/yolox_s.dfp comes from -MemryX or from compiling it as models/README.md describes."
