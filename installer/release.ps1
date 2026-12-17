# Publishes the version in Directory.Build.props, so that installed copies of the app fetch it by themselves.
#   .\installer\release.ps1 -Notes "What is new"
# or, to publish the setup program that .github/workflows/build.yml built and SignPath signed:
#   .\installer\release.ps1 -FromBuild <run id> -Notes "What is new"
# The app only accepts versions signed with the key below. Keep a copy of the key in a safe place:
# without it, installed copies can never be updated again. Never commit or share it.
param(
    [string]$Notes = '',
    [switch]$CreateKey,
    [string]$Repository = 'Ruvan72/brevdue',
    [string]$KeyFile = "$env:USERPROFILE\.brevdue\update-key.txt",
    [string]$OutputOnly = '', # a folder: build and sign there, but publish nothing
    [string]$FromBuild = '' # the id of a run of the Build workflow on GitHub, whose signed setup program is published
)
$ErrorActionPreference = 'Stop'
# Where the key was kept while the app was called iPhoneLink.
if (-not $CreateKey -and -not (Test-Path $KeyFile) -and (Test-Path "$env:USERPROFILE\.iphonelink\update-key.txt")) { $KeyFile = "$env:USERPROFILE\.iphonelink\update-key.txt" }
Add-Type -AssemblyName System.Core

# The app gets it as a SubjectPublicKeyInfo: the last 64 bytes of the public blob are the point, and in front of it goes the fixed header of a P-256 key.
function Get-PublicKey($key) {
    $point = $key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob) | Select-Object -Last 64
    $header = [Convert]::FromBase64String('MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE')
    [Convert]::ToBase64String([byte[]]($header + $point))
}

if ($CreateKey) {
    if (Test-Path $KeyFile) { throw "There is a key already: $KeyFile" }
    $parameters = New-Object Security.Cryptography.CngKeyCreationParameters
    $parameters.ExportPolicy = 'AllowPlaintextExport'
    $key = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::ECDsaP256, $null, $parameters)
    New-Item -ItemType Directory -Force (Split-Path $KeyFile) | Out-Null
    [IO.File]::WriteAllText($KeyFile, [Convert]::ToBase64String($key.Export([Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)))
    "Made $KeyFile"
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

$blob = [Convert]::FromBase64String([IO.File]::ReadAllText($KeyFile).Trim())
$key = [Security.Cryptography.CngKey]::Import($blob, [Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)

$setup = "$root\artifacts\Brevdue-$version-setup.exe"
if ($FromBuild) {
    # Only what is committed here, built on GitHub and signed by SignPath.
    $run = gh run view $FromBuild --repo $Repository --json headSha,conclusion,workflowName | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw "Could not find the run $FromBuild." }
    if ($run.workflowName -ne 'Build' -or $run.conclusion -ne 'success') { throw "Run $FromBuild is not a Build run that succeeded." }
    if ($run.headSha -ne (git -C $root rev-parse HEAD)) { throw "Run $FromBuild was not built from the commit checked out here." }
    $download = Join-Path ([IO.Path]::GetTempPath()) "brevdue-build-$FromBuild"
    Remove-Item $download -Recurse -Force -ErrorAction SilentlyContinue
    gh run download $FromBuild --repo $Repository --name setup --dir $download
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the setup program.' }
    $built = Join-Path $download "Brevdue-$version-setup.exe"
    if (-not (Test-Path $built)) { throw "The run did not build version $version." }
    if ((Get-AuthenticodeSignature $built).Status -ne 'Valid') { throw 'The setup program is not signed.' }
    New-Item -ItemType Directory -Force "$root\artifacts" | Out-Null
    Copy-Item $built $setup -Force
} else {
    # The repository and the public key go into the app, so that it fetches from there and only trusts versions signed with this key.
    dotnet publish "$root\src\Brevdue.App" -c Release -p:Installer=true "-p:UpdateRepository=$Repository" "-p:UpdateKey=$(Get-PublicKey $key)"
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
}
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash

$signer = New-Object Security.Cryptography.ECDsaCng $key
$signer.HashAlgorithm = [Security.Cryptography.CngAlgorithm]::Sha256
# The app's old name stays in what is signed, so copies from before the new name accept the same versions.
$signature = [Convert]::ToBase64String($signer.SignData([Text.Encoding]::UTF8.GetBytes("iPhoneLink $version $hash")))
$info = "$root\artifacts\update.json"
[IO.File]::WriteAllText($info, (ConvertTo-Json ([ordered]@{ version = $version; sha256 = $hash; signature = $signature })))

if ($OutputOnly) {
    Copy-Item $setup, $info $OutputOnly
    "Signed version $version in $OutputOnly"
    return
}
# Copies from before the new name (0.2.4 and older) look for the setup program under the old name.
$oldName = "$root\artifacts\iPhoneLink-$version-setup.exe"
Copy-Item $setup $oldName -Force
# Published only when all files are uploaded, so the app never sees half a version.
gh release create "v$version" $setup $oldName $info --repo $Repository --title "Brevdue $version" --notes $Notes
if ($LASTEXITCODE -ne 0) { throw 'The version was not published.' }
