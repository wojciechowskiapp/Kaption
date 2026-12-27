<#
Builds OpenCvSharpExtern.dll for Kaption from the official OpenCV and OpenCvSharp sources (x64, Release).
Runs in the public repository's "OpenCV build" workflow; see README.md beside this file.

  pwsh native/opencv/build.ps1 -Work D:\ocv -Out D:\out
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Work,
    [Parameter(Mandatory)] [string] $Out
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# OpenCvSharp 4.14.0.20261127, the version of the OpenCvSharp4 packages, and the OpenCV 4.14.0 it was built from.
# The three move together. A git commit id is a hash of the whole tree, so git itself refuses changed sources.
$OpenCvSharpCommit = 'd8daff7a1f66c08a28f2eaf7971c35fe45843d37'
$OpenCvCommit = '0654a42e19215ef25b1d367d822f3c630447e7c7'
# The one binary OpenCV's own build downloads: Intel IPP, ippicv_2026.0.0_win_intel64_20260630_general.zip. OpenCV
# checks an MD5 only, so its SHA-256 is pinned here.
$IppSha256 = '61defc16b76c3f3545d3113cfeec87e75b45277fca50eaf1fd450db698c0fd98'
# The compiler line of the official package (14.52.37025).
$ToolsetWanted = '14.52'

function Get-Source([string] $Name, [string] $Url, [string] $Commit) {
    $dir = Join-Path $Work $Name
    git init --quiet $dir
    git -C $dir config core.autocrlf false
    git -C $dir remote add origin $Url
    git -C $dir fetch --quiet --depth 1 origin $Commit
    git -C $dir checkout --quiet --detach FETCH_HEAD
    $head = git -C $dir rev-parse HEAD
    if ($head -ne $Commit) { throw "$Name is at $head, expected $Commit" }
    return $dir
}

foreach ($dir in $Work, $Out) {
    if ((Test-Path $dir) -and (Get-ChildItem $dir -Force)) { throw "Not empty: $dir" }
    New-Item -ItemType Directory -Force $dir | Out-Null
}
$Work = (Resolve-Path $Work).Path
$Out = (Resolve-Path $Out).Path

