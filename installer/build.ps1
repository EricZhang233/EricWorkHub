param(
    [Parameter(Mandatory)][string]$DestinationDirectory,
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$SignCertificateThumbprint,
    [switch]$VerifyRecovery
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$project = Join-Path $PSScriptRoot '../EricWorkHub.csproj'
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DestinationDirectory)
$scratch = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { Join-Path $PSScriptRoot '../../.temp/EricWorkHub' }
$scratch = [IO.Directory]::CreateDirectory($scratch).FullName
$workspace = [IO.Directory]::CreateDirectory((Join-Path $scratch ('esi-' + [guid]::NewGuid().ToString('N'))))
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
try {
    $env:TEMP = $env:TMP = $workspace.FullName
    $artifacts = Join-Path $workspace.FullName 'artifacts'
    dotnet build $project -c Release --artifacts-path $artifacts | Out-Host

    $settings = @{
        Config = Join-Path $PSScriptRoot 'installer.yaml'
        PayloadPath = Join-Path $artifacts 'bin/EricWorkHub/release_win-x64'
        DestinationPath = Join-Path $destination 'EricWorkHub_Setup_{version}.exe'
        VerifyRecovery = $VerifyRecovery
    }
    if ($SignCertificateThumbprint) { $settings.SignCertificateThumbprint = $SignCertificateThumbprint }
    & "$PSScriptRoot/installer.ps1" @settings
} finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $workspace.Refresh()
    if ($workspace.Exists -and $workspace.Parent.FullName -eq $scratch -and
        !($workspace.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
