<#
.SYNOPSIS
    Adds a model or config to the Whales community list: uploads the file to the "community" release and adds its
    entry to catalog.json on the "community" branch.

.DESCRIPTION
    How the community list works, and the one-time setup of the branch and the release: community\README.md.

    For one submitted file this script:
      1. checks the details the same way Whales does (file name, kind, sizes, id, text lengths). Without -FileName
         the file is named "<Title> by <Author>.onnx" (or .cfg), because submitted exports are often just best.onnx;
      2. for a config, removes the settings that belong to the sender's PC (mouse device, board, port, capture
         method, display), and refuses it when a setting holds the wrong kind of value (text where Whales expects a
         number, for example), going by the app's defaults in Aimmy2\Class\Dictionary.cs. That is all it changes or
         checks: unlike Whales' own downloads, the website file keeps unknown keys and unchecked dropdown values, so
         look at the config before you publish it;
      3. computes the size and SHA-256 of the file that will be published;
      4. uploads it to the "community" release under a name GitHub keeps as it is (spaces become dots), then checks
         that GitHub has the same size and SHA-256; with -OnBranch a config goes to configs\ on the branch instead;
      5. adds the entry to catalog.json on the branch through the GitHub API (no local checkout needed). If that
         fails, the uploaded file is deleted again.

    -Check reads the published catalog and lists any problems. -WhatIf shows what would happen, changing nothing.
    Needs the GitHub CLI (gh), signed in with write access to the repository (gh auth login).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Add-CommunityEntry.ps1 -File "C:\in\Fortnite Body by Someone.onnx" -Kind model -Title "Fortnite body" -Game Fortnite -Author Someone -Description "Body boxes, trained on 4,000 screenshots." -ImageSize 640 -Classes enemy
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Add-CommunityEntry.ps1 -File "C:\in\Fortnite soft aim.cfg" -Kind config -Title "Fortnite soft aim" -Game Fortnite -ModelId fortnite-body
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Add-CommunityEntry.ps1 -Check
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    # The submitted .onnx or .cfg file
    [string]$File,
    [ValidateSet('model', 'config')] [string]$Kind,
    [string]$Title,
    [string]$Game,
    [string]$Author = '',
    [string]$Description = '',
    # Default: made from the title, e.g. "Fortnite body" -> fortnite-body
    [string]$Id,
    # The name Whales saves it as. Default: "<Title> by <Author>.onnx" (or .cfg), not the submitted file's name
    [string]$FileName,
    # Models: the export size (e.g. 640), or -DynamicImageSize; and what it detects
    [int]$ImageSize = 0,
    [switch]$DynamicImageSize,
    [string[]]$Classes = @(),
    # Configs: the id of the catalog model it was made for
    [string]$ModelId,
    [string]$MinAppVersion,
    # Configs only: keep the file in configs\ on the community branch instead of the release
    [switch]$OnBranch,
    [switch]$Check,
    [string]$Repo = 'DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK',
    [string]$Branch = 'community',
    [string]$Tag = 'community'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

# The same limits and rules as Aimmy2\Other\CommunityCatalog.cs and CommunityConfigImport.cs
$script:SupportedSchema = 1
$script:MaxBytes = @{ model = 512MB; config = 256KB }
$script:Extensions = @{ model = '.onnx'; config = '.cfg' }
$script:AllowedHosts = @('github.com', 'raw.githubusercontent.com', 'objects.githubusercontent.com', 'release-assets.githubusercontent.com')
$script:DeviceKeys = @('Mouse Movement Method', 'Sketch Board Port', 'Sketch Control', 'RP2350 Control', 'RP2350 Host Pin',
    'Screen Capture Method', 'SelectedDisplay')
$script:IdPattern = '^[a-z0-9][a-z0-9-]{0,63}$'
$script:VersionPattern = '^\d{1,5}(\.\d{1,5}){0,3}$'
$script:Utf8 = New-Object System.Text.UTF8Encoding $false
# The app's default settings, for the kind of value each setting holds
$script:AppDictionary = Join-Path $PSScriptRoot '..\Aimmy2\Class\Dictionary.cs'

