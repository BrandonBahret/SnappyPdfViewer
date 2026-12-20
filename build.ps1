<#
.SYNOPSIS
    Builds (and optionally publishes or launches) Snappy PDF Viewer.

.DESCRIPTION
    Defaults to a Release build. Use -Publish to create a self-contained,
    single-file win-x64 release under .\publish\, and -Run to launch the app
    after building.

.EXAMPLE
    .\build.ps1

.EXAMPLE
    .\build.ps1 -Configuration Debug -Run

.EXAMPLE
    .\build.ps1 -Publish
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$Clean,

    [switch]$Publish,

    [switch]$Run,

    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectFile = Join-Path $projectDir 'SnappyPdfViewer.csproj'
$publishDir = Join-Path $projectDir "publish\$Runtime"

function Invoke-DotNet {
    param([Parameter(Mandatory)][string[]]$Arguments)

    Write-Host "> dotnet $($Arguments -join ' ')" -ForegroundColor Cyan
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE."
    }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET SDK was not found. Install the .NET 8 SDK and ensure "dotnet" is on PATH.'
}

Push-Location $projectDir
try {
    if ($Clean) {
        Write-Host 'Cleaning build outputs...' -ForegroundColor Yellow
        foreach ($dir in @('bin', 'obj', 'publish')) {
            $path = Join-Path $projectDir $dir
            if (Test-Path $path) {
                Remove-Item $path -Recurse -Force
            }
        }
    }

    if ($Publish) {
        Invoke-DotNet @(
            'publish', $projectFile,
            '-c', $Configuration,
            '-r', $Runtime,
            '--self-contained', 'true',
            '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-p:DebugType=none',
            '-o', $publishDir
        )
        Write-Host "Published to $publishDir" -ForegroundColor Green
        $exePath = Join-Path $publishDir 'SnappyPdfViewer.exe'
    }
    else {
        Invoke-DotNet @('build', $projectFile, '-c', $Configuration)
        Write-Host "Build succeeded ($Configuration)." -ForegroundColor Green
        $exePath = Join-Path $projectDir "bin\$Configuration\net8.0-windows\SnappyPdfViewer.exe"
    }

    if ($Run) {
        if (-not (Test-Path $exePath)) {
            throw "Built executable not found at $exePath"
        }
        Write-Host "Launching $exePath" -ForegroundColor Green
        Start-Process -FilePath $exePath -WorkingDirectory (Split-Path -Parent $exePath)
    }
}
finally {
    Pop-Location
}
