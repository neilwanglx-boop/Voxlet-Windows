<# Publishes the Windows x64 app to a folder. Requires the .NET 10 SDK. #>
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'artifacts\publish')
)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet -or -not (& $dotnet --list-sdks | Where-Object { $_ -match '^10\.' })) {
    $dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet) -or -not (& $dotnet --list-sdks | Where-Object { $_ -match '^10\.' })) {
        throw 'Install the .NET 10 SDK before building Voxlet.'
    }
}

$dependencies = 'lib\sherpa-onnx.dll', 'lib\native\onnxruntime.dll', 'lib\native\sherpa-onnx-c-api.dll'
if ($dependencies | Where-Object { -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $_) -PathType Leaf) }) {
    & (Join-Path $PSScriptRoot 'scripts\fetch-deps.ps1')
}

$publish = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $publish) -and (Get-ChildItem -LiteralPath $publish -Force | Select-Object -First 1)) {
    throw "Publish directory must be new or empty: $publish"
}
$project = Join-Path $PSScriptRoot 'src\VoiceInput\VoiceInput.csproj'
& $dotnet publish $project -c Release -o $publish --nologo "-p:PathMap=$PSScriptRoot=/_/"
if ($LASTEXITCODE -ne 0) { throw 'Voxlet publish failed.' }

foreach ($file in 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $publish
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'licenses') -Destination $publish -Recurse
Write-Host "Published to $publish"