function ConvertTo-CatalogId([string]$text) {
    $id = ($text.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-')
    if ($id.Length -gt 64) { $id = $id.Substring(0, 64).TrimEnd('-') }
    return $id
}

# "<Title> by <Author><extension>" with the characters Windows refuses taken out, shortened to fit 120 characters
function ConvertTo-CatalogFileName([string]$title, [string]$author, [string]$extension) {
    $name = $title.Trim()
    if ($author.Trim()) { $name += " by $($author.Trim())" }
    $invalid = [System.IO.Path]::GetInvalidFileNameChars()
    $name = -join ($name.ToCharArray() | ForEach-Object { if ($invalid -contains $_) { ' ' } else { $_ } })
    $name = ($name -replace '\s+', ' ').Trim().TrimEnd('.')
    $room = 120 - $extension.Length
    if ($name.Length -gt $room) { $name = $name.Substring(0, $room).TrimEnd(' ', '.') }
    return $name + $extension
}

# GitHub changes some characters in asset names (spaces become dots); this name stays the same on upload
function ConvertTo-AssetName([string]$name) {
    $asset = ($name -replace '[^A-Za-z0-9._-]+', '.') -replace '\.{2,}', '.'
    return $asset.Trim('.')
}

function Test-SafeFileName([string]$name) {
    if ([string]::IsNullOrWhiteSpace($name) -or $name.Length -gt 120) { return $false }
    if ($name.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0) { return $false }
    if ($name -ne $name.Trim() -or $name.EndsWith('.')) { return $false }
    if ($name -match '^(?i)(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$') { return $false }
    return -not [string]::IsNullOrWhiteSpace([System.IO.Path]::GetFileNameWithoutExtension($name))
}

function Test-AllowedUrl([string]$url) {
    $uri = $null
    if (-not [Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$uri)) { return $false }
    return $uri.Scheme -eq 'https' -and $uri.IsDefaultPort -and [string]::IsNullOrEmpty($uri.UserInfo) -and
        ($script:AllowedHosts -contains $uri.Host.ToLowerInvariant())
}

# The comma keeps a list a list: PowerShell would otherwise unroll it on return (an empty one becomes $null)
function Get-Field($object, [string]$name) {
    if ($null -eq $object) { return $null }
    if ($object -is [System.Collections.IDictionary]) { return , $object[$name] }
    $property = $object.PSObject.Properties[$name]
    if ($null -eq $property) { return $null }
    return , $property.Value
}

# Problems with one entry, as text (none means it's fine)
function Test-CatalogEntry($entry) {
    $problems = New-Object System.Collections.Generic.List[string]
    $id = Get-Field $entry 'id'
    if (-not ($id -is [string]) -or $id -cnotmatch $script:IdPattern) { $problems.Add('id must be 1-64 lowercase letters, digits or dashes') }
    $kind = Get-Field $entry 'kind'
    if ($kind -cnotin @('model', 'config')) {
        $problems.Add('kind must be "model" or "config"')
        return , $problems
    }
    $file = Get-Field $entry 'file'
    if (-not ($file -is [string]) -or -not (Test-SafeFileName $file) -or -not $file.EndsWith($script:Extensions[$kind], [StringComparison]::OrdinalIgnoreCase) -or
        $file.Length -le $script:Extensions[$kind].Length) {
        $problems.Add("file must be a plain $($script:Extensions[$kind]) file name")
    }
    foreach ($field in @(@('title', 80, $true), @('game', 60, $true), @('author', 60, $false), @('description', 600, $false))) {
        $value = Get-Field $entry $field[0]
        if ($null -eq $value) {
            if ($field[2]) { $problems.Add("no $($field[0])") }
        } elseif (-not ($value -is [string]) -or $value.Length -gt $field[1] -or ($field[2] -and [string]::IsNullOrWhiteSpace($value))) {
            $problems.Add("$($field[0]) must be text of at most $($field[1]) characters")
        }
    }
    $size = Get-Field $entry 'size'
    if (-not ($size -is [int] -or $size -is [long]) -or $size -le 0 -or $size -gt $script:MaxBytes[$kind]) {
        $problems.Add("size must be a whole number of bytes from 1 to $($script:MaxBytes[$kind])")
    }
    $sha = Get-Field $entry 'sha256'
    if (-not ($sha -is [string]) -or $sha -notmatch '^[0-9a-fA-F]{64}$') { $problems.Add('sha256 must be 64 hex characters') }
    $url = Get-Field $entry 'url'
    if (-not ($url -is [string]) -or -not (Test-AllowedUrl $url)) { $problems.Add('url must be an https GitHub address') }
    $min = Get-Field $entry 'minAppVersion'
    if ($null -ne $min -and (-not ($min -is [string]) -or $min -notmatch $script:VersionPattern)) { $problems.Add('minAppVersion must look like 2.6.7') }
    $config = Get-Field $entry 'config'
    $modelId = Get-Field $config 'modelId'
    if ($null -ne $modelId -and (-not ($modelId -is [string]) -or $modelId -cnotmatch $script:IdPattern)) { $problems.Add('config.modelId must be an id') }
    return , $problems
}

# Problems with the whole catalog: its shape, every entry, unique ids and file names
function Test-Catalog($catalog) {
    $problems = New-Object System.Collections.Generic.List[string]
    if ((Get-Field $catalog 'schema') -ne $script:SupportedSchema) { $problems.Add("schema must be $($script:SupportedSchema)") }
    $entries = Get-Field $catalog 'entries'
    if ($null -eq $entries -or -not ($entries -is [System.Array])) {
        $problems.Add('entries must be a list')
        return , $problems
    }
    $ids = @{}
    $files = @{}
    $index = 0
    foreach ($entry in $entries) {
        $index++
        $label = Get-Field $entry 'id'
        if (-not $label) { $label = "#$index" }
        foreach ($problem in (Test-CatalogEntry $entry)) { $problems.Add("${label}: $problem") }
        $id = Get-Field $entry 'id'
        if ($id) {
            if ($ids.ContainsKey($id)) { $problems.Add("${label}: another entry has the same id") }
            $ids[$id] = $true
        }
        $file = Get-Field $entry 'file'
        if ($file) {
            $key = "$(Get-Field $entry 'kind')/$($file.ToLowerInvariant())"
            if ($files.ContainsKey($key)) { $problems.Add("${label}: another entry has the same file name") }
            $files[$key] = $true
        }
    }
    return , $problems
}

# The config's JSON without this PC's device settings. Returns the new text and the removed keys.
function Remove-DeviceSettings([string]$json) {
    $config = $json | ConvertFrom-Json
    if ($null -eq $config -or -not ($config -is [System.Management.Automation.PSCustomObject])) { throw 'The config isn''t a list of settings.' }
    $kept = [ordered]@{}
    $removed = New-Object System.Collections.Generic.List[string]
    foreach ($property in $config.PSObject.Properties) {
        if ($script:DeviceKeys -contains $property.Name) { $removed.Add($property.Name) } else { $kept[$property.Name] = $property.Value }
    }
    if ($kept.Count -eq 0) { throw 'The config has no settings left once the device settings are removed.' }
    return @{ Json = ($kept | ConvertTo-Json -Depth 5); Removed = $removed }
}

# Which settings hold numbers and which hold text, from the app's defaults (sliderSettings and dropdownState in
# Aimmy2\Class\Dictionary.cs). $null when that file isn't there or doesn't look as expected.
function Get-AppSettingKinds([string]$path) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $null }
    $source = [System.IO.File]::ReadAllText($path)
    $numbers = New-Object 'System.Collections.Generic.HashSet[string]'
    $text = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($block in 'sliderSettings', 'dropdownState') {
        $match = [regex]::Match($source, "\b$block\s*=\s*new\(\)\s*\{(?<body>.*?)\n\s*\};", 'Singleline')
        if (-not $match.Success) { return $null }
        foreach ($entry in [regex]::Matches($match.Groups['body'].Value, '\{\s*"(?<key>[^"]+)"\s*,\s*(?<value>"[^"]*"|-?\d+(\.\d+)?)\s*\}')) {
            $key = $entry.Groups['key'].Value
            if ($script:DeviceKeys -contains $key) { continue }
            if ($entry.Groups['value'].Value.StartsWith('"')) { [void]$text.Add($key) } else { [void]$numbers.Add($key) }
        }
    }
    if ($numbers.Count -eq 0 -or $text.Count -eq 0) { return $null }
    return @{ Numbers = $numbers; Text = $text }
}

