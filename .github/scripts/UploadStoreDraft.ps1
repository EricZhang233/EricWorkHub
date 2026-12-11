[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$NotesPath,
    [Parameter(Mandatory)][uri]$NotesUrl
)

$ErrorActionPreference = 'Stop'
$productId = '9N7L931G375F'
$partnerCenter = 'https://manage.devcenter.microsoft.com'
$appUri = "$partnerCenter/v1.0/my/applications/$productId"
$tenantId = $env:AZURE_AD_TENANT_ID
$clientId = $env:AZURE_AD_APPLICATION_CLIENT_ID
$clientSecret = $env:AZURE_AD_APPLICATION_SECRET
if ($tenantId -notmatch '^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
    $clientId -notmatch '^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
    [string]::IsNullOrWhiteSpace($clientSecret)) {
    throw 'Configure AZURE_AD_TENANT_ID, AZURE_AD_APPLICATION_CLIENT_ID and AZURE_AD_APPLICATION_SECRET in GitHub Actions Secrets.'
}

$package = Get-Item -LiteralPath $PackagePath
if ($package.Name -cnotmatch '^EricWorkHub_\d+\.\d+\.\d+_x64\.msix$') { throw 'Expected an EricWorkHub x64 Store package.' }
$msix = [IO.Compression.ZipFile]::OpenRead($package.FullName)
try {
    $reader = [IO.StreamReader]::new($msix.GetEntry('AppxManifest.xml').Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
} finally { $msix.Dispose() }
$identity = $manifest.Package.Identity
if ($identity.Name -cne '23691EricZhang233.EricWorkHub' -or
    $identity.Publisher -cne 'CN=338BC068-7474-4742-BBEC-0B47DE5CFFFD' -or
    $identity.ProcessorArchitecture -cne 'x64' -or $identity.Version -notmatch '^\d+\.\d+\.\d+\.0$') {
    throw 'MSIX identity does not match the EricWorkHub Store product.'
}
$version = [version]$identity.Version
if ($package.Name -cne "EricWorkHub_$($version.ToString(3))_x64.msix") { throw 'MSIX filename does not match its manifest version.' }

$notes = (Get-Content -LiteralPath $NotesPath -Raw -Encoding utf8).Trim()
if (!$notes) { throw 'The release notes are empty.' }
$limit = 1500
if ($notes.Length -gt $limit) {
    $suffix = "`n`n完整更新日志：$($NotesUrl.AbsoluteUri)"
    $maxExcerpt = $limit - $suffix.Length
    if ($maxExcerpt -le 0) { throw 'The full release notes URL is too long.' }
    $lastLine = $notes.LastIndexOf("`n", $maxExcerpt)
    $end = if ($lastLine -gt 0) { $lastLine } else { $maxExcerpt }
    if ([char]::IsHighSurrogate($notes[$end - 1])) { $end-- }
    $notes = $notes.Substring(0, $end).TrimEnd() + $suffix
    Write-Output 'Uploading an excerpt with a link to the full release notes to fit the Store field.'
}

function Invoke-StoreJson([string]$Method, [string]$Uri, $Payload) {
    $request = @{
        Method = $Method
        Uri = $Uri
        Headers = @{ Authorization = "Bearer $($token.access_token)" }
        MaximumRedirection = 0
        TimeoutSec = 60
    }
    if ($null -ne $Payload) {
        $request.ContentType = 'application/json; charset=utf-8'
        $request.Body = $Payload | ConvertTo-Json -Depth 100 -Compress
    }
    try { Invoke-RestMethod @request -AsHashtable }
    catch { throw "Partner Center $Method failed (HTTP $($_.Exception.Response.StatusCode)). Check the product and application permissions." }
}

try {
    $token = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$tenantId/oauth2/token" `
        -MaximumRedirection 0 -TimeoutSec 60 -ContentType 'application/x-www-form-urlencoded' -Body @{
            grant_type = 'client_credentials'
            client_id = $clientId
            client_secret = $clientSecret
            resource = $partnerCenter
        }
} catch { throw "Microsoft Entra authentication failed (HTTP $($_.Exception.Response.StatusCode)). Check the GitHub Actions Secrets." }
if (!$token.access_token) { throw 'Microsoft Entra did not return an access token.' }

$app = Invoke-StoreJson Get $appUri
if ($app.id -cne $productId) { throw 'Partner Center returned an unexpected product.' }
$liveId = [string]$app.lastPublishedApplicationSubmission.id
if ($liveId -notmatch '^\d+$') { throw 'For the first publication, download the MSIX artifact from this run and submit it in Partner Center.' }
if ($app.pendingApplicationSubmission.id) { throw 'Partner Center already has a pending submission. This run left the existing submission intact.' }
$published = Invoke-StoreJson Get "$appUri/submissions/$liveId"
$locale = @($published.listings.Keys | Where-Object { $_ -ieq 'zh-cn' })
if ($locale.Count -ne 1 -or !$published.listings[$locale[0]].baseListing) { throw 'Add a Simplified Chinese (zh-cn) Store listing before syncing these release notes.' }
$locale = $locale[0]
if ($published.pricing.priceId -notmatch '^(Free|NotAvailable|Tier\d+)$') { throw 'Partner Center returned a price tier that cannot be sent back unchanged. Use Partner Center for this update.' }
$previousPackages = @($published.applicationPackages | Where-Object { $_.architecture -ieq 'x64' -and $_.fileStatus -ne 'PendingDelete' })
if ($previousPackages | Where-Object { $_.version -and [version]$_.version -ge $version }) {
    throw "An x64 package at version $version or higher is already published. Set a higher version in Version.cs for this update."
}

$archive = Join-Path ([IO.Path]::GetTempPath()) ("EricWorkHub-store-" + [Guid]::NewGuid().ToString('N') + '.zip')
try {
    Compress-Archive -LiteralPath $package.FullName -DestinationPath $archive -CompressionLevel NoCompression
    $draft = Invoke-StoreJson Post "$appUri/submissions"
    if ($draft.id -notmatch '^\d+$' -or $draft.status -ne 'PendingCommit') { throw 'Partner Center did not return an editable draft.' }
    $draftId = $draft.id
    $draftUri = "$appUri/submissions/$draftId"
    Write-Output "Prepared Partner Center draft $draftId."
    if (!$draft.listings[$locale].baseListing -or $draft.pricing.priceId -ne $published.pricing.priceId) {
        throw 'Partner Center did not copy the existing listing and price tier to the draft.'
    }
    foreach ($oldPackage in $draft.applicationPackages) {
        if ($oldPackage.architecture -ieq 'x64') { $oldPackage.fileStatus = 'PendingDelete' }
    }
    $draft.applicationPackages = @($draft.applicationPackages | Where-Object { $null -ne $_ }) + @{
        fileName = $package.Name
        fileStatus = 'PendingUpload'
        minimumDirectXVersion = 'None'
        minimumSystemRam = 'None'
    }
    $draft.listings[$locale].baseListing.releaseNotes = $notes
    foreach ($field in 'id','status','statusDetails','fileUploadUrl','friendlyName') { $draft.Remove($field) }
    $updated = Invoke-StoreJson Put $draftUri $draft
    if ($updated.id -ne $draftId -or $updated.status -ne 'PendingCommit' -or
        $updated.listings[$locale].baseListing.releaseNotes -cne $notes -or
        !($updated.applicationPackages | Where-Object { $_.fileName -ceq $package.Name -and $_.fileStatus -eq 'PendingUpload' })) {
        throw 'Partner Center did not confirm the package and release notes on the draft.'
    }
    $uploadUri = [uri]$updated.fileUploadUrl
    if (!$uploadUri.IsAbsoluteUri -or $uploadUri.Scheme -ne 'https' -or !$uploadUri.Host.EndsWith('.blob.core.windows.net')) {
        throw 'Partner Center returned an invalid package upload URL.'
    }
    try {
        Invoke-WebRequest -Method Put -Uri $uploadUri -Headers @{ 'x-ms-blob-type' = 'BlockBlob'; 'x-ms-version' = '2023-11-03' } `
            -ContentType 'application/zip' -InFile $archive -MaximumRedirection 0 -TimeoutSec 180 -MaximumRetryCount 2 -RetryIntervalSec 2 | Out-Null
    } catch { throw "Package upload to Partner Center draft $draftId failed (HTTP $($_.Exception.Response.StatusCode))." }
    Write-Output "EricWorkHub $version and $locale release notes uploaded to Partner Center draft $draftId. Submit it for certification in Partner Center."
} finally {
    if (Test-Path -LiteralPath $archive -PathType Leaf) { Remove-Item -LiteralPath $archive }
}
