# Fills ..\runtime and ..\models from programs already on this PC, so the app needs nothing installed. Run once, before build.ps1.
param([string]$speechModel = "$HOME\whisper-models\ggml-large-v3-turbo.bin")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$run = "$root\runtime"
$python = Split-Path (python -c "import sys; print(sys.executable)")
$ffmpeg = (Get-Item (Get-Command ffmpeg).Source)
if ($ffmpeg.Target) { $ffmpeg = Get-Item $ffmpeg.Target }
if (Test-Path $run) { throw "$run already exists. Remove it first to rebuild it." }
$null = New-Item -ItemType Directory $run
function Copy-Tree($from, $to, $skip) {
    robocopy $from $to /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ @skip | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not copy $from" }
}
Copy-Item "$python\python.exe", "$python\python312.dll", "$python\python3.dll", "$python\vcruntime140.dll", "$python\vcruntime140_1.dll", "$python\LICENSE.txt" $run
Copy-Item "$env:WINDIR\System32\msvcp140.dll", "$env:WINDIR\System32\msvcp140_1.dll" $run
Copy-Tree "$python\DLLs" "$run\DLLs" @()
Copy-Tree "$python\Lib" "$run\Lib" @("$python\Lib\site-packages", "$python\Lib\test", 'idlelib', 'tkinter', 'ensurepip', 'turtledemo', 'lib2to3')
foreach ($p in 'numpy', 'numpy.libs', 'cv2', 'onnxruntime') { Copy-Tree "$python\Lib\site-packages\$p" "$run\Lib\site-packages\$p" @('tests') }
# This file makes Python ignore everything outside this folder.
Set-Content "$run\python312._pth" "Lib`nDLLs`nLib\site-packages" -Encoding Ascii
# -s: keep this PC's folder names out of the compiled files.
& "$run\python.exe" -m compileall -q -j 4 -s $run "$run\Lib" | Out-Null
Copy-Item $ffmpeg.FullName "$run\ffmpeg.exe"
$licence = Join-Path (Split-Path $ffmpeg.DirectoryName) 'LICENSE'
if (Test-Path $licence) { Copy-Item $licence "$run\ffmpeg-LICENSE.txt" }
if (-not (Test-Path "$root\models\speech.bin")) { Copy-Item $speechModel "$root\models\speech.bin" }
'{0:N0} MB in runtime' -f ((Get-ChildItem $run -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
