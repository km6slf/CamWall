# Downloads the CamWall AI models into src/CamWall.Ai/models (or the folder given), from their official releases.
#   powershell -ExecutionPolicy Bypass -File tools\get-models.ps1 [-Dest <folder>] [-MemryX] [-MemryXUrl <base url>]
# YOLOX-S: Apache-2.0, Megvii (https://github.com/Megvii-BaseDetection/YOLOX). See models/README.md.
# Face watch: YuNet (MIT) and SFace (Apache-2.0) from the OpenCV Zoo (https://github.com/opencv/opencv_zoo).
# Body pose: RTMPose-S (Apache-2.0, OpenMMLab MMPose, https://github.com/open-mmlab/mmpose), from OpenMMLab's ONNX zip.
# Search: SigLIP base-patch16-224 (Apache-2.0, Google; int8 ONNX export by Xenova, pinned revision) for text and
# attribute search, and Intel Open Model Zoo person-reidentification-retail-0277 (Apache-2.0 by Intel's designation; Intel
# does not disclose its training data) for find-everywhere, converted from Intel's OpenVINO IR to ONNX by
# omz-reid-to-onnx.py (needs Python 3 with numpy and onnx: pip install numpy onnx; skipped with a warning otherwise).
# -NoSearch skips both.
# -MemryX also fetches the prebuilt MemryX MX3 DFPs (yolox_s.dfp + _pre/_post.onnx, and yolox_s_rtmpose_s.dfp +
# rtmpose_s_post.onnx for pose on the module) into models/memryx/, from a CamWall
# GitHub release asset. That release is TO BE PUBLISHED: until then the default URL is a placeholder and -MemryX only
# says so; compile the DFP yourself as models/README.md describes, or pass -MemryXUrl (or CAMWALL_MX_MODELS_URL).
param([string]$Dest = (Join-Path $PSScriptRoot "..\models"), [switch]$MemryX, [switch]$NoSearch, [string]$MemryXUrl = $env:CAMWALL_MX_MODELS_URL)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
New-Item -ItemType Directory -Force $Dest | Out-Null
# On an error, remove half-downloaded files (*.part) so the next run starts clean.
trap { Get-ChildItem -Path $Dest -Recurse -Filter *.part -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; break }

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
$SigLip = "https://huggingface.co/Xenova/siglip-base-patch16-224/resolve/4649052661e53c7000355844105f8a1792088239"
$Omz = "https://storage.openvinotoolkit.org/repositories/open_model_zoo/2023.0/models_bin/1/person-reidentification-retail-0277/FP32"
if (-not $NoSearch) {
  $files += @(
    @{ Name = "siglip_vision.onnx"; Url = "$SigLip/onnx/vision_model_quantized.onnx"; Sha256 = "ef14a954f3d57e1806666432bd9785004c1dc27100aa260eee0cb0f10a5de058" },
    @{ Name = "siglip_text.onnx"; Url = "$SigLip/onnx/text_model_quantized.onnx"; Sha256 = "ad0329b1f35acc66d8953ff2559ce358da8eb0a7011794cf951523d63a4dbce2" },
    @{ Name = "siglip_tokenizer.json"; Url = "$SigLip/tokenizer.json"; Sha256 = "4a17c975210be5ab4c36b47d8dae4eefb866dbfb1e676e394aad85dc30a3ae08" },
    @{ Name = "LICENSE-SigLIP.txt"; Url = "https://www.apache.org/licenses/LICENSE-2.0.txt"; Sha256 = $null },
    @{ Name = "omz/person-reidentification-retail-0277.xml"; Url = "$Omz/person-reidentification-retail-0277.xml"; Sha256 = "5adcc4ff114737479ee16c1a7f525a7e8e1487d86c7ee7a1b50fcd68ee71f596" },
    @{ Name = "omz/person-reidentification-retail-0277.bin"; Url = "$Omz/person-reidentification-retail-0277.bin"; Sha256 = "1968d1f91878813b632441c65c9d9147010d225828ae6acdbda364a2e3337315" },
    @{ Name = "LICENSE-OpenModelZoo.txt"; Url = "https://raw.githubusercontent.com/openvinotoolkit/open_model_zoo/master/LICENSE"; Sha256 = $null }
  )
}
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
# Intel publishes the re-identification model as OpenVINO IR: convert it to ONNX (exact; checked against OpenVINO).
$reid = Join-Path $Dest "person-reidentification-retail-0277.onnx"
$reidSha = "6f51cb819b4f99e5e12985bcbdf953af5c3c9beccce8e75d636a19ffa6e0166e"
if (-not $NoSearch) {
  if ((Test-Path $reid) -and ((Get-FileHash $reid -Algorithm SHA256).Hash.ToLower() -eq $reidSha)) { Write-Host "person-reidentification-retail-0277.onnx: already here" }
  else {
    $py = $null
    foreach ($c in @("python", "python3", "py")) { if (Get-Command $c -ErrorAction SilentlyContinue) { & $c -c "import numpy, onnx" 2>$null; if ($LASTEXITCODE -eq 0) { $py = $c; break } } }
    if (-not $py) { Write-Warning "person-reidentification-retail-0277.onnx: needs Python 3 with numpy and onnx (pip install numpy onnx) to convert Intel's IR. Without it, find-everywhere compares SigLIP embeddings and colours." }
    else {
      & $py -I (Join-Path $PSScriptRoot "omz-reid-to-onnx.py") (Join-Path $Dest "omz/person-reidentification-retail-0277.xml") (Join-Path $Dest "omz/person-reidentification-retail-0277.bin") "$reid.part"
      if ($LASTEXITCODE -ne 0) { throw "person-reidentification-retail-0277: conversion failed" }
      $h = (Get-FileHash "$reid.part" -Algorithm SHA256).Hash.ToLower()
      if ($h -ne $reidSha) { Write-Warning "person-reidentification-retail-0277.onnx: converted from the checked IR, but its bytes differ from the reference build ($h; another onnx version?). Keeping it." }
      Move-Item -Force "$reid.part" $reid
    }
  }
}
Write-Host "Models are in $((Resolve-Path $Dest).Path). For the MemryX MX3, models/memryx/yolox_s.dfp comes from -MemryX or from compiling it as models/README.md describes."
