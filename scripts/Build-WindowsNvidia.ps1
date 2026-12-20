# Windows x64 NVDEC (AVC / HEVC / AV1) and NVENC (AV1 and HEVC Main10 HLG, reordered H.264 and HEVC). Driver DLLs stay on the host.
param(
    [Parameter(Mandatory)][string] $BuildRoot,
    [string] $CMake,
    [string] $HeaderArchive
)
$ErrorActionPreference = 'Stop'
if ([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64' -or
    ![Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
    throw 'Use an x64 Windows PowerShell host.'
}
if (!$CMake) {
    $CMake = Get-Command cmake.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty Source
    if (!$CMake) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        if (Test-Path -LiteralPath $vswhere) {
            $CMake = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.CMake.Project -find 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe' |
                Select-Object -First 1
        }
    }
}
if (!$CMake) { throw 'Install Visual Studio 2022 C++ Build Tools with CMake.' }

$root = (New-Item -ItemType Directory -Force -Path $BuildRoot).FullName
$tag = 'n12.2.72.0'
$sha = 'dbeaec433d93b850714760282f1d0992b1254fc3b5a6cb7d76fc1340a1e47563'
$lock = [IO.File]::Open((Join-Path $root 'build.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (!$HeaderArchive) {
        $HeaderArchive = Join-Path $root "nv-codec-headers-$tag.tar.gz"
        if (!(Test-Path -LiteralPath $HeaderArchive -PathType Leaf)) {
            $uri = "https://codeload.github.com/FFmpeg/nv-codec-headers/tar.gz/refs/tags/$tag"
            Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile "$HeaderArchive.partial"
            if ((Get-FileHash -Algorithm SHA256 -LiteralPath "$HeaderArchive.partial").Hash -ne $sha) {
                throw 'Unexpected nv-codec-headers download.'
            }
            Move-Item -LiteralPath "$HeaderArchive.partial" -Destination $HeaderArchive
        }
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $HeaderArchive).Hash -ne $sha) {
        throw "Expected nv-codec-headers $tag archive with SHA-256 $sha."
    }
    & tar.exe -xzf $HeaderArchive -C $root
    if ($LASTEXITCODE) { throw 'Could not extract nv-codec-headers.' }
    $headers = Join-Path $root "nv-codec-headers-$tag/include/ffnvcodec"
    $source = Join-Path $PSScriptRoot '../Codecs/Linux/native'
    # Keep an existing Release directory usable after moving the CMake sources.
    $build = Join-Path $root 'cmake-codecs'
    $release = Join-Path $root 'Release'
    & $CMake -S $source -B $build "-DCMAKE_RUNTIME_OUTPUT_DIRECTORY_RELEASE:PATH=$release" -G 'Visual Studio 17 2022' -A x64 "-DNVENC_INCLUDE_DIR=$headers" "-DNVDEC_INCLUDE_DIR=$headers"
    if ($LASTEXITCODE) { throw 'Could not configure hkvideo_hw.' }
    & $CMake --build $build --config Release --target hkvideo_hw
    if ($LASTEXITCODE) { throw 'Could not build hkvideo_hw.' }

    $notices = foreach ($file in 'nvEncodeAPI.h','dynlink_cuda.h','dynlink_cuviddec.h','dynlink_nvcuvid.h') {
        $text = [IO.File]::ReadAllText((Join-Path $headers $file))
        "$file`n" + $text.Substring(0, $text.IndexOf('*/') + 2)
    }
    [IO.File]::WriteAllText((Join-Path $root 'Release/nv-codec-headers.LICENSE'), ($notices -join "`n`n"))
}
finally { $lock.Dispose() }
