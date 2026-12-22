# Builds the unsigned MSIX packages for the GitHub release. Run on Windows from the repo root:
#   powershell -File build\msix-github.ps1 [-Platforms x64,ARM64]
# .github/workflows/release.yml signs them with Azure Artifact Signing. The Publisher in the package must equal the
# subject of that certificate, so it comes from build\github-identity.json. Package.appxmanifest keeps the dev identity
# (build\msix.ps1), and the Store has its own (build\msix-store.ps1).
param([string[]]$Platforms = @('x64', 'ARM64'), [string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\.."
$id = [IO.File]::ReadAllText("$PSScriptRoot\github-identity.json") | ConvertFrom-Json # UTF-8 also in Windows PowerShell

$xml = New-Object Xml.XmlDocument
$xml.PreserveWhitespace = $true
$xml.Load("$root\src\PlainCommander.App\Package.appxmanifest")
$xml.Package.Identity.Publisher = [string]$id.Publisher
$xml.Package.Properties.PublisherDisplayName = [string]$id.PublisherDisplayName
$version = $xml.Package.Identity.Version -replace '\.0$', ''
$outDir = "$PSScriptRoot\out\github"
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force "$outDir\packages" | Out-Null
$manifest = "$outDir\Package.appxmanifest"; $xml.Save($manifest)
Write-Host "Version $version, publisher $($id.Publisher)"

foreach ($platform in $Platforms) {
  dotnet build "$root\src\PlainCommander.App" -c $Configuration -p:Platform=$platform -p:Packaged=true `
    -p:AppxManifestPath=$manifest -p:AppxPackageDir="$outDir\$platform\" -p:GenerateAppxPackageOnBuild=true `
    -p:AppxPackageSigningEnabled=false -nologo -v q
  if ($LASTEXITCODE -ne 0) { throw "build failed ($platform)" }
  $msix = @(Get-ChildItem "$outDir\$platform" -Recurse -Filter "PlainCommander.App_*_$platform.msix")
  if ($msix.Count -ne 1) { throw "expected one $platform package, found $($msix.Count)" }
  # Names without the version: https://github.com/.../releases/latest/download/PlainCommander-x64.msix never changes.
  Copy-Item $msix[0].FullName "$outDir\packages\PlainCommander-$($platform.ToLowerInvariant()).msix"
}
Get-ChildItem "$outDir\packages" | Select-Object Name, Length