# ---- The compiler
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio 2026 with the x64 C++ tools is not installed' }
$toolset = (Get-Content (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$generator = @('-G', 'Visual Studio 18 2026', '-A', 'x64')
if (-not $toolset.StartsWith("$ToolsetWanted.")) {
    $nearer = Get-ChildItem (Join-Path $vs 'VC\Tools\MSVC') -Directory -Filter "$ToolsetWanted.*" | Sort-Object { [version]$_.Name } | Select-Object -Last 1
    if ($nearer) {
        $toolset = $nearer.Name
        $generator += @('-T', "version=$toolset")
    }
    else { Write-Warning "MSVC $ToolsetWanted is not on this machine, building with $toolset" }
}
$tools = Join-Path $vs "VC\Tools\MSVC\$toolset\bin\Hostx64\x64"
$compiler = (Get-Item (Join-Path $tools 'cl.exe')).VersionInfo.FileVersion
$cmake = (cmake --version)[0]
Write-Host "MSVC $toolset (cl $compiler), $cmake"

# ---- The sources
$sharp = Get-Source 'opencvsharp' 'https://github.com/shimat/opencvsharp.git' $OpenCvSharpCommit
$opencv = Get-Source 'opencv' 'https://github.com/opencv/opencv.git' $OpenCvCommit
$submodule = (git -C $sharp ls-tree HEAD opencv) -split '\s+'
if ($submodule[2] -ne $OpenCvCommit) { throw "OpenCvSharp was built from OpenCV $($submodule[2]), not from $OpenCvCommit" }

# ---- OpenCV: static, hardened, and with OpenCV's own defaults for everything that decides a pixel or the speed (IPP,
# CPU dispatch, threads), as in the official package. Only the modules and the picture formats are fewer. PNG is what
# the app reads and writes, JPEG is for its tests.
$downloads = Join-Path $Work 'downloads'
$prefix = Join-Path $Work 'opencv-install'
$formatsOff = 'TIFF', 'WEBP', 'OPENJPEG', 'JASPER', 'OPENEXR', 'AVIF', 'JPEGXL', 'SPNG', 'GDAL', 'GDCM',
    'IMGCODEC_GIF', 'IMGCODEC_HDR', 'IMGCODEC_SUNRASTER', 'IMGCODEC_PXM', 'IMGCODEC_PFM' | ForEach-Object { "-DWITH_$_=OFF" }
$partsOff = 'EXAMPLES', 'DOCS', 'TESTS', 'PERF_TESTS', 'JAVA', 'opencv_apps' | ForEach-Object { "-DBUILD_$_=OFF" }
$settingsOn = @(
    '-DBUILD_LIST=core,imgproc,imgcodecs'
    '-DBUILD_SHARED_LIBS=OFF', '-DBUILD_WITH_STATIC_CRT=ON', '-DENABLE_BUILD_HARDENING=ON', '-DWITH_IPP=ON'
    '-DBUILD_ZLIB=ON', '-DBUILD_PNG=ON', '-DBUILD_JPEG=ON', '-DENABLE_LIBJPEG_TURBO_SIMD=OFF'
    '-DWITH_FFMPEG=OFF', '-DWITH_ADE=OFF', '-DWITH_PROTOBUF=OFF'
    "-DOPENCV_DOWNLOAD_PATH=$downloads", "-DCMAKE_INSTALL_PREFIX=$prefix"
)
cmake @generator -S $opencv -B "$Work\opencv-build" @settingsOn @formatsOff @partsOff

$fetched = @(Get-ChildItem $downloads -Recurse -File | Where-Object Name -ne '.gitignore')
if ($fetched.Count -ne 1 -or (Get-FileHash $fetched[0]).Hash -ne $IppSha256) {
    throw "Unexpected downloads: $($fetched | ForEach-Object { "$($_.Name) $((Get-FileHash $_).Hash)" })"
}

cmake --build "$Work\opencv-build" --config Release --parallel $env:NUMBER_OF_PROCESSORS
cmake --install "$Work\opencv-build" --config Release

# ---- The OpenCvSharp wrapper, sources unchanged, with its own switches for the modules left out
$modulesOff = 'CONTRIB', 'STITCHING', 'CALIB3D', 'VIDEO', 'FEATURES2D', 'FLANN', 'DNN', 'ML', 'OBJDETECT', 'PHOTO',
    'BARCODE', 'HIGHGUI', 'VIDEOIO', 'INSTALL_TO_TEST' | ForEach-Object { "-DNO_$_=ON" }
$details = (Join-Path $PSScriptRoot 'version.cmake').Replace('\', '/')
$wrapper = @(
    "-DCMAKE_PREFIX_PATH=$prefix", "-DCMAKE_PROJECT_OpenCvSharpExtern_INCLUDE=$details"
    '-DCMAKE_DISABLE_FIND_PACKAGE_Tesseract=ON', '-DCMAKE_DISABLE_FIND_PACKAGE_Iconv=ON'
)
cmake @generator -S "$sharp\src" -B "$Work\wrapper-build" @wrapper @modulesOff
cmake --build "$Work\wrapper-build" --config Release --parallel $env:NUMBER_OF_PROCESSORS

$dll = Join-Path $Work 'wrapper-build\OpenCvSharpExtern\Release\OpenCvSharpExtern.dll'

if ((Get-Item $dll).VersionInfo.CompanyName -notlike 'Kaption*') { throw 'The file details (version.rc) are missing' }

# ---- What came out: OpenCV writes its settings into the library, so they are read from the file itself
$text = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($dll))
$start = $text.IndexOf('General configuration for OpenCV', [StringComparison]::Ordinal)
if ($start -lt 0) { throw 'The library holds no OpenCV build information' }
$settings = $text.Substring($start, $text.IndexOf([char]0, $start) - $start)
# These lines are the official package's own. A different one means different pixels or a slower reader.
foreach ($expected in @(
        'Baseline:\s+SSE SSE2 SSE3\r?\n'
        'Dispatched code generation:\s+SSE4_1 SSE4_2 AVX FP16 AVX2 AVX512_SKX\r?\n'
        'Algorithm Hint:\s+ALGO_HINT_ACCURATE'
        'C\+\+ flags \(Release\):[^\n]* /fp:precise [^\n]*/O2 /Ob2 /DNDEBUG'
        'To be built:\s+core imgcodecs imgproc\s*\r?\n'
        'Parallel framework:\s+Concurrency'
        'Intel IPP:\s+2026\.0\.0 '
        'Intel IPP IW:\s+sources \(2026\.0\.0\)')) {
    if ($settings -notmatch $expected) { Write-Host $settings; throw "OpenCV was built differently: no match for $expected" }
}

# Only DLLs that are part of Windows: players have no C++ runtime of ours.
$imports = @(& "$tools\dumpbin.exe" /nologo /dependents $dll | Where-Object { $_ -match '^\s+(\S+\.dll)\s*$' } | ForEach-Object { $_.Trim() })
$foreign = @($imports | Where-Object { $_ -match '^(vcruntime|msvcp|concrt|ucrtbase|api-ms-win-crt|opencv)' -or -not (Test-Path "$env:SystemRoot\System32\$_") })
if (-not $imports -or $foreign) { throw "The library needs files that are not part of Windows: $foreign" }
$exports = @(& "$tools\dumpbin.exe" /nologo /exports $dll | Where-Object { $_ -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]{8}\s+(\S+)' } | ForEach-Object { $Matches[1] })

# ---- The result
Copy-Item $dll $Out
$hash = (Get-FileHash $dll).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$Out\OpenCvSharpExtern.dll.sha256", "$hash  OpenCvSharpExtern.dll`n")
$exports | Set-Content "$Out\exports.txt"
@(
    "OpenCvSharpExtern.dll, built for Kaption"
    "sha256       $hash"
    "size         $((Get-Item $dll).Length)"
    "OpenCvSharp  $OpenCvSharpCommit"
    "OpenCV       $OpenCvCommit"
    "Intel IPP    sha256 $IppSha256"
    "MSVC         $toolset (cl $compiler)"
    "CMake        $cmake"
    "Runner image ${env:ImageOS} ${env:ImageVersion}"
    "Needs        $($imports -join ', ')"
    "Exports      $($exports.Count)"
    ''
    $settings
) | Set-Content "$Out\build-info.txt"
# Each part's licence text, for THIRD_PARTY_LICENSES.txt.
$licenses = New-Item -ItemType Directory "$Out\licenses"
Copy-Item "$prefix\etc\licenses\*" $licenses -Recurse
Copy-Item "$opencv\LICENSE" "$licenses\opencv-LICENSE"
Copy-Item "$sharp\LICENSE" "$licenses\opencvsharp-LICENSE"
Get-Content "$Out\build-info.txt" -TotalCount 11
