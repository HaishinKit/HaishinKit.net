param(
    [Parameter(Mandatory)][string] $BuildRoot,
    [string] $Cargo = 'cargo.exe'
)

$ErrorActionPreference = 'Stop'
# Empty checkouts and not-yet-applied patches are expected. Check native exit codes below.
$PSNativeCommandUseErrorActionPreference = $false
$BuildRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildRoot)
$source = Join-Path $BuildRoot 'pixelforge'
$wrapper = Join-Path $BuildRoot 'wrapper'
$revision = '3483eee6cc6824e687ba77f152261f4d95e5e23d'

if (!(Test-Path -LiteralPath (Join-Path $source '.git'))) {
    git init --quiet $source
    if ($LASTEXITCODE) { throw 'Could not initialize the Pixelforge checkout.' }
}
if ((git -C $source rev-parse --verify --quiet HEAD) -ne $revision) {
    git -C $source fetch --depth 1 https://github.com/hgaiser/pixelforge.git $revision
    if ($LASTEXITCODE) { throw 'Could not fetch the pinned Pixelforge revision.' }
    git -C $source -c advice.detachedHead=false checkout --quiet --detach $revision
    if ($LASTEXITCODE) { throw 'Could not check out Pixelforge.' }
}
$lib = Join-Path $source 'src/lib.rs'
if (!(Select-String -LiteralPath $lib -Pattern '^mod haishin_av1_color;$' -Quiet)) {
    Add-Content -LiteralPath $lib -Value @('', 'mod haishin_av1_color;', 'pub use haishin_av1_color::haishin_av1_color;')
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'pixelforge_color.rs') -Destination (Join-Path $source 'src/haishin_av1_color.rs')
$patch = Join-Path $PSScriptRoot 'pixelforge_adapter.patch'
git -C $source apply --reverse --check --quiet $patch
if ($LASTEXITCODE) {
    git -C $source apply $patch
    if ($LASTEXITCODE) { throw 'Could not apply the Pixelforge adapter selection patch.' }
}
$patch = Join-Path $PSScriptRoot 'pixelforge_input.patch'
git -C $source apply --reverse --check --quiet $patch
if ($LASTEXITCODE) {
    git -C $source apply $patch
    if ($LASTEXITCODE) { throw 'Could not apply the Pixelforge encoder sharing patch.' }
}
New-Item -ItemType Directory -Path (Join-Path $wrapper 'src') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Cargo.toml'),(Join-Path $PSScriptRoot 'Cargo.lock') -Destination $wrapper
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'lib.rs') -Destination (Join-Path $wrapper 'src/lib.rs')
$manifest = Join-Path $wrapper 'Cargo.toml'
$target = Join-Path $BuildRoot 'target'
& $Cargo build --manifest-path $manifest --target-dir $target --target x86_64-pc-windows-msvc --locked --release
if ($LASTEXITCODE) { throw 'Vulkan AV1 build failed.' }
Copy-Item -LiteralPath (Join-Path $target 'x86_64-pc-windows-msvc/release/hkvulkanav1.dll') -Destination (Join-Path $BuildRoot 'hkvulkanav1.dll')

$previousOutputEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $metadata = & $Cargo metadata --manifest-path $manifest --format-version 1 --locked --filter-platform x86_64-pc-windows-msvc
}
finally { [Console]::OutputEncoding = $previousOutputEncoding }
if ($LASTEXITCODE) { throw 'Unable to read the Vulkan AV1 component licenses.' }
$notices = foreach ($package in (($metadata -join [Environment]::NewLine | ConvertFrom-Json).packages |
        Where-Object { $_.name -ne 'hkvulkanav1' } | Sort-Object name,version)) {
    "===== $($package.name) $($package.version) [$($package.license)] ====="
    $packageDir = Split-Path -Parent $package.manifest_path
    Get-ChildItem -LiteralPath $packageDir -File | Where-Object Name -Match '^(LICENSE|COPYING|NOTICE)' |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Encoding UTF8 }
    ''
}
$notices | Set-Content -LiteralPath (Join-Path $BuildRoot 'Vulkan-AV1.LICENSE') -Encoding utf8
