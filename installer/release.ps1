# Publishes the version in Directory.Build.props, so that installed copies of the app fetch it by themselves.
#   .\installer\release.ps1 -Notes "What is new"
# The app only accepts versions signed with the key below. Keep a copy of the key in a safe place:
# without it, installed copies can never be updated again. Never commit or share it.
param(
    [string]$Notes = '',
    [switch]$CreateKey,
    [string]$Repository = 'Ruvan72/windows-phone-connect-releases',
    [string]$KeyFile = "$env:USERPROFILE\.iphonelink\update-key.txt",
    [string]$OutputOnly = '' # a folder: build and sign there, but publish nothing
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Core

if ($CreateKey) {
    if (Test-Path $KeyFile) { throw "There is a key already: $KeyFile" }
    $parameters = New-Object Security.Cryptography.CngKeyCreationParameters
    $parameters.ExportPolicy = 'AllowPlaintextExport'
    $key = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::ECDsaP256, $null, $parameters)
    New-Item -ItemType Directory -Force (Split-Path $KeyFile) | Out-Null
    [IO.File]::WriteAllText($KeyFile, [Convert]::ToBase64String($key.Export([Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)))
    # The last 64 bytes of the public blob are the point; in front of it goes the fixed header of a P-256 key.
    $point = $key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob) | Select-Object -Last 64
    $header = [Convert]::FromBase64String('MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE')
    "Public key for Updater.cs: " + [Convert]::ToBase64String([byte[]]($header + $point))
    return
}

$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content "$root\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if (-not $OutputOnly) {
    if (git -C $root status --porcelain) { throw 'There are changes that are not committed.' }
    # The app only looks for higher numbers.
    $published = @(gh release list --repo $Repository --limit 100 --json tagName --jq '.[].tagName')
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the published versions.' }
    if ($published | Where-Object { [version]$_.TrimStart('v') -ge [version]$version }) { throw "Version $version or a newer one is published already. Raise the number in Directory.Build.props." }
}

dotnet publish "$root\src\iPhoneLink.App" -c Release -p:Installer=true
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
$setup = "$root\artifacts\iPhoneLink-$version-setup.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash

$blob = [Convert]::FromBase64String([IO.File]::ReadAllText($KeyFile).Trim())
$signer = New-Object Security.Cryptography.ECDsaCng ([Security.Cryptography.CngKey]::Import($blob, [Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob))
$signer.HashAlgorithm = [Security.Cryptography.CngAlgorithm]::Sha256
$signature = [Convert]::ToBase64String($signer.SignData([Text.Encoding]::UTF8.GetBytes("iPhoneLink $version $hash")))
$info = "$root\artifacts\update.json"
[IO.File]::WriteAllText($info, (ConvertTo-Json ([ordered]@{ version = $version; sha256 = $hash; signature = $signature })))

if ($OutputOnly) {
    Copy-Item $setup, $info $OutputOnly
    "Signed version $version in $OutputOnly"
    return
}
# Published only when both files are uploaded, so the app never sees half a version.
gh release create "v$version" $setup $info --repo $Repository --title "iPhoneLink $version" --notes $Notes
if ($LASTEXITCODE -ne 0) { throw 'The version was not published.' }
