param(
    [Parameter(Mandatory)][string]$DestinationDirectory,
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$SignCertificateThumbprint,
    [switch]$VerifyRecovery
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$esiRepository = 'https://github.com/EricZhang233/EricSoftInstaller.git'
$esiRevision = '8ff650f8fcbe345c71547ad5b26c95340a313953'
$project = Join-Path $PSScriptRoot '../EricWorkHub.csproj'
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DestinationDirectory)
$workspace = [IO.Directory]::CreateTempSubdirectory('EricWorkHub-ESI-')
try {
    $artifacts = Join-Path $workspace.FullName 'artifacts'
    dotnet build $project -c Release --artifacts-path $artifacts | Out-Host

    $esiSource = Join-Path $workspace.FullName 'esi'
    git init --quiet $esiSource
    git -C $esiSource fetch --quiet --depth=1 --no-tags $esiRepository $esiRevision
    git -C $esiSource checkout --quiet --detach $esiRevision

    $settings = @{
        Builder = Join-Path $esiSource 'build-setup.ps1'
        Config = Join-Path $PSScriptRoot 'installer.yaml'
        PayloadPath = Join-Path $artifacts 'bin/EricWorkHub/release_win-x64'
        DestinationPath = Join-Path $destination 'EricWorkHub_Setup_{version}.exe'
        VerifyRecovery = $VerifyRecovery
    }
    if ($SignCertificateThumbprint) { $settings.SignCertificateThumbprint = $SignCertificateThumbprint }
    & (Join-Path $PSScriptRoot 'BuildDependentSetup.ps1') @settings
} finally {
    $workspace.Refresh()
    if ($workspace.Exists -and $workspace.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        !($workspace.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