# Settings Whales knows that hold the wrong kind of value. A config dragged in from the website is loaded as it is,
# and text in a number setting breaks Whales once aim assist reads it.
function Test-ConfigValues($config, $kinds) {
    $problems = New-Object System.Collections.Generic.List[string]
    foreach ($property in $config.PSObject.Properties) {
        $value = $property.Value
        if ($kinds.Numbers.Contains($property.Name)) {
            if (-not ($value -is [int] -or $value -is [long] -or $value -is [double] -or $value -is [decimal])) { $problems.Add("$($property.Name) must be a number") }
        } elseif ($kinds.Text.Contains($property.Name)) {
            if (-not ($value -is [string])) { $problems.Add("$($property.Name) must be text") }
        }
    }
    return , $problems
}

function Get-Sha256([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# Arguments as one array, so gh's own options (-X, --input...) never look like PowerShell parameters
function Invoke-Gh([string[]]$Arguments) {
    $output = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw "gh $($Arguments -join ' ') failed (exit code $LASTEXITCODE)." }
    return ($output -join "`n")
}

function Get-RemoteCatalog {
    try {
        $meta = Invoke-Gh @('api', "repos/$Repo/contents/catalog.json?ref=refs/heads/$Branch") | ConvertFrom-Json
    } catch {
        throw "Couldn't read catalog.json on the '$Branch' branch of $Repo. If the branch doesn't exist yet, do the one-time setup in community\README.md."
    }
    if ($meta.encoding -eq 'base64' -and $meta.content) {
        $text = $script:Utf8.GetString([Convert]::FromBase64String(($meta.content -replace '\s', '')))
    } else {
        # The contents API leaves out files over 1 MB; ask for the raw file instead
        $text = Invoke-Gh @('api', '-H', 'Accept: application/vnd.github.raw+json', "repos/$Repo/contents/catalog.json?ref=refs/heads/$Branch")
    }
    return @{ Catalog = ($text.TrimStart([char]0xFEFF) | ConvertFrom-Json); Sha = $meta.sha }
}

function Get-CommunityRelease {
    try {
        return Invoke-Gh @('api', "repos/$Repo/releases/tags/$Tag") | ConvertFrom-Json
    } catch {
        throw "There's no '$Tag' release in $Repo yet. Do the one-time setup in community\README.md."
    }
}

function Write-JsonFile([string]$path, $value) {
    [System.IO.File]::WriteAllText($path, ($value | ConvertTo-Json -Depth 10), $script:Utf8)
}

# Dot-sourced (for example by a test): only define the functions
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'The GitHub CLI (gh) is needed: https://cli.github.com/' }
# gh writes UTF-8; read it as UTF-8 so names with accents survive
[Console]::OutputEncoding = $script:Utf8

