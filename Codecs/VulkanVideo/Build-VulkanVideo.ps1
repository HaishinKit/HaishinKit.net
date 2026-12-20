param([Parameter(Mandatory)][string] $BuildRoot)
$ErrorActionPreference = 'Stop'
$BuildRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildRoot)
$dependency = Join-Path $BuildRoot 'pyroenc'
$revision = '296709361f743abf8263fff0636d481ec810e65c'
$headers = Join-Path $dependency 'vulkan-header'
$headersRevision = '8864cdc896bbc2a9b6eb36b3218fc9ef57908d77'
if (!(Test-Path -LiteralPath (Join-Path $dependency 'vulkan-header/include/vulkan/vulkan.h'))) {
    if (!(Test-Path -LiteralPath (Join-Path $dependency '.git'))) {
        git clone --no-checkout https://github.com/HansKristian-Work/pyroenc.git $dependency
        if ($LASTEXITCODE) { throw 'Could not clone PyroEnc.' }
    }
    git -C $dependency checkout --detach $revision
    if ($LASTEXITCODE) { throw 'Could not check out PyroEnc.' }
    if (!(Test-Path -LiteralPath (Join-Path $headers '.git'))) {
        git init --quiet $headers
        if ($LASTEXITCODE) { throw 'Could not initialize Vulkan-Headers.' }
    }
    git -C $headers fetch --depth 1 https://github.com/KhronosGroup/Vulkan-Headers.git $headersRevision
    if ($LASTEXITCODE) { throw 'Could not fetch Vulkan headers.' }
    git -C $headers -c advice.detachedHead=false checkout --quiet --detach $headersRevision
    if ($LASTEXITCODE) { throw 'Could not check out Vulkan headers.' }
}
if ((git -C $dependency rev-parse HEAD) -ne $revision -or
    (git -C $headers rev-parse HEAD) -ne $headersRevision) {
    throw 'The Vulkan encoder sources do not match the pinned revisions.'
}

$patch = Join-Path $PSScriptRoot 'pyroenc_hlg.patch'
git -C $dependency apply --unidiff-zero --reverse --check --quiet $patch
if ($LASTEXITCODE) {
    git -C $dependency apply --unidiff-zero $patch
    if ($LASTEXITCODE) { throw 'Could not apply PyroEnc HLG signaling patch.' }
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Visual Studio C++ x64 build tools are required.' }
$dev = Join-Path $vs 'Common7/Tools/VsDevCmd.bat'
$source = Join-Path $PSScriptRoot 'vulkan_video.cpp'
$library = Join-Path $BuildRoot 'hkvulkanvideo.dll'
$licenses = @((Join-Path $dependency 'LICENSE'), (Join-Path $headers 'LICENSES/Apache-2.0.txt'), (Join-Path $headers 'LICENSES/MIT.txt'))
$inputs = @($source, $patch, (Join-Path $dependency 'pyroenc.cpp'), (Join-Path $dependency 'pyroenc.hpp'),
    (Join-Path $dependency 'pyroenc_vk_table.inl'), $PSCommandPath)
if (!(Test-Path -LiteralPath $library) -or
    (Get-Item -LiteralPath $inputs | Where-Object LastWriteTimeUtc -gt (Get-Item -LiteralPath $library).LastWriteTimeUtc)) {
    $script = Join-Path $BuildRoot 'compile.cmd'
    $env:HK_VULKAN_VIDEO_VS = $dev
    $env:HK_VULKAN_VIDEO_SOURCE = $source
    $env:HK_VULKAN_VIDEO_PYROENC = $dependency
    @'
@echo off
call "%HK_VULKAN_VIDEO_VS%" -arch=x64 -host_arch=x64
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++17 /O2 /DNDEBUG /EHsc /MT /LD /I"%HK_VULKAN_VIDEO_PYROENC%" /I"%HK_VULKAN_VIDEO_PYROENC%\vulkan-header\include" "%HK_VULKAN_VIDEO_SOURCE%" "%HK_VULKAN_VIDEO_PYROENC%\pyroenc.cpp" /link /OUT:hkvulkanvideo.dll
'@ | Set-Content -LiteralPath $script -Encoding ascii
    Push-Location -LiteralPath $BuildRoot
    try {
        & cmd.exe /d /c compile.cmd
        if ($LASTEXITCODE) { throw 'Vulkan Video native build failed.' }
    }
    finally { Pop-Location }
}
Copy-Item -LiteralPath $licenses[0] -Destination (Join-Path $BuildRoot 'pyroenc.LICENSE')
Get-Content -LiteralPath $licenses[1],$licenses[2] |
    Set-Content -LiteralPath (Join-Path $BuildRoot 'Vulkan-Headers.LICENSE') -Encoding utf8
