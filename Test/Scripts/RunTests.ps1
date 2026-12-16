param([string]$NuGetAudit = 'true')
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Push-Location $root
try {
    foreach ($script in Get-ChildItem -LiteralPath (Join-Path $root '.github'), (Join-Path $root 'Test'), (Join-Path $root 'installer') -Recurse -File | Where-Object Extension -in '.ps1', '.psm1') {
        $tokens = $null
        $syntaxErrors = $null
        [void][Management.Automation.Language.Parser]::ParseFile($script.FullName, [ref]$tokens, [ref]$syntaxErrors)
        if ($syntaxErrors.Count) { throw "PowerShell syntax error: $($script.FullName): $syntaxErrors" }
        if ($tokens.Where({ $_.Kind -eq 'Comment' }).Count) { throw "PowerShell comment found: $($script.FullName)" }
    }
    Write-Output 'PASS PowerShell syntax and no-comment policy'
    if (!$NuGetAudit) { $NuGetAudit = 'true' }
    dotnet restore Test/Regression.csproj --ignore-failed-sources "-p:NuGetAudit=$NuGetAudit"
    if ($LASTEXITCODE -ne 0) { throw 'Test dependency restore failed' }
    dotnet build EricWorkHub.csproj -c Debug --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Debug build failed' }
    dotnet run --project Test/Regression.csproj -c Debug --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Core regression failed' }
} finally { Pop-Location }
