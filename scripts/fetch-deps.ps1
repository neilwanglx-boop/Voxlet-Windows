<#
Downloads the sherpa-onnx speech runtime into lib\ (needed once before the first build).

Only two packages are fetched from nuget.org: the managed wrapper and the Windows x64 native libraries.
Restoring the official package through NuGet would also pull the Android, Linux and macOS runtimes.
Both downloads are checked against pinned SHA-512 hashes.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$lib = Join-Path $root "lib"
$version = "2.0.0"
$packages = @(
    @{ Id = "org.k2fsa.sherpa.onnx"; Sha512 = "d9aafb094407b2c98155ea76f296943de81fe8f1d3464e8575d8a3af9dde35ad854321d660158cbbad768c2e629916aaf0f05a0a3842e97a246c0ce7e5daa6ae";
       Files = @{ "lib/net10.0/sherpa-onnx.dll" = "sherpa-onnx.dll" } },
    @{ Id = "org.k2fsa.sherpa.onnx.runtime.win-x64"; Sha512 = "b196bd6b5de94e48234f7f0308d99541b610936237a1ac3fcf3a95851134caf9aa5bdb0c09954e7464173a9bddc7488cccc08b0d74e9e1427e481097effdf915";
       Files = @{ "runtimes/win-x64/native/onnxruntime.dll" = "native/onnxruntime.dll"; "runtimes/win-x64/native/sherpa-onnx-c-api.dll" = "native/sherpa-onnx-c-api.dll" } }
)

Add-Type -AssemblyName System.IO.Compression.FileSystem
$temp = Join-Path ([IO.Path]::GetTempPath()) ("voiceinput-deps-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $temp | Out-Null
New-Item -ItemType Directory -Force (Join-Path $lib "native") | Out-Null
try {
    foreach ($package in $packages) {
        $file = Join-Path $temp "$($package.Id).nupkg"
        $url = "https://api.nuget.org/v3-flatcontainer/$($package.Id)/$version/$($package.Id).$version.nupkg"
        Write-Host "下载 $($package.Id) $version …"
        Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing
        $hash = (Get-FileHash $file -Algorithm SHA512).Hash.ToLowerInvariant()
        if ($hash -ne $package.Sha512) { throw "$($package.Id) 校验失败：$hash" }
        $zip = [IO.Compression.ZipFile]::OpenRead($file)
        try {
            foreach ($entry in $package.Files.GetEnumerator()) {
                $source = $zip.GetEntry($entry.Key)
                if (-not $source) { throw "$($package.Id) 里找不到 $($entry.Key)" }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($source, (Join-Path $lib $entry.Value), $true)
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    Write-Host "完成：$lib"
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
