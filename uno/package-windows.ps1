<#
.SYNOPSIS
    Build the Windows release bundles (slim and portable).

.DESCRIPTION
    slim     - framework-dependent; requires the .NET 10 Desktop Runtime and
               a Windows App Runtime 2.x (2.5.1 or later, x64).
    portable - self-contained; no runtime installation required.

    Run this on Windows from a clean checkout of the release commit.
#>
param(
    [string]$Version = "",
    [string]$ExpectedVersion = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path $PSScriptRoot
$project = Join-Path $root "uno\RapooControl\RapooControl.csproj"
$dist = Join-Path $root "dist"

$projectVersion = (Select-String -Path $project -Pattern '<Version>([^<]+)</Version>' |
    Select-Object -First 1).Matches[0].Groups[1].Value
if (-not $projectVersion) {
    throw "Could not read the app version from $project"
}
if (-not $Version) {
    $Version = $projectVersion
}
if ($Version -ne $projectVersion) {
    throw "Requested version $Version does not match the project version $projectVersion."
}
if ($ExpectedVersion -and $ExpectedVersion -ne $projectVersion) {
    throw "Project version $projectVersion does not match the expected $ExpectedVersion."
}
$dotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}

$sevenZip = Join-Path $env:ProgramFiles "7-Zip\7z.exe"
if (-not (Test-Path $sevenZip)) {
    $sevenZip = "7z"
}

$prefix = "rapoo-control-uno-v$Version-windows-amd64"
$common = @(
    "-f", "net10.0-windows10.0.26100",
    "-c", "Release",
    "-p:Version=$Version",
    "-p:InformationalVersion=$Version",
    "-p:ApplicationDisplayVersion=$Version"
)

function Publish-Bundle {
    param(
        [string]$Name,
        [string]$Profile,
        [bool]$SelfContained,
        [bool]$WindowsAppSdkSelfContained
    )

    $out = Join-Path $dist $Name
    if (Test-Path $out) {
        Remove-Item $out -Recurse -Force
    }

    # Each bundle must build its own PRI. The slim (framework-dependent) and
    # portable (self-contained) publishes share the same intermediate path, and
    # an incremental reuse leaves the portable with the slim's 27 KB PRI.
    $obj = Join-Path $root "uno\RapooControl\obj"
    if (Test-Path $obj) {
        Remove-Item $obj -Recurse -Force
    }

    Write-Host "==> $Name"
    & $dotnet publish $project @common `
        "-p:PublishProfile=$Profile" `
        "-p:SelfContained=$($SelfContained.ToString().ToLower())" `
        "-p:WindowsAppSDKSelfContained=$($WindowsAppSdkSelfContained.ToString().ToLower())" `
        "-p:PublishReadyToRun=false" `
        "-p:PublishTrimmed=false" `
        "-o" $out
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $Name"
    }

    # A self-contained build must carry the merged WinUI resources; v1.6.0
    # shipped a 27 KB PRI and crashed. A framework-dependent build loads them
    # from the installed Windows App Runtime instead.
    if ($WindowsAppSdkSelfContained) {
        $pri = Join-Path $out "RapooControl.pri"
        if (-not (Test-Path $pri) -or (Get-Item $pri).Length -lt 1000000) {
            throw "$Name`: RapooControl.pri lacks the WinUI resources. Keep the direct Microsoft.WindowsAppSDK reference."
        }
    }

    Copy-Item (Join-Path $root "README.md") $out
    Copy-Item (Join-Path $root "LICENSE") $out

    $sevenZipPath = Join-Path $dist "$prefix-$Name.7z"
    if (Test-Path $sevenZipPath) {
        Remove-Item $sevenZipPath -Force
    }
    & $sevenZip a -t7z -m0=lzma2 -mx=9 -md=64m -mfb=64 -ms=on `
        $sevenZipPath (Join-Path $out "*") | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip failed for $Name"
    }

    $zipPath = Join-Path $dist "$prefix-$Name.zip"
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }
    Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zipPath -CompressionLevel Optimal
}

New-Item -ItemType Directory -Force -Path $dist | Out-Null

Publish-Bundle -Name "slim" -Profile "win-x64" -SelfContained $false -WindowsAppSdkSelfContained $false
Publish-Bundle -Name "portable" -Profile "win-x64-portable" -SelfContained $true -WindowsAppSdkSelfContained $true

Write-Host "==> checksums"
$assets = Get-ChildItem $dist -Filter "$prefix-*.7z" | Sort-Object Name
$assets += Get-ChildItem $dist -Filter "$prefix-*.zip" | Sort-Object Name
$lines = foreach ($asset in $assets) {
    $hash = (Get-FileHash $asset.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($asset.Name)"
}
# LF only: the combined manifest must verify with both sha256sum and shasum.
[IO.File]::WriteAllText(
    (Join-Path $dist "checksums-windows.txt"),
    (($lines -join "`n") + "`n"))

Get-ChildItem $dist -Filter "$prefix-*" | Format-Table Name, Length
