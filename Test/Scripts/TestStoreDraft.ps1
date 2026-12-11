$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('ericworkhub-store-draft-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$package = Join-Path $fixture 'EricWorkHub_1.0.0_x64.msix'
$notesPath = Join-Path $fixture '.releasenote.md'
$notesUrl = 'https://github.com/EricZhang233/EricWorkHub/blob/deadbeef/.releasenote.md'
$upload = Join-Path $PSScriptRoot '../../.github/scripts/UploadStoreDraft.ps1'
$secrets = @{
    AZURE_AD_TENANT_ID = '00000000-0000-0000-0000-000000000001'
    AZURE_AD_APPLICATION_CLIENT_ID = '00000000-0000-0000-0000-000000000002'
    AZURE_AD_APPLICATION_SECRET = 'synthetic-fixture'
}
$previousEnvironment = @{}

function Invoke-RestMethod {
    param($Method,$Uri,$Headers,$MaximumRedirection,$TimeoutSec,$ContentType,$Body,[switch]$AsHashtable)
    $api = 'https://manage.devcenter.microsoft.com/v1.0/my/applications/9N7L931G375F'
    $requests.Add("$Method $Uri")
    $listings = @{'zh-cn' = @{baseListing = @{releaseNotes = 'old'}}; 'en-us' = @{baseListing = @{releaseNotes = 'English'}}}
    $existing = @(
        @{fileName = 'older-x64.msix'; architecture = 'x64'; version = if ($scenario -eq 'same') {'1.0.0.0'} else {'0.9.0.0'}; fileStatus = 'Uploaded'},
        @{fileName = 'arm64.msix'; architecture = 'ARM64'; version = '0.9.0.0'; fileStatus = 'Uploaded'}
    )
    switch ("$Method $Uri") {
        "Post https://login.microsoftonline.com/$($secrets.AZURE_AD_TENANT_ID)/oauth2/token" {
            if ($Body.resource -ne 'https://manage.devcenter.microsoft.com') { throw 'Wrong Entra resource' }
            return @{access_token = 'synthetic-token'}
        }
        "Get $api" {
            return @{
                id = '9N7L931G375F'
                lastPublishedApplicationSubmission = if ($scenario -ne 'first') { @{id = '41'} }
                pendingApplicationSubmission = if ($scenario -eq 'pending') { @{id = '49'} }
            }
        }
        "Get $api/submissions/41" { return @{id = '41'; pricing = @{priceId = 'Free'}; listings = $listings; applicationPackages = $existing} }
        "Post $api/submissions" { return @{id = '42'; status = 'PendingCommit'; pricing = @{priceId = 'Free'}; listings = $listings; applicationPackages = $existing} }
        "Put $api/submissions/42" {
            $draft = $Body | ConvertFrom-Json -AsHashtable
            if ($draft.pricing.priceId -ne 'Free' -or $draft.listings.'en-us'.baseListing.releaseNotes -ne 'English') { throw 'Unrelated draft metadata changed' }
            $expectedNotes = $draft.listings.'zh-cn'.baseListing.releaseNotes
            if ($expectedNotes.Length -gt 1500 -or !$expectedNotes.EndsWith($notesUrl)) { throw 'Truncated Store notes are missing their source link' }
            if ($draft.applicationPackages[0].fileStatus -ne 'PendingDelete' -or $draft.applicationPackages[1].fileStatus -ne 'Uploaded' -or
                $draft.applicationPackages[2].fileName -ne 'EricWorkHub_1.0.0_x64.msix' -or $draft.applicationPackages[2].fileStatus -ne 'PendingUpload') {
                throw 'Unexpected draft package changes'
            }
            $draft.id = '42'
            $draft.status = 'PendingCommit'
            $draft.fileUploadUrl = 'https://fixture.blob.core.windows.net/ingestion/run?fixture=yes'
            return $draft
        }
        default { throw "Unexpected API request: $Method $Uri" }
    }
}

function Invoke-WebRequest {
    param($Method,$Uri,$Headers,$ContentType,$InFile,$MaximumRedirection,$TimeoutSec,$MaximumRetryCount,$RetryIntervalSec)
    if ($Method -ne 'Put' -or $Uri.Host -ne 'fixture.blob.core.windows.net' -or $Headers.'x-ms-blob-type' -ne 'BlockBlob') {
        throw 'Unexpected blob request'
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($InFile)
    try {
        if ($zip.Entries.Count -ne 1 -or !$zip.GetEntry('EricWorkHub_1.0.0_x64.msix')) { throw 'Invalid Store upload archive' }
    } finally { $zip.Dispose() }
    $requests.Add('Put blob')
}

try {
    $zip = [IO.Compression.ZipFile]::Open($package, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($zip.CreateEntry('AppxManifest.xml').Open())
        try {
            $writer.Write('<Package><Identity Name="23691EricZhang233.EricWorkHub" Publisher="CN=338BC068-7474-4742-BBEC-0B47DE5CFFFD" Version="1.0.0.0" ProcessorArchitecture="x64" /></Package>')
        } finally { $writer.Dispose() }
    } finally { $zip.Dispose() }
    [IO.File]::WriteAllText($notesPath, (("Release note line.`n") * 130))
    foreach ($name in $secrets.Keys) {
        $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $secrets[$name])
    }
    $requests = [Collections.Generic.List[string]]::new()
    $scenario = 'ok'
    & $upload -PackagePath $package -NotesPath $notesPath -NotesUrl $notesUrl
    if ($requests.Count -ne 6 -or $requests[-1] -ne 'Put blob' -or ($requests -match '/commit|^Delete ')) {
        throw 'Expected package upload to stop at the draft'
    }
    foreach ($scenario in 'first','pending','same') {
        $requests.Clear()
        $expected = @{first = 'first publication'; pending = 'pending submission'; same = 'or higher is already published'}[$scenario]
        try {
            & $upload -PackagePath $package -NotesPath $notesPath -NotesUrl $notesUrl
            throw 'Unexpectedly proceeded with the upload'
        } catch {
            if ($_.Exception.Message -notlike "*$expected*") { throw }
        }
        if ($requests -match '^Put |^Post https://manage') { throw "Unexpected Partner Center mutation for $scenario" }
    }
    Write-Output 'PASS Store draft upload, release notes, draft preservation, and version safeguards'
} finally {
    foreach ($name in $previousEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name]) }
    foreach ($path in $notesPath,$package) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($fixture)
}
