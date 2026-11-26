param([string]$Folder = 'Release096')
$ErrorActionPreference = 'Stop'
if ($Folder -notmatch '^[A-Za-z0-9_-]+$') { throw 'Use a simple build folder name.' }
Push-Location $PSScriptRoot
try {
    # Rebuild runtime-specific outputs; shared incremental artifacts may come
    # from a framework-dependent development/test build.
    dotnet build AutoWeaver.csproj -c Release -r win-x64 --self-contained true --no-incremental -p:SelfContained=true -p:UseAppHost=true
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
    $destination = Join-Path $PSScriptRoot "bin\$Folder"
    dotnet publish AutoWeaver.csproj -c Release -r win-x64 --self-contained true -p:SelfContained=true -p:PublishSingleFile=false --no-build -o $destination
    if ($LASTEXITCODE -ne 0) { throw 'Release publish failed.' }
    $config = Get-Content (Join-Path $destination 'AutoWeaver.runtimeconfig.json') -Raw | ConvertFrom-Json
    if (!$config.runtimeOptions.includedFrameworks -or $config.runtimeOptions.frameworks -or $config.runtimeOptions.framework) {
        throw 'Release requires an installed runtime; do not distribute this build.'
    }
    foreach ($file in @('AutoWeaver.exe','hostfxr.dll','coreclr.dll','Assets\Tools\wireproxy.exe')) {
        if (!(Test-Path -LiteralPath (Join-Path $destination $file))) { throw "Missing release dependency: $file" }
    }
    Write-Host "Self-contained release ready: $destination"
    $bundle = Join-Path $PSScriptRoot 'bin\ProfileBundle'
    if (Test-Path -LiteralPath $bundle) {
        $profileDestination = Join-Path $destination 'Profiles'
        New-Item -ItemType Directory -Path $profileDestination -Force | Out-Null
        Get-ChildItem -LiteralPath $bundle | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $profileDestination -Recurse -Force }
        Write-Host 'Included private VPN and user-agent profiles. Keep this release private.'
    }
} finally { Pop-Location }
