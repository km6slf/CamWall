# Downloads the CamWall AI models into src/CamWall.Ai/models (or the folder given), from their official releases.
#   powershell -ExecutionPolicy Bypass -File tools\get-models.ps1 [-Dest <folder>] [-MemryX] [-MemryXUrl <base url>]
# YOLOX-S: Apache-2.0, Megvii (https://github.com/Megvii-BaseDetection/YOLOX). See models/README.md.
# Face watch: YuNet (MIT) and SFace (Apache-2.0) from the OpenCV Zoo (https://github.com/opencv/opencv_zoo).
# Body pose: RTMPose-S (Apache-2.0, OpenMMLab MMPose, https://github.com/open-mmlab/mmpose), from OpenMMLab's ONNX zip.
# -MemryX also fetches the prebuilt MemryX MX3 DFPs (yolox_s.dfp + _pre/_post.onnx, and yolox_s_rtmpose_s.dfp +
# rtmpose_s_post.onnx for pose on the module) into models/memryx/, from a CamWall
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
  @{ Name = "LICENSE-SFace.txt"; Url = "https://raw.githubusercontent.com/opencv/opencv_zoo/main/models/face_recognition_sface/LICENSE"; Sha256 = $null },
  @{ Name = "LICENSE-RTMPose.txt"; Url = "https://raw.githubusercontent.com/open-mmlab/mmpose/main/LICENSE"; Sha256 = $null }
)
if ($MemryX) {
  if ($MemryXUrl -eq $MemryXPlaceholder) {
    Write-Warning "The prebuilt MemryX DFP is not published yet; compile it as models/README.md describes, or pass -MemryXUrl."
  } else {
    # SHA-256 of the build to publish (memryx 2.0.1, mx_nc --autocrop -c 4). A DFP embeds its compile time, so a
    # recompiled one has another hash; publish this build or update these hashes with the release.
    $files += @(
      @{ Name = "memryx/yolox_s_rtmpose_s.dfp"; Url = "$MemryXUrl/yolox_s_rtmpose_s.dfp"; Sha256 = "4e69d9014a9f32f516e1a1bac06093fdb2655cf1dc3eee59886ab9e551d7434a" },
      @{ Name = "memryx/rtmpose_s_post.onnx"; Url = "$MemryXUrl/rtmpose_s_post.onnx"; Sha256 = "ac21d01f4ec4f47334cd8d98051df7ad0d2e2cef0dec396b9adcfbb51a392a97" },
      @{ Name = "memryx/yolox_s.dfp"; Url = "$MemryXUrl/yolox_s.dfp"; Sha256 = "7fdc7fac9ea02377d42e54c537b9a2da58380b96a99b61a21f1d6f35b71ad628" },
      @{ Name = "memryx/yolox_s_pre.onnx"; Url = "$MemryXUrl/yolox_s_pre.onnx"; Sha256 = "b9b44aff038fd76525b3d368987d728514ed50fdc4e551b77e1a49d3013a2f7c" },
      @{ Name = "memryx/yolox_s_post.onnx"; Url = "$MemryXUrl/yolox_s_post.onnx"; Sha256 = "c8a83f7aaa2d45f88108341e5099a6f0dac034f3b095e44c03462aa2f6498607" }
    )
  }
}

# RTMPose-S comes inside OpenMMLab's ONNX SDK zip: fetch it, check it, keep only the model (as rtmpose_s.onnx).
$pose = Join-Path $Dest "rtmpose_s.onnx"
if ((Test-Path $pose) -and ((Get-FileHash $pose -Algorithm SHA256).Hash.ToLower() -eq "9aeb635b83f86aea45cf45d85798f7eba1a162de8e0d721c44e54fe5eebaf47d")) { Write-Host "rtmpose_s.onnx: already here" }
else {
  $zip = Join-Path $Dest "rtmpose_s.zip.part"
  Write-Host "rtmpose_s.onnx: downloading https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504.zip"
  Invoke-WebRequest -Uri "https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504.zip" -OutFile $zip -UseBasicParsing
  $h = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
  if ($h -ne "7673922e531014906ca4f0f239b7e233b740146a10b632deaa2a28d45470d802") { Remove-Item $zip; throw "rtmpose_s zip: checksum mismatch ($h)" }
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  $z = [System.IO.Compression.ZipFile]::OpenRead($zip)
  try { [System.IO.Compression.ZipFileExtensions]::ExtractToFile($z.GetEntry("20230831/rtmpose_onnx/rtmpose-s_simcc-body7_pt-body7_420e-256x192-acd4a1ef_20230504/end2end.onnx"), "$pose.part", $true) } finally { $z.Dispose() }
  Remove-Item $zip
  $h = (Get-FileHash "$pose.part" -Algorithm SHA256).Hash.ToLower()
  if ($h -ne "9aeb635b83f86aea45cf45d85798f7eba1a162de8e0d721c44e54fe5eebaf47d") { Remove-Item "$pose.part"; throw "rtmpose_s.onnx: checksum mismatch ($h)" }
  Move-Item -Force "$pose.part" $pose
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
