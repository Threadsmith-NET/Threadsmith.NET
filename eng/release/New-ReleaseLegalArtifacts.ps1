[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AssetsFile,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $RuntimeIdentifier,
    [string[]] $ExtensionAssetsFiles = @(),
    [string] $SpellfixDirectory = (Join-Path $PSScriptRoot "../../artifacts/spellfix-assets/$RuntimeIdentifier/native/spellfix")
)
. (Join-Path $PSScriptRoot 'Release.Common.ps1')
Assert-ReleaseRid $RuntimeIdentifier
$evidence = & (Join-Path $PSScriptRoot 'Test-ReleaseLicenseEvidence.ps1')
$assets = Get-Content -LiteralPath $AssetsFile -Raw | ConvertFrom-Json
$resolved = @($assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object {
    $separator = $_.Name.LastIndexOf('/')
    [pscustomobject]@{ id = $_.Name.Substring(0, $separator); version = $_.Name.Substring($separator + 1); sha512 = $_.Value.sha512 }
} | Sort-Object id, version)
$runtimePackPattern = '^Microsoft\.(?:NETCore|AspNetCore)\.App\.(?:Runtime|Host)\.[A-Za-z0-9.-]+$'
$resolvedRuntimePacks = @(Get-RestoredRuntimePacks $assets)
if (-not @($resolvedRuntimePacks | Where-Object { $_.id -eq "Microsoft.NETCore.App.Runtime.$RuntimeIdentifier" })) { throw "Restore closure does not contain the requested $RuntimeIdentifier runtime pack." }
$resolved = @($resolved | Where-Object { $_.id -notmatch $runtimePackPattern })
$runtimeEvidence = @($evidence.components | Where-Object scope -EQ 'runtime-pack')
if ($resolvedRuntimePacks.Count -eq 0 -or $runtimeEvidence.Count -ne 1) { throw 'The exact restore closure must contain runtime packs covered by one reviewed runtime-pack entry.' }
foreach ($runtimePack in $resolvedRuntimePacks) {
    if ($runtimePack.version -ne $runtimeEvidence[0].version) { throw "Resolved runtime pack $($runtimePack.id)/$($runtimePack.version) does not match reviewed runtime evidence." }
}
$approvedPackages = @($evidence.components | Where-Object scope -EQ 'bundled-package')
foreach ($package in $resolved) {
    $match = @($approvedPackages | Where-Object { $_.id -eq $package.id -and $_.version -eq $package.version })
    if ($match.Count -ne 1 -or $match[0].packageSha512 -ne $package.sha512) { throw "Resolved package $($package.id)/$($package.version) does not match reviewed evidence." }
}
if (@($approvedPackages | Where-Object { $_.id -notin $resolved.id }).Count -gt 0) { throw 'Reviewed bundled-package evidence is stale relative to the exact release closure.' }
# Bundled extensions ship their own private runtime assets beside the host payload, so their closure is
# reviewed under a separate scope and must not widen the host closure above.
# Only callers that stage extensions supply their assets files. Host-only callers must keep producing the
# unchanged host notices and SBOM, so the extension closure is validated and emitted only when requested.
$approvedExtensionPackages = @($evidence.components | Where-Object scope -EQ 'bundled-extension-package')
$extensionResolved = @()
if ($ExtensionAssetsFiles.Count -gt 0) {
    foreach ($extensionAssetsFile in $ExtensionAssetsFiles) {
        $extensionAssets = Get-Content -LiteralPath $extensionAssetsFile -Raw | ConvertFrom-Json
        $shipped = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($framework in $extensionAssets.targets.PSObject.Properties) {
            foreach ($library in $framework.Value.PSObject.Properties) {
                if ($library.Value.PSObject.Properties.Name -contains 'runtime') { [void]$shipped.Add($library.Name) }
            }
        }
        $extensionResolved += @($extensionAssets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' -and $shipped.Contains($_.Name) } | ForEach-Object {
            $separator = $_.Name.LastIndexOf('/')
            [pscustomobject]@{ id = $_.Name.Substring(0, $separator); version = $_.Name.Substring($separator + 1); sha512 = $_.Value.sha512 }
        })
    }
    $extensionResolved = @($extensionResolved | Sort-Object id, version -Unique)
    foreach ($package in $extensionResolved) {
        $match = @($approvedExtensionPackages | Where-Object { $_.id -eq $package.id -and $_.version -eq $package.version })
        if ($match.Count -ne 1 -or $match[0].packageSha512 -ne $package.sha512) { throw "Resolved extension package $($package.id)/$($package.version) does not match reviewed evidence." }
    }
    if (@($approvedExtensionPackages | Where-Object { $_.id -notin @($extensionResolved.id) }).Count -gt 0) { throw 'Reviewed bundled-extension-package evidence is stale relative to the exact extension closure.' }
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$notice = [Text.StringBuilder]::new()
[void]$notice.AppendLine('THREADSMITH.NET THIRD-PARTY NOTICES').AppendLine('Generated deterministically from reviewed release evidence.').AppendLine()
foreach ($package in $resolved) {
    $entry = @($approvedPackages | Where-Object { $_.id -eq $package.id -and $_.version -eq $package.version })[0]
    [void]$notice.AppendLine("================================================================================").AppendLine("$($entry.id) $($entry.version)").AppendLine("License: $($entry.licenseExpression)").AppendLine("Copyright: $($entry.copyrightText)").AppendLine("Source: $($entry.provenance)")
    [void]$notice.AppendLine().AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot ([string]$entry.licenseText)) -Raw).Trim()).AppendLine()
    if ($entry.PSObject.Properties.Name -contains 'additionalNotices') {
        foreach ($relativeNotice in $entry.additionalNotices) {
            [void]$notice.AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot ([string]$relativeNotice)) -Raw).Trim()).AppendLine()
        }
    }
    if ($entry.id.StartsWith('SQLitePCLRaw.', [StringComparison]::Ordinal)) { [void]$notice.AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot 'legal/SQLitePCLRaw-NOTICE.txt') -Raw).Trim()).AppendLine() }
}
foreach ($package in $extensionResolved) {
    $entry = @($approvedExtensionPackages | Where-Object { $_.id -eq $package.id -and $_.version -eq $package.version })[0]
    [void]$notice.AppendLine("================================================================================").AppendLine("$($entry.id) $($entry.version)").AppendLine("License: $($entry.licenseExpression)").AppendLine("Copyright: $($entry.copyrightText)").AppendLine("Source: $($entry.provenance)").AppendLine('Distribution: bundled Threadsmith.NET extension payload under extensions/.')
    [void]$notice.AppendLine().AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot ([string]$entry.licenseText)) -Raw).Trim()).AppendLine()
}
$model = Get-Content -LiteralPath (Join-Path (Get-RepositoryRoot) 'src/Threadsmith.Embeddings.Local/minilm-assets.json') -Raw | ConvertFrom-Json
[void]$notice.AppendLine('================================================================================').AppendLine("$($model.model) $($model.revision)").AppendLine('License: Apache-2.0').AppendLine("Source: $($model.source)/tree/$($model.revision)").AppendLine('Model license declaration: bundled README.md at the pinned revision.').AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot 'legal/licenses/Apache-2.0.txt') -Raw).Trim()).AppendLine()
$reranker = Get-Content -LiteralPath (Join-Path (Get-RepositoryRoot) 'src/Threadsmith.Reranking.Local/crossencoder-assets.json') -Raw | ConvertFrom-Json
[void]$notice.AppendLine('================================================================================').AppendLine("$($reranker.model) $($reranker.revision)").AppendLine('License: Apache-2.0').AppendLine("Source: $($reranker.source)/tree/$($reranker.revision)").AppendLine("Model license declaration: $($reranker.licenseEvidence).").AppendLine((Get-Content -LiteralPath (Join-Path $PSScriptRoot 'legal/licenses/Apache-2.0.txt') -Raw).Trim()).AppendLine()
$spellfix = Get-Content -LiteralPath (Join-Path $SpellfixDirectory 'SOURCE.json') -Raw | ConvertFrom-Json
[void]$notice.AppendLine('================================================================================').AppendLine("SQLite spellfix1 $($spellfix.version)").AppendLine('Source: https://github.com/sqlite/sqlite/tree/version-3.50.4/ext/misc/spellfix.c').AppendLine((Get-Content -LiteralPath (Join-Path $spellfixDirectory 'LICENSE.txt') -Raw).Trim()).AppendLine()
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'THIRD-PARTY-NOTICES.txt'), $notice.ToString().Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
# Approval is policy data, not an SPDX license identity or a legal conclusion.
$extractedLicenses = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
function Get-PackageSpdxLicensing([object] $Entry) {
    $declared = [string]$Entry.licenseExpression
    $concluded = if ($Entry.PSObject.Properties.Name -contains 'licenseConcluded') { [string]$Entry.licenseConcluded } else { $declared }
    if ($declared -eq 'custom-approved') {
        $identity = [Text.Encoding]::UTF8.GetBytes("$($Entry.id)/$($Entry.version)")
        $declared = "LicenseRef-Package-$([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($identity)).ToLowerInvariant())"
        $text = Get-Content -LiteralPath (Join-Path $PSScriptRoot ([string]$Entry.licenseText)) -Raw
        if ([string]::IsNullOrWhiteSpace($text)) { throw "Custom license for $($Entry.id) has no reviewed full text." }
        if ($extractedLicenses.ContainsKey($declared) -and $extractedLicenses[$declared].extractedText -cne $text) {
            throw "Custom license reference $declared has conflicting full text."
        }
        $extractedLicenses[$declared] = [ordered]@{ licenseId = $declared; extractedText = $text }
        if ($concluded -eq 'custom-approved') { $concluded = 'NOASSERTION' }
    }
    return [pscustomobject]@{ declared = $declared; concluded = $concluded }
}

