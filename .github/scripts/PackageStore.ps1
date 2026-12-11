[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $root 'EricWorkHub.csproj'
$makeAppx = Get-ChildItem -LiteralPath "${env:ProgramFiles(x86)}/Windows Kits/10/bin" -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+\.0$' -and [version]$_.Name -ge [version]'10.0.26100.0' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64/makeappx.exe' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1
if (!$makeAppx) { throw 'Windows SDK 10.0.26100.0 or later with MakeAppx is required' }
$makePri = Join-Path (Split-Path -Parent $makeAppx) 'makepri.exe'
if (!(Test-Path -LiteralPath $makePri -PathType Leaf)) { throw 'MakePri is required to index the Store icons' }

$cache = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'eric/ericworkhub/store'))
$stage = Join-Path $cache ([Guid]::NewGuid().ToString('N'))
$layout = Join-Path $stage 'layout'
$build = Join-Path $stage 'build'
$destination = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $layout -Force | Out-Null
try {
    $properties = @('-p:HubStoreBuild=true', "-p:ArtifactsPath=$build")
    dotnet publish $project -c Release -r win-x64 --self-contained -o $layout @properties
    if ($LASTEXITCODE -ne 0) { throw 'Store application publish failed' }

    $projectProperties = dotnet msbuild $project -nologo -p:Configuration=Release '-getProperty:Version,TargetPlatformMinVersion,PkgMicrosoft_WindowsAppSDK_Runtime' @properties
    if ($LASTEXITCODE -ne 0) { throw 'Could not read Store project properties' }
    $values = ($projectProperties | ConvertFrom-Json).Properties
    $version = [version]$values.Version
    if ($version.Major -lt 1 -or $version.Build -lt 0 -or $version.Revision -ne -1 -or
        $version.Major -gt 65535 -or $version.Minor -gt 65535 -or $version.Build -gt 65535) {
        throw "Invalid Store release version in Version.cs: $version"
    }
    $assembly = Join-Path $layout 'EricWorkHub.dll'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).FileVersion -ne "$version.0") {
        throw 'Published assembly version does not match Version.cs'
    }
    foreach ($name in 'EricWorkHub.exe', 'EricWorkHub.deps.json', 'EricWorkHub.runtimeconfig.json', 'coreclr.dll', 'Microsoft.Windows.AppLifecycle.Projection.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $layout $name) -PathType Leaf)) { throw "Missing Store payload file: $name" }
    }
    if (Get-ChildItem -LiteralPath $layout -Recurse -File | Where-Object Name -Match '^(EricWorkHub[._](Update|Setup)|Uninstall\.exe$)|\.appinstaller$') {
        throw 'Store payload contains a standalone installer or updater'
    }

    [xml]$manifest = Get-Content -Raw -LiteralPath (Join-Path $root 'Components/Store/Package.appxmanifest')
    $manifest.Package.Identity.Version = "$version.0"
    if ($manifest.Package.Dependencies.TargetDeviceFamily.MinVersion -ne $values.TargetPlatformMinVersion) {
        throw 'MSIX minimum version does not match the application project'
    }

    $runtimeDirectory = Join-Path $values.PkgMicrosoft_WindowsAppSDK_Runtime 'tools/MSIX/win10-x64'
    $framework = @(Get-ChildItem -LiteralPath $runtimeDirectory -Filter 'Microsoft.WindowsAppRuntime.*.msix' -File |
        Where-Object BaseName -Match '^Microsoft\.WindowsAppRuntime\.\d+\.\d+$')
    if ($framework.Count -ne 1) { throw 'Expected one stable x64 Windows App Runtime framework package' }
    $zip = [IO.Compression.ZipFile]::OpenRead($framework[0].FullName)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open())
        try { [xml]$frameworkManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $zip.Dispose() }
    $frameworkIdentity = $frameworkManifest.Package.Identity
    $dependency = $manifest.CreateElement('PackageDependency', $manifest.DocumentElement.NamespaceURI)
    $dependency.SetAttribute('Name', $frameworkIdentity.Name)
    $dependency.SetAttribute('Publisher', $frameworkIdentity.Publisher)
    $dependency.SetAttribute('MinVersion', $frameworkIdentity.Version)
    [void]$manifest.Package.Dependencies.AppendChild($dependency)
    $manifest.Save((Join-Path $layout 'AppxManifest.xml'))

    Add-Type -AssemblyName System.Drawing.Common
    $assets = Join-Path $layout 'StoreAssets'
    New-Item -ItemType Directory -Path $assets | Out-Null
    $logos = [ordered]@{ StoreLogo = 50; Square150x150Logo = 150; Square44x44Logo = 44 }
    $targetSizes = 16, 20, 24, 30, 32, 36, 40, 44, 48, 60, 64, 72, 80, 96, 256
    foreach ($size in $targetSizes) { $logos["Square44x44Logo.targetsize-$size"] = $size }
    $icon = [Drawing.Icon]::new((Join-Path $root 'ico.ico'), 256, 256)
    try {
        $bitmap = $icon.ToBitmap()
        try {
            foreach ($logo in $logos.GetEnumerator()) {
                $image = [Drawing.Bitmap]::new($logo.Value, $logo.Value)
                try {
                    $graphics = [Drawing.Graphics]::FromImage($image)
                    try {
                        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                        $graphics.DrawImage($bitmap, 0, 0, $logo.Value, $logo.Value)
                    } finally { $graphics.Dispose() }
                    $image.Save((Join-Path $assets ($logo.Key + '.png')), [Drawing.Imaging.ImageFormat]::Png)
                } finally { $image.Dispose() }
            }
        } finally { $bitmap.Dispose() }
    } finally { $icon.Dispose() }

    foreach ($size in $targetSizes) {
        $name = "Square44x44Logo.targetsize-$size"
        $source = Join-Path $assets "$name.png"
        foreach ($theme in 'unplated', 'lightunplated') {
            Copy-Item -LiteralPath $source -Destination (Join-Path $assets "${name}_altform-$theme.png")
        }
    }

    $priConfig = Join-Path $stage 'priconfig.xml'
    $priConfigResult = & $makePri createconfig /cf $priConfig /dq en-US /pv 10.0.0
    if ($LASTEXITCODE -ne 0) { throw "MakePri configuration failed:`n$($priConfigResult -join "`n")" }
    [xml]$indexConfig = Get-Content -Raw -LiteralPath $priConfig
    $packaging = $indexConfig.DocumentElement.SelectSingleNode('packaging')
    if ($packaging) { [void]$indexConfig.DocumentElement.RemoveChild($packaging) }
    $indexConfig.Save($priConfig)
    $pri = Join-Path $layout 'resources.pri'
    $priResult = & $makePri new /pr $layout /cf $priConfig /mn (Join-Path $layout 'AppxManifest.xml') /of $pri
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $pri -PathType Leaf)) {
        throw "MakePri indexing failed:`n$($priResult -join "`n")"
    }

    $name = "EricWorkHub_$($version)_x64.msix"
    $package = Join-Path $stage $name
    $packResult = & $makeAppx pack /d $layout /p $package
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx packaging failed:`n$($packResult -join "`n")" }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -LiteralPath $package -Destination (Join-Path $destination $name)
    Write-Output "Store package: $(Join-Path $destination $name)"
} finally {
    $resolved = [IO.Path]::GetFullPath($stage)
    if ([IO.Path]::GetDirectoryName($resolved) -ne $cache) { throw 'Unsafe Store staging path' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
