# Build both Windows x64 single-file variants and a SHA-256 file for each.
# Optionally select a servicing patch for the bundled runtime only.
param([string]$RuntimeFrameworkVersion)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$dist = Join-Path $root 'dist'
$staging = Join-Path $root 'artifacts/publish'

dotnet test (Join-Path $root 'tests/V6Meter.Core.Tests') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'tests failed' }

$variants = @(
    @{ Name = 'v6meter.exe';      SelfContained = 'true'  }
    @{ Name = 'v6meter-lite.exe'; SelfContained = 'false' }
)
foreach ($variant in $variants) {
    $out = Join-Path $staging ([IO.Path]::GetFileNameWithoutExtension($variant.Name))
    $options = @()
    if ($variant.SelfContained -eq 'true' -and $RuntimeFrameworkVersion) {
        $options += "-p:RuntimeFrameworkVersion=$RuntimeFrameworkVersion"
    }

    dotnet publish (Join-Path $root 'src/V6Meter.App') -c Release -r win-x64 `
        --self-contained $variant.SelfContained -p:PublishSingleFile=true -p:DebugType=none `
        @options -o $out --nologo
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $($variant.Name)" }

    $exe = Join-Path $out 'v6meter.exe'
    $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($variant.Name)" | Set-Content -LiteralPath "$exe.sha256" -Encoding ascii
    $file = Get-Item -LiteralPath $exe
    "$($variant.Name) $($file.VersionInfo.ProductVersion) ($([math]::Round($file.Length / 1MB, 1)) MiB)"
    "SHA256 $hash"
}

# Leave the previous release in place until both publishes have succeeded.
New-Item -ItemType Directory -Force $dist | Out-Null
foreach ($variant in $variants) {
    $out = Join-Path $staging ([IO.Path]::GetFileNameWithoutExtension($variant.Name))
    $dest = Join-Path $dist $variant.Name
    Copy-Item -LiteralPath (Join-Path $out 'v6meter.exe') -Destination $dest -Force
    Copy-Item -LiteralPath (Join-Path $out 'v6meter.exe.sha256') -Destination "$dest.sha256" -Force
}