$packages = @($resolved | ForEach-Object {
    $resolvedPackage = $_
    $entry = @($approvedPackages | Where-Object { $_.id -eq $resolvedPackage.id -and $_.version -eq $resolvedPackage.version })[0]
    $licensing = Get-PackageSpdxLicensing $entry
    [ordered]@{ SPDXID = "SPDXRef-Package-$([Uri]::EscapeDataString($entry.id))"; name = $entry.id; versionInfo = $entry.version; downloadLocation = $entry.provenance; licenseDeclared = $licensing.declared; licenseConcluded = $licensing.concluded; checksums = @([ordered]@{ algorithm = 'SHA512'; checksumValue = [Convert]::ToHexString([Convert]::FromBase64String([string]$entry.packageSha512)).ToLowerInvariant() }) }
})
$packages += @($extensionResolved | ForEach-Object {
    $resolvedPackage = $_
    $entry = @($approvedExtensionPackages | Where-Object { $_.id -eq $resolvedPackage.id -and $_.version -eq $resolvedPackage.version })[0]
    $licensing = Get-PackageSpdxLicensing $entry
    [ordered]@{ SPDXID = "SPDXRef-Extension-Package-$([Uri]::EscapeDataString($entry.id))"; name = $entry.id; versionInfo = $entry.version; downloadLocation = $entry.provenance; licenseDeclared = $licensing.declared; licenseConcluded = $licensing.concluded; checksums = @([ordered]@{ algorithm = 'SHA512'; checksumValue = [Convert]::ToHexString([Convert]::FromBase64String([string]$entry.packageSha512)).ToLowerInvariant() }) }
})
$modelArtifact = @($model.artifacts | Where-Object name -EQ 'model.onnx')[0]
$packages += [ordered]@{ SPDXID = 'SPDXRef-Model-MiniLM-L12-v2'; name = $model.model; versionInfo = $model.revision; downloadLocation = "$($model.source)/resolve/$($model.revision)/onnx/model.onnx"; licenseDeclared = 'Apache-2.0'; licenseConcluded = 'Apache-2.0'; checksums = @([ordered]@{ algorithm = 'SHA256'; checksumValue = $modelArtifact.sha256 }) }
$rerankerArtifact = @($reranker.artifacts | Where-Object name -EQ 'model.onnx')[0]
$packages += [ordered]@{ SPDXID = 'SPDXRef-Model-MS-Marco-MiniLM-L6-v2'; name = $reranker.model; versionInfo = $reranker.revision; downloadLocation = "$($reranker.source)/resolve/$($reranker.revision)/$($rerankerArtifact.path)"; licenseDeclared = 'Apache-2.0'; licenseConcluded = 'Apache-2.0'; checksums = @([ordered]@{ algorithm = 'SHA256'; checksumValue = $rerankerArtifact.sha256 }) }
$packages += [ordered]@{ SPDXID = 'SPDXRef-SQLite-Spellfix1'; name = 'SQLite spellfix1'; versionInfo = $spellfix.version; downloadLocation = 'https://github.com/sqlite/sqlite/tree/version-3.50.4/ext/misc/spellfix.c'; licenseDeclared = 'LicenseRef-SQLite-Public-Domain'; licenseConcluded = 'NOASSERTION'; checksums = @([ordered]@{ algorithm = 'SHA256'; checksumValue = $spellfix.sha256 }) }
$sbom = [ordered]@{ spdxVersion = 'SPDX-2.3'; dataLicense = 'CC0-1.0'; SPDXID = 'SPDXRef-DOCUMENT'; name = "Threadsmith.NET-$RuntimeIdentifier"; documentNamespace = "https://threadsmith.net/sbom/$RuntimeIdentifier/$((Get-FileHash $AssetsFile -Algorithm SHA256).Hash.ToLowerInvariant())"; creationInfo = [ordered]@{ created = '1970-01-01T00:00:00Z'; creators = @('Tool: Threadsmith.NET release engineering') }; packages = $packages; hasExtractedLicensingInfos = @($extractedLicenses.Values | Sort-Object { $_.licenseId }) + @([ordered]@{ licenseId = 'LicenseRef-SQLite-Public-Domain'; extractedText = (Get-Content -LiteralPath (Join-Path $SpellfixDirectory 'LICENSE.txt') -Raw).Trim() }) }
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'sbom.spdx.json'), (($sbom | ConvertTo-Json -Depth 8) + "`n"), [Text.UTF8Encoding]::new($false))