if ($Check) {
    $remote = Get-RemoteCatalog
    $problems = Test-Catalog $remote.Catalog
    $count = @($remote.Catalog.entries).Count
    if ($problems.Count -eq 0) { Write-Host "catalog.json on '$Branch' is fine: $count entries." -ForegroundColor Green; return }
    $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
    throw "catalog.json on '$Branch' has $($problems.Count) problem(s)."
}

# ---- Check the submission ----
foreach ($required in 'File', 'Kind', 'Title', 'Game') {
    if (-not $PSBoundParameters.ContainsKey($required)) { throw "-$required is needed (or -Check)." }
}
$source = (Resolve-Path -LiteralPath $File).Path
if (-not $FileName) { $FileName = ConvertTo-CatalogFileName $Title $Author $script:Extensions[$Kind] }
if (-not $Id) { $Id = ConvertTo-CatalogId $Title }
if ($OnBranch -and $Kind -ne 'config') { throw '-OnBranch is only for configs.' }
if ($Kind -eq 'model' -and ($ModelId)) { throw '-ModelId is only for configs.' }
if ($Kind -eq 'config' -and ($ImageSize -or $DynamicImageSize -or $Classes.Count)) { throw '-ImageSize, -DynamicImageSize and -Classes are only for models.' }
if ($ImageSize -and ($ImageSize -lt 32 -or $ImageSize -gt 4096 -or $ImageSize % 32)) { throw '-ImageSize must be a multiple of 32, from 32 to 4096.' }
if ($MinAppVersion -and $MinAppVersion -notmatch $script:VersionPattern) { throw '-MinAppVersion must look like 2.6.7.' }

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("whales-community-" + [Guid]::NewGuid().ToString('N'))
# -WhatIf:$false: the local work folder is needed to show what would be published
New-Item -ItemType Directory -Path $work -WhatIf:$false | Out-Null
try {
    $assetName = ConvertTo-AssetName $FileName
    $publish = Join-Path $work $assetName

    if ($Kind -eq 'config') {
        $clean = Remove-DeviceSettings ([System.IO.File]::ReadAllText($source))
        $kinds = Get-AppSettingKinds $script:AppDictionary
        if ($null -eq $kinds) {
            Write-Warning "Couldn't read the app's settings from $($script:AppDictionary), so the config's values weren't checked. Look at them before you publish it."
        } else {
            $wrong = Test-ConfigValues ($clean.Json | ConvertFrom-Json) $kinds
            if ($wrong.Count) { throw "The config has settings with the wrong kind of value: $($wrong -join '; '). Fix them, or ask the sender for the .cfg Whales saved." }
        }
        [System.IO.File]::WriteAllText($publish, $clean.Json, $script:Utf8)
        if ($clean.Removed.Count) { Write-Host "Removed this PC's device settings: $($clean.Removed -join ', ')" }
    } else {
        Copy-Item -LiteralPath $source -Destination $publish -WhatIf:$false
        $stream = [System.IO.File]::OpenRead($publish)
        try { $first = $stream.ReadByte() } finally { $stream.Dispose() }
        # An ONNX file is a protobuf ModelProto, which starts with ir_version (field 1, varint): byte 0x08
        if ($first -ne 0x08) { Write-Warning "$FileName doesn't start like an ONNX model. Open it in Netron before you publish it." }
    }

    $size = (Get-Item -LiteralPath $publish).Length
    $sha = Get-Sha256 $publish

    $url = if ($OnBranch) {
        "https://raw.githubusercontent.com/$Repo/refs/heads/$Branch/configs/$([Uri]::EscapeDataString($assetName))"
    } else {
        "https://github.com/$Repo/releases/download/$Tag/$([Uri]::EscapeDataString($assetName))"
    }

    $entry = [ordered]@{
        id          = $Id
        kind        = $Kind
        file        = $FileName
        title       = $Title.Trim()
        game        = $Game.Trim()
        author      = $Author.Trim()
        description = $Description.Trim()
        size        = $size
        sha256      = $sha
        url         = $url
    }
    if ($MinAppVersion) { $entry.minAppVersion = $MinAppVersion }
    if ($Kind -eq 'model') {
        $model = [ordered]@{}
        if ($DynamicImageSize) { $model.dynamic = $true } elseif ($ImageSize) { $model.imageSize = $ImageSize }
        $names = @($Classes | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        if ($names.Count) { $model.classes = $names }
        if ($model.Count) { $entry.model = $model }
    } elseif ($ModelId) {
        $entry.config = [ordered]@{ modelId = $ModelId }
    }
    $entry.added = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')

    $entryProblems = Test-CatalogEntry ([pscustomobject]$entry)
    if ($entryProblems.Count) { throw "The entry isn't valid: $($entryProblems -join '; ')" }

    # ---- Add it to the published list (checked before anything is uploaded) ----
    $remote = Get-RemoteCatalog
    $catalog = $remote.Catalog
    $before = Test-Catalog $catalog
    if ($before.Count) { throw "catalog.json on '$Branch' already has problems; fix them first (-Check lists them): $($before -join '; ')" }
    if ((Get-Field $catalog 'schema') -ne $script:SupportedSchema) { throw "catalog.json is schema $(Get-Field $catalog 'schema'); this script writes schema $script:SupportedSchema." }
    $catalog.entries = @($catalog.entries) + @([pscustomobject]$entry)
    $now = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    if ($catalog.PSObject.Properties['updated']) { $catalog.updated = $now } else { $catalog | Add-Member -NotePropertyName updated -NotePropertyValue $now }
    $after = Test-Catalog $catalog
    if ($after.Count) { throw "Adding it would break the list: $($after -join '; ')" }

    Write-Host "Entry:"
    Write-Host ([pscustomobject]$entry | ConvertTo-Json -Depth 5)

    $target = if ($OnBranch) { "configs/$assetName on the '$Branch' branch" } else { "the '$Tag' release as $assetName" }
    if (-not $PSCmdlet.ShouldProcess("$Repo", "Upload $FileName ($size bytes, SHA-256 $sha) to $target and add '$Id' to catalog.json")) { return }

    # ---- Upload ----
    if ($OnBranch) {
        $existing = $true
        try { Invoke-Gh @('api', "repos/$Repo/contents/configs/$([Uri]::EscapeDataString($assetName))?ref=refs/heads/$Branch") | Out-Null } catch { $existing = $false }
        if ($existing) { throw "configs/$assetName is already on the '$Branch' branch. Pick another -FileName." }
        $body = Join-Path $work 'upload.json'
        Write-JsonFile $body ([ordered]@{
            message = "Community: add $FileName"
            content = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($publish))
            branch  = $Branch
        })
        Invoke-Gh @('api', '-X', 'PUT', "repos/$Repo/contents/configs/$([Uri]::EscapeDataString($assetName))", '--input', $body) | Out-Null
    } else {
        $release = Get-CommunityRelease
        if (@($release.assets | Where-Object { $_.name -eq $assetName }).Count) {
            throw "The '$Tag' release already has $assetName. Pick another -FileName (a changed file gets a new name)."
        }
        Invoke-Gh @('release', 'upload', $Tag, $publish, '--repo', $Repo) | Out-Null
        $uploaded = @((Get-CommunityRelease).assets | Where-Object { $_.name -eq $assetName })
        if ($uploaded.Count -ne 1) { throw "GitHub doesn't list $assetName after the upload." }
        $asset = $uploaded[0]
        $digest = Get-Field $asset 'digest'
        if ($asset.size -ne $size -or ($digest -and $digest -ne "sha256:$sha")) {
            Invoke-Gh @('release', 'delete-asset', $Tag, $assetName, '--repo', $Repo, '--yes') | Out-Null
            throw "GitHub's copy of $assetName doesn't match (size $($asset.size), digest $digest); it was deleted again."
        }
        if ($asset.browser_download_url -ne $url) {
            Write-Warning "GitHub's download address is $($asset.browser_download_url); using it."
            $entry.url = $asset.browser_download_url
            $catalog.entries[-1].url = $asset.browser_download_url
            if (-not (Test-AllowedUrl $asset.browser_download_url)) { throw "That address isn't one Whales downloads from." }
        }
    }

    # ---- Update catalog.json on the branch ----
    try {
        $body = Join-Path $work 'catalog.json'
        Write-JsonFile $body ([ordered]@{
            message = "Community: add $Id"
            content = [Convert]::ToBase64String($script:Utf8.GetBytes(($catalog | ConvertTo-Json -Depth 10)))
            sha     = $remote.Sha
            branch  = $Branch
        })
        Invoke-Gh @('api', '-X', 'PUT', "repos/$Repo/contents/catalog.json", '--input', $body) | Out-Null
    } catch {
        if (-not $OnBranch) {
            Write-Warning "Updating catalog.json failed; deleting $assetName from the release again."
            Invoke-Gh @('release', 'delete-asset', $Tag, $assetName, '--repo', $Repo, '--yes') | Out-Null
        }
        throw
    }

    Write-Host "Added '$Id' ($FileName). Whales shows it within 30 minutes (or at once with the refresh button), the website within 30 minutes." -ForegroundColor Green
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue -WhatIf:$false
}
