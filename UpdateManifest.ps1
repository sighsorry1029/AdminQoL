param(
    [Parameter(Mandatory = $true)]
    [string]$manifestFile,

    [Parameter(Mandatory = $true)]
    [string]$versionString
)

$ErrorActionPreference = 'Stop'

$manifestFile = (Resolve-Path -LiteralPath $manifestFile).Path
if ($versionString -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid manifest version '$versionString'. Expected major.minor.patch."
}

$content = Get-Content -LiteralPath $manifestFile -Raw
$manifest = $content | ConvertFrom-Json
if ($null -eq $manifest.PSObject.Properties['version_number']) {
    throw "Manifest '$manifestFile' has no version_number property."
}

$pattern = '(?<prefix>"version_number"\s*:\s*")[^"]*(?<suffix>")'
if (-not [regex]::IsMatch($content, $pattern)) {
    throw "Manifest '$manifestFile' has no writable version_number string."
}

$replacement = '${prefix}' + $versionString + '${suffix}'
$updated = ([regex]::new($pattern)).Replace($content, $replacement, 1)
$verified = $updated | ConvertFrom-Json
if ([string]$verified.version_number -ne $versionString) {
    throw "Failed to verify manifest version '$versionString'."
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($manifestFile, $updated, $utf8NoBom)
