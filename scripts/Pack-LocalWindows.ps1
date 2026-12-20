#Requires -Version 7.3
[CmdletBinding(DefaultParameterSetName = 'Pack')]
param(
    [Parameter(Mandatory)][string] $NativeDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Pack')][string] $FeedDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Validate')][switch] $ValidateOnly
)

$ErrorActionPreference = 'Stop'
$native = (Resolve-Path -LiteralPath $NativeDirectory).ProviderPath

if ($ValidateOnly) {
    $libraries = @('libsrt.dll', 'libopus.dll', 'hkaom.dll', 'datachannel.dll', 'hkvpx.dll', 'libvpx.dll', 'hkrnnoise.dll')
    if (Test-Path -LiteralPath (Join-Path $native 'hkvideo_hw.dll')) { $libraries += 'hkvideo_hw.dll' }
    foreach ($name in $libraries) {
        $file = Join-Path $native $name
        $stream = [IO.File]::OpenRead($file)
        try {
            $reader = [IO.BinaryReader]::new($stream)
            if ($reader.ReadUInt16() -ne 0x5A4D) { throw "$name is not a Windows PE DLL." }
            $stream.Position = 0x3C
            $peOffset = $reader.ReadInt32()
            $stream.Position = $peOffset
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
                throw "$name is not an AMD64 DLL."
            }
            $stream.Position = $peOffset + 22
            if (($reader.ReadUInt16() -band 0x2000) -eq 0) { throw "$name is not a Windows DLL." }
        }
        finally {
            $stream.Dispose()
        }
    }
    return
}

$feed = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($FeedDirectory)
$project = Join-Path $PSScriptRoot '../HaishinKit.csharp.csproj'
$staging = Join-Path $feed ('.pack-' + [Guid]::NewGuid())
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    $codecs = Join-Path $staging 'codecs'
    $codecProject = Join-Path $PSScriptRoot '../Codecs/All/HaishinKit.Codecs.csproj'
    dotnet build $codecProject -c Release -f net10.0-windows --artifacts-path (Join-Path $staging 'sdk') -o $codecs
    if ($LASTEXITCODE -ne 0) { throw "Codec build failed ($LASTEXITCODE)." }
    $streamingProject = Join-Path $PSScriptRoot '../Streaming/All/HaishinKit.Streaming.csproj'
    dotnet build $streamingProject -c Release -f net10.0-windows --artifacts-path (Join-Path $staging 'sdk') -o $codecs
    if ($LASTEXITCODE -ne 0) { throw "Streaming build failed ($LASTEXITCODE)." }
    dotnet pack $project -c Release -o $staging "-p:HaishinKitLocalNativeDirectory=$native" "-p:HaishinKitLocalCodecDirectory=$codecs"
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed ($LASTEXITCODE)." }

    $packages = @(Get-ChildItem -LiteralPath $staging -File -Filter '*.nupkg')
    if ($packages.Count -ne 1) { throw 'Expected exactly one local NuGet package.' }
    [IO.File]::Move($packages[0].FullName, (Join-Path $feed $packages[0].Name), $true)
}
finally {
    [IO.Directory]::Delete($staging, $true)
}
