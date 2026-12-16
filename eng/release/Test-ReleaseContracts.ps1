[CmdletBinding()]
param()
. (Join-Path $PSScriptRoot 'Release.Common.ps1')
$contractRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
Assert-ReleaseRid $contractRid
$failures = [Collections.Generic.List[string]]::new()
function Test-Contract([string] $Name, [scriptblock] $Test) {
    try { & $Test; Write-Host "PASS $Name" } catch { $failures.Add("${Name}: $($_.Exception.Message)$([Environment]::NewLine)$($_.ScriptStackTrace)") }
}

function New-LegalContractFixture {
    param([Parameter(Mandatory)][string] $Directory, [Parameter(Mandatory)][string] $RuntimeIdentifier)

    # Model restore inputs explicitly; these fixtures never represent a published binary.
    $review = & (Join-Path $PSScriptRoot 'Test-ReleaseLicenseEvidence.ps1')
    $libraries = [ordered]@{}
    foreach ($package in $review.components | Where-Object scope -EQ 'bundled-package') {
        $libraries["$($package.id)/$($package.version)"] = [ordered]@{ type = 'package'; sha512 = $package.packageSha512 }
    }
    $runtimeVersion = $review.windowsSelfContainedDecision.runtimeVersion
    $fixtureAssets = [ordered]@{
        libraries = $libraries
        project = @{ frameworks = @{ 'net11.0' = @{ downloadDependencies = @(
            @{ name = "Microsoft.NETCore.App.Runtime.$RuntimeIdentifier"; version = "[$runtimeVersion, $runtimeVersion]" }
        ) } } }
    }
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    $assetsFile = Join-Path $Directory 'project.assets.json'
    $fixtureAssets | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $assetsFile -Encoding utf8NoBOM

    # Legal generation needs metadata, not an executable library or a native compiler.
    $spellfixDirectory = Join-Path $Directory 'spellfix'
    New-Item -ItemType Directory -Path $spellfixDirectory | Out-Null
    @{ version = '3.50.4'; sha256 = ('a' * 64) } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $spellfixDirectory 'SOURCE.json') -Encoding utf8NoBOM
    Set-Content -LiteralPath (Join-Path $spellfixDirectory 'LICENSE.txt') -Value 'Contract-only SQLite public-domain notice fixture.' -Encoding utf8NoBOM
    return [pscustomobject]@{ AssetsFile = $assetsFile; SpellfixDirectory = $spellfixDirectory; Review = $review }
}

Test-Contract 'supported target matrix' {
    foreach ($rid in @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')) { Assert-ReleaseRid $rid }
    try { Assert-ReleaseRid 'linux-riscv64'; throw 'Unsupported RID was accepted.' } catch { if ($_.Exception.Message -eq 'Unsupported RID was accepted.') { throw } }
}
Test-Contract 'semantic versions' {
    Assert-ReleaseVersion '1.2.3'; Assert-ReleaseVersion '1.2.3-rc.1'
    try { Assert-ReleaseVersion 'v1.2.3'; throw 'Invalid version was accepted.' } catch { if ($_.Exception.Message -eq 'Invalid version was accepted.') { throw } }
}
Test-Contract 'workflow versions normalize once for manual and tag builds' {
    foreach ($inputVersion in @('0.1.1-beta1', 'v0.1.1-beta1', ' v0.1.1-beta1 ')) {
        $actual = Resolve-ReleaseWorkflowVersion -EventName workflow_dispatch -RequestedVersion $inputVersion -RefName main -RefType branch
        if ($actual -cne '0.1.1-beta1') { throw "Manual input '$inputVersion' was not normalized." }
    }
    $actual = Resolve-ReleaseWorkflowVersion -EventName push -RefName v0.1.1-beta1 -RefType tag
    if ($actual -cne '0.1.1-beta1') { throw 'Tag version was not normalized.' }
    foreach ($arguments in @(
        @{ EventName = 'workflow_dispatch'; RequestedVersion = '' },
        @{ EventName = 'workflow_dispatch'; RequestedVersion = 'vv0.1.1-beta1' },
        @{ EventName = 'workflow_dispatch'; RequestedVersion = '0.1' },
        @{ EventName = 'workflow_dispatch'; RequestedVersion = "0.1.1`nversion=2.0.0" },
        @{ EventName = 'push'; RefName = 'v0.1.1-beta1'; RefType = 'branch' },
        @{ EventName = 'push'; RefName = '0.1.1-beta1'; RefType = 'tag' }
    )) {
        try { Resolve-ReleaseWorkflowVersion @arguments; throw 'Invalid workflow version was accepted.' }
        catch { if ($_.Exception.Message -eq 'Invalid workflow version was accepted.') { throw } }
    }
}
Test-Contract 'source prompt filename catalog is readable' {
    Get-CodeDeclaredPromptNames -SourceRoot (Get-RepositoryRoot) | Out-Null
}
Test-Contract 'application prompt assets satisfy the real release catalog' {
    $root = Get-RepositoryRoot
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $payload = Join-Path $temporaryRoot "threadsmith-real-prompts-$([Guid]::NewGuid().ToString('N'))"
    try {
        $prompts = New-Item -ItemType Directory -Path (Join-Path $payload 'prompts') -Force
        $appDirectory = Join-Path $root 'src/Threadsmith.App'
        [xml] $project = Get-Content -LiteralPath (Join-Path $appDirectory 'Threadsmith.App.csproj') -Raw
        foreach ($asset in $project.SelectNodes('/Project/ItemGroup/ThreadsmithPromptAsset')) {
            $pattern = Join-Path $appDirectory $asset.Include.Replace('\', [IO.Path]::DirectorySeparatorChar)
            Get-ChildItem -Path $pattern -File | Copy-Item -Destination $prompts.FullName
        }
        foreach ($rid in @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')) {
            Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier $rid -SourceRoot $root
        }
    } finally {
        if (Test-Path -LiteralPath $payload) {
            $resolved = (Resolve-Path -LiteralPath $payload).Path
            if ([IO.Path]::GetDirectoryName($resolved) -ne $temporaryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) -or
                [IO.Path]::GetFileName($resolved) -notlike 'threadsmith-real-prompts-*') {
                throw 'Refusing cleanup outside the prompt contract temporary directory.'
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
Test-Contract 'shipped agent payload preserves source bytes and fails closed' {
    & (Join-Path $PSScriptRoot 'Test-AgentPackageContracts.ps1')
}
Test-Contract 'packaged source documentation has a complete local link closure' {
    & (Join-Path $PSScriptRoot 'Test-SourceDocumentation.ps1') | Out-Null
}
Test-Contract 'documentation source and payload stay complete, byte-exact, and confined' {
    & (Join-Path $PSScriptRoot 'Test-DocumentationContracts.ps1')
}
Test-Contract 'prompt payload is complete, collision-free, byte-exact, and validated for every RID' {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-prompts-contract-$([Guid]::NewGuid().ToString('N'))"
    $source = Join-Path $temp 'source'
    $payload = Join-Path $temp 'payload'
    $promptDirectory = Join-Path $payload 'prompts'
    $ownerDirectories = @(
        'src/Threadsmith.Context/Prompts',
        'src/Threadsmith.RepositoryIntelligence/Prompts',
        'src/Threadsmith.Execution/Prompts',
        'src/Threadsmith.Tools/Prompts',
        'src/Threadsmith.DotNet/Prompts',
        'src/Threadsmith.Skills/Prompts',
        'src/Threadsmith.Models/Prompts',
        'src/Threadsmith.Models.OpenAiCodex/Prompts',
        'src/Threadsmith.Mcp/Prompts'
    )
    try {
        $expectedPromptNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $coreDirectory = Join-Path $source 'src/Threadsmith.Core'
        New-Item -ItemType Directory -Path $coreDirectory -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path (Get-RepositoryRoot) 'src/Threadsmith.Core/PromptContracts.cs') -Destination $coreDirectory
        New-Item -ItemType Directory -Path $promptDirectory -Force | Out-Null
        for ($index = 0; $index -lt $ownerDirectories.Count; $index++) {
            $owner = Join-Path $source $ownerDirectories[$index]
            New-Item -ItemType Directory -Path $owner -Force | Out-Null
            $name = "Contract-Prompt-$index.md"
            $expectedPromptNames.Add($name) | Out-Null
            [IO.File]::WriteAllText((Join-Path $owner $name), "prompt-$index`n", [Text.UTF8Encoding]::new($false))
            Copy-Item -LiteralPath (Join-Path $owner $name) -Destination (Join-Path $promptDirectory $name)
        }
        foreach ($rid in @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')) {
            Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier $rid -SourceRoot $source -ExpectedPromptNames $expectedPromptNames
        }

        $first = Join-Path $promptDirectory 'Contract-Prompt-0.md'
        Remove-Item -LiteralPath $first
        try { Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier linux-x64 -SourceRoot $source -ExpectedPromptNames $expectedPromptNames; throw 'Missing prompt asset was accepted.' } catch { if ($_.Exception.Message -eq 'Missing prompt asset was accepted.') { throw } }
        Copy-Item -LiteralPath (Join-Path $source "$($ownerDirectories[0])/Contract-Prompt-0.md") -Destination $first

        $unexpected = Join-Path $promptDirectory 'Contract-Prompt-Unexpected.md'
        [IO.File]::WriteAllText($unexpected, 'unexpected', [Text.UTF8Encoding]::new($false))
        try { Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier linux-x64 -SourceRoot $source -ExpectedPromptNames $expectedPromptNames; throw 'Undeclared prompt asset was accepted.' } catch { if ($_.Exception.Message -eq 'Undeclared prompt asset was accepted.') { throw } }
        Remove-Item -LiteralPath $unexpected

        [IO.File]::WriteAllText($first, 'changed', [Text.UTF8Encoding]::new($false))
        try { Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier linux-x64 -SourceRoot $source -ExpectedPromptNames $expectedPromptNames; throw 'Changed prompt asset was accepted.' } catch { if ($_.Exception.Message -eq 'Changed prompt asset was accepted.') { throw } }
        Copy-Item -LiteralPath (Join-Path $source "$($ownerDirectories[0])/Contract-Prompt-0.md") -Destination $first -Force

        $collision = Join-Path $source "$($ownerDirectories[1])/contract-prompt-0.md"
        [IO.File]::WriteAllText($collision, 'collision', [Text.UTF8Encoding]::new($false))
        try { Assert-ReleasePromptPayload -PayloadDirectory $payload -RuntimeIdentifier linux-x64 -SourceRoot $source -ExpectedPromptNames $expectedPromptNames; throw 'Case-insensitive prompt collision was accepted.' } catch { if ($_.Exception.Message -eq 'Case-insensitive prompt collision was accepted.') { throw } }
    } finally { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }
}
Test-Contract 'workflow scripts are tracked' {
    $root = Get-RepositoryRoot
    foreach ($name in @('Publish-Release.ps1', 'Stage-Ripgrep.ps1', 'Stage-DotNetRuntimeLegal.ps1', 'New-ReleaseLegalArtifacts.ps1', 'Test-ReleaseLicenseEvidence.ps1', 'Test-ReleaseCompliance.ps1', 'New-ArtifactCompliance.ps1', 'Test-ArtifactPayload.ps1', 'Test-PackagedDocumentation.ps1', 'Test-StagedPayload.ps1', 'Test-RerankerPayload.ps1', 'Install-WindowsPackagingTools.ps1', 'Build-WindowsInstaller.ps1', 'Build-LinuxArchive.ps1', 'Build-MacPackage.ps1', 'New-ReleaseManifest.ps1', 'ripgrep-assets.json', 'windows-packaging-tools.json', 'release-license-evidence.json')) {
        $path = "eng/release/$name"
        if (-not (Test-Path (Join-Path $root $path))) { throw "Missing $path." }
        git -C $root ls-files --error-unmatch $path 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "$path is not tracked by Git." }
    }
}
Test-Contract 'Windows packaging tools are exact, hashed, and represented in release evidence' {
    $tools = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'windows-packaging-tools.json') -Raw | ConvertFrom-Json
    $invalidTools = @(
        $tools.schemaVersion -ne 1
        $tools.innoSetup.version -notmatch '^\d+\.\d+\.\d+$'
        $tools.innoExtract.version -notmatch '^\d+$'
        $tools.innoExtract.sha256 -notmatch '^[0-9a-f]{64}$'
        $tools.innoExtract.uri -notlike "$($tools.innoExtract.sourceRepository)/releases/download/$($tools.innoExtract.version)/*"
        $tools.innoExtract.licenseExpression -ne 'Zlib'
    ) -contains $true
    if ($invalidTools) {
        throw 'Windows packaging tools are not pinned to the approved manifest contract.'
    }
    $evidence = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release-license-evidence.json') -Raw | ConvertFrom-Json
    $innoSetup = @($evidence.components | Where-Object { $_.id -eq 'Inno Setup' })
    $innoExtract = @($evidence.components | Where-Object { $_.id -eq 'innoextract-win' })
    $evidenceMismatch = @(
        $innoSetup.Count -ne 1
        $innoSetup[0].version -ne $tools.innoSetup.version
        $innoExtract.Count -ne 1
        $innoExtract[0].version -ne $tools.innoExtract.version
        $innoExtract[0].licenseExpression -ne $tools.innoExtract.licenseExpression
    ) -contains $true
    if ($evidenceMismatch) {
        throw 'Windows packaging tool evidence does not match the pinned tool manifest.'
    }
}
Test-Contract 'release-license evidence is closed, current, and fail-closed' {
    & (Join-Path $PSScriptRoot 'Test-ReleaseLicenseEvidence.ps1') | Out-Null
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-evidence-contract-$([Guid]::NewGuid().ToString('N')).json"
    try {
        $changed = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release-license-evidence.json') -Raw | ConvertFrom-Json
        $changed.windowsSelfContainedDecision.expiresOn = '2000-01-01'
        $changed | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $temp -Encoding utf8NoBOM
        try { & (Join-Path $PSScriptRoot 'Test-ReleaseLicenseEvidence.ps1') -EvidencePath $temp; throw 'Expired evidence was accepted.' } catch { if ($_.Exception.Message -eq 'Expired evidence was accepted.') { throw } }
        $changed = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release-license-evidence.json') -Raw | ConvertFrom-Json
        ($changed.components | Where-Object id -EQ 'TUIKit').packageSha512 = 'invalid-digest'
        $changed | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $temp -Encoding utf8NoBOM
        try { & (Join-Path $PSScriptRoot 'Test-ReleaseLicenseEvidence.ps1') -EvidencePath $temp; throw 'Invalid package digest was accepted.' } catch {
            if ($_.Exception.Message -ne 'Bundled package TUIKit has no closed package digest.') { throw }
        }
    } finally { Remove-Item $temp -Force -ErrorAction SilentlyContinue }
}
Test-Contract 'legal artifacts are deterministic and enforce exact restore closure using isolated fixtures' {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-legal-contract-$([Guid]::NewGuid().ToString('N'))"
    try {
        $fixture = New-LegalContractFixture -Directory $temp -RuntimeIdentifier $contractRid
        $assets = $fixture.AssetsFile
        $generator = Join-Path $PSScriptRoot 'New-ReleaseLegalArtifacts.ps1'
        & $generator -AssetsFile $assets -OutputDirectory (Join-Path $temp 'a') -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
        & $generator -AssetsFile $assets -OutputDirectory (Join-Path $temp 'b') -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
        foreach ($name in @('THIRD-PARTY-NOTICES.txt', 'sbom.spdx.json')) {
            if ((Get-FileHash (Join-Path $temp "a/$name")).Hash -ne (Get-FileHash (Join-Path $temp "b/$name")).Hash) { throw "$name is not deterministic." }
        }
        $notices = Get-Content (Join-Path $temp 'a/THIRD-PARTY-NOTICES.txt') -Raw
        $tui = @($fixture.Review.components | Where-Object id -EQ 'TUIKit')[0]
        if (-not $notices.Contains("TUIKit $($tui.version)") -or -not $notices.Contains('DO WHAT THE FUCK YOU WANT TO PUBLIC LICENSE')) { throw 'TUIKit code/font notices are missing.' }
        if (-not $notices.Contains('SQLite is in the public domain.', [StringComparison]::Ordinal)) { throw 'Critical SQLite notice treatment is missing.' }
        if ($notices.Contains('PrettyPrompt 6.0.4', [StringComparison]::Ordinal)) { throw 'Retired frontend remains in the release notices.' }

        # A policy disposition is not an SPDX license expression or a legal conclusion.
        $sbom = Get-Content (Join-Path $temp 'a/sbom.spdx.json') -Raw | ConvertFrom-Json
        foreach ($entry in $fixture.Review.components | Where-Object { $_.scope -eq 'bundled-package' -and $_.licenseExpression -eq 'custom-approved' }) {
            $identity = [Text.Encoding]::UTF8.GetBytes("$($entry.id)/$($entry.version)")
            $expectedId = "LicenseRef-Package-$([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($identity)).ToLowerInvariant())"
            $package = @($sbom.packages | Where-Object name -EQ $entry.id)
            $license = @($sbom.hasExtractedLicensingInfos | Where-Object licenseId -EQ $expectedId)
            $text = Get-Content -LiteralPath (Join-Path $PSScriptRoot $entry.licenseText) -Raw
            if ($package.Count -ne 1 -or $package[0].licenseDeclared -cne $expectedId -or $package[0].licenseConcluded -cne 'NOASSERTION' -or
                $license.Count -ne 1 -or $license[0].extractedText -cne $text) { throw "Custom SPDX license was not preserved correctly: $($entry.id)" }
        }
        if (@($sbom.packages | Where-Object { $_.licenseDeclared -eq 'custom-approved' -or $_.licenseConcluded -eq 'custom-approved' }).Count) { throw 'Policy approval marker leaked into SPDX licensing.' }

        # Reject independently corrupted inputs rather than relying on a prior contract's setup.
        $corruptPath = Join-Path $temp 'corrupt-assets.json'
        $corruptAssets = Get-Content -LiteralPath $assets -Raw | ConvertFrom-Json
        $corruptAssets.libraries."$($tui.id)/$($tui.version)".sha512 = [Convert]::ToBase64String([byte[]]::new(64))
        $corruptAssets | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $corruptPath -Encoding utf8NoBOM
        try {
            & $generator -AssetsFile $corruptPath -OutputDirectory (Join-Path $temp 'corrupt') -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
            throw 'Changed restored package digest was accepted.'
        } catch {
            if ($_.Exception.Message -ne "Resolved package $($tui.id)/$($tui.version) does not match reviewed evidence.") { throw }
        }

        $corruptAssets = Get-Content -LiteralPath $assets -Raw | ConvertFrom-Json
        $corruptAssets.project.frameworks.'net11.0'.downloadDependencies = @()
        $corruptAssets | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $corruptPath -Encoding utf8NoBOM
        try {
            & $generator -AssetsFile $corruptPath -OutputDirectory (Join-Path $temp 'missing-runtime') -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
            throw 'Missing runtime pack was accepted.'
        } catch {
            if ($_.Exception.Message -ne "Restore closure does not contain the requested $contractRid runtime pack.") { throw }
        }

        $corruptAssets = Get-Content -LiteralPath $assets -Raw | ConvertFrom-Json
        $corruptAssets.libraries.PSObject.Properties.Remove("$($tui.id)/$($tui.version)")
        $corruptAssets | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $corruptPath -Encoding utf8NoBOM
        try {
            & $generator -AssetsFile $corruptPath -OutputDirectory (Join-Path $temp 'stale-evidence') -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
            throw 'Stale package evidence was accepted.'
        } catch {
            if ($_.Exception.Message -ne 'Reviewed bundled-package evidence is stale relative to the exact release closure.') { throw }
        }
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force } }
}
Test-Contract 'runtime legal staging binds exact RID and rejects omissions' {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-runtime-legal-contract-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory (Join-Path $temp 'source'), (Join-Path $temp 'stage') -Force | Out-Null
    try {
        Set-Content (Join-Path $temp 'source/LICENSE.txt') 'runtime license' -NoNewline
        Set-Content (Join-Path $temp 'source/THIRD-PARTY-NOTICES.TXT') 'runtime notices' -NoNewline
        $fixture = New-LegalContractFixture -Directory (Join-Path $temp 'fixture') -RuntimeIdentifier $contractRid
        $assets = $fixture.AssetsFile
        & (Join-Path $PSScriptRoot 'Stage-DotNetRuntimeLegal.ps1') -RuntimeIdentifier $contractRid -StageDirectory (Join-Path $temp 'stage') -AssetsFile $assets -RuntimeLegalDirectory (Join-Path $temp 'source')
        $provenance = Get-Content (Join-Path $temp 'stage/third-party/dotnet-runtime/PROVENANCE.json') -Raw | ConvertFrom-Json
        if ($provenance.runtimeIdentifier -ne $contractRid -or $provenance.files.Count -ne 2) { throw 'Runtime provenance did not bind both files to the RID.' }
        Remove-Item (Join-Path $temp 'source/THIRD-PARTY-NOTICES.TXT')
        try { & (Join-Path $PSScriptRoot 'Stage-DotNetRuntimeLegal.ps1') -RuntimeIdentifier $contractRid -StageDirectory (Join-Path $temp 'stage-2') -AssetsFile $assets -RuntimeLegalDirectory (Join-Path $temp 'source'); throw 'Missing runtime notices were accepted.' } catch { if ($_.Exception.Message -eq 'Missing runtime notices were accepted.') { throw } }
    } finally { Remove-Item $temp -Recurse -Force }
}
Test-Contract 'ripgrep assets are official, licensed, hashed, and complete' {
    $root = Get-RepositoryRoot
    $manifest = Get-Content -LiteralPath (Join-Path $root 'eng/release/ripgrep-assets.json') -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 2 -or $manifest.product -ne 'ripgrep' -or $manifest.version -notmatch '^\d+\.\d+\.\d+$') { throw 'Ripgrep manifest identity is invalid.' }
    if ($manifest.sourceRepository -ne 'https://github.com/BurntSushi/ripgrep') { throw 'Ripgrep source repository is not the official upstream repository.' }
    if ($manifest.licenseExpression -ne 'MIT OR Unlicense' -or $manifest.selectedLicense -ne 'MIT') { throw 'Ripgrep licensing metadata is not the approved permissive contract.' }
    $expected = @('linux-arm64', 'linux-x64', 'osx-arm64', 'osx-x64', 'win-arm64', 'win-x64')
    $actual = @($manifest.assets.PSObject.Properties.Name | Sort-Object)
    if ([string]::Join(',', $actual) -ne [string]::Join(',', $expected)) { throw 'Ripgrep assets do not cover exactly the supported RID matrix.' }
    foreach ($rid in $expected) {
        $asset = $manifest.assets.PSObject.Properties[$rid].Value
        if ($asset.licenseFiles.'LICENSE-MIT' -notmatch '^[0-9a-f]{64}$' -or $asset.licenseFiles.UNLICENSE -notmatch '^[0-9a-f]{64}$') { throw "Ripgrep license-file digests are not pinned for $rid." }
        if ($asset.sha256 -notmatch '^[0-9a-f]{64}$') { throw "Ripgrep asset $rid does not have a pinned SHA-256 digest." }
        if ($asset.archive -notmatch "^ripgrep-$([regex]::Escape($manifest.version))-") { throw "Ripgrep asset $rid does not pin the approved version." }
        if ($asset.executable -ne $(if ($rid.StartsWith('win-')) { 'rg.exe' } else { 'rg' })) { throw "Ripgrep asset $rid has the wrong executable name." }
    }
}
Test-Contract 'ripgrep per-RID license and provenance validation is fail-closed' {
    & (Join-Path $PSScriptRoot 'Test-RipgrepLicenseContracts.ps1') | Out-Null
}
Test-Contract 'ripgrep staging rejects archive digest mismatch before extraction' {
    $root = Get-RepositoryRoot
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-ripgrep-contract-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $temp | Out-Null
    try {
        $archive = Join-Path $temp 'changed.zip'
        [IO.File]::WriteAllText($archive, 'not the pinned archive')
        try {
            & (Join-Path $root 'eng/release/Stage-Ripgrep.ps1') -RuntimeIdentifier win-x64 -StageDirectory (Join-Path $temp 'stage') -WorkingDirectory (Join-Path $temp 'work') -ArchivePath $archive
            throw 'Changed ripgrep archive was accepted.'
        } catch {
            if ($_.Exception.Message -eq 'Changed ripgrep archive was accepted.' -or $_.Exception.Message -notmatch 'did not match') { throw }
        }
    } finally { Remove-Item $temp -Recurse -Force }
}
Test-Contract 'embedding manifest pins source, legal evidence, and all six native runtimes' {
    $root = Get-RepositoryRoot
    $manifest = Get-Content -LiteralPath (Join-Path $root 'src/Threadsmith.Embeddings.Local/minilm-assets.json') -Raw | ConvertFrom-Json
    if ($manifest.source -ne 'https://huggingface.co/sentence-transformers/all-MiniLM-L12-v2' -or $manifest.revision -notmatch '^[0-9a-f]{40}$' -or $manifest.license -ne 'Apache-2.0' -or $manifest.dimensions -ne 384 -or $manifest.maxInputTokens -ne 256) { throw 'Embedding manifest identity or model behavior is invalid.' }
    foreach ($rid in @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')) {
        $native = $manifest.nativeAssets.PSObject.Properties[$rid].Value
        if ($native.sha256 -notmatch '^[0-9a-f]{64}$' -or $native.bytes -le 0) { throw "Embedding native asset is unpinned for $rid." }
    }
    foreach ($asset in $manifest.artifacts) {
        if ($asset.sha256 -notmatch '^[0-9a-f]{64}$' -or $asset.bytes -le 0) { throw 'Embedding model artifact is unpinned.' }
    }
    foreach ($script in @('eng/Stage-EmbeddingAssets.ps1', 'eng/release/Test-EmbeddingPayload.ps1')) {
        $tokens = $null
        $errors = $null
        [Management.Automation.Language.Parser]::ParseFile((Join-Path $root $script), [ref]$tokens, [ref]$errors) | Out-Null
        if ($errors.Count -gt 0) { throw "Embedding script $script does not parse." }
    }
}
Test-Contract 'reranker manifest is represented in generated legal evidence' {
    $root = Get-RepositoryRoot
    $manifest = Get-Content -LiteralPath (Join-Path $root 'src/Threadsmith.Reranking.Local/crossencoder-assets.json') -Raw | ConvertFrom-Json
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-reranker-legal-$([Guid]::NewGuid().ToString('N'))"
    $temp = [IO.Path]::GetFullPath($temp)
    $expectedParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($temp) -ne $expectedParent) { throw 'Reranker legal fixture escaped its temporary parent.' }
    New-Item -ItemType Directory -Path $temp | Out-Null
    try {
        $fixture = New-LegalContractFixture -Directory (Join-Path $temp 'fixture') -RuntimeIdentifier $contractRid
        & (Join-Path $PSScriptRoot 'New-ReleaseLegalArtifacts.ps1') -AssetsFile $fixture.AssetsFile -OutputDirectory $temp -RuntimeIdentifier $contractRid -SpellfixDirectory $fixture.SpellfixDirectory
        $notice = Get-Content (Join-Path $temp 'THIRD-PARTY-NOTICES.txt') -Raw
        $sbom = Get-Content (Join-Path $temp 'sbom.spdx.json') -Raw | ConvertFrom-Json
        if (-not $notice.Contains($manifest.model) -or -not @($sbom.packages | Where-Object { $_.name -eq $manifest.model -and $_.versionInfo -eq $manifest.revision }).Count) { throw 'Reranker model is absent from generated legal evidence.' }
    } finally {
        if ((Resolve-Path -LiteralPath $temp).Path -ne $temp -or (Get-Item -LiteralPath $temp).Name -notlike 'threadsmith-reranker-legal-*') { throw 'Refusing cleanup of an unexpected fixture root.' }
        Remove-Item -LiteralPath $temp -Recurse -Force
    }
}
Test-Contract 'release PowerShell scripts parse' {
    $root = Get-RepositoryRoot
    foreach ($script in Get-ChildItem -LiteralPath (Join-Path $root 'eng/release') -Filter '*.ps1' -File) {
        $tokens = $null
        $errors = $null
        [Management.Automation.Language.Parser]::ParseFile($script.FullName, [ref]$tokens, [ref]$errors) | Out-Null
        if ($errors.Count -gt 0) { throw "$($script.Name) has PowerShell parse errors: $($errors[0].Message)" }
    }
}
Test-Contract 'aggregate manifest rejects partial sets and records the complete matrix' {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-release-contract-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $temp | Out-Null
    try {
        $names = @('win-x64-setup.exe', 'win-arm64-setup.exe', 'linux-x64.tar.gz', 'linux-arm64.tar.gz', 'osx-x64.pkg', 'osx-arm64.pkg')
        foreach ($name in $names) {
            $artifact = Join-Path $temp "Threadsmith-1.2.3-$name"
            Set-Content $artifact "payload-$name" -NoNewline
            $rid = $name -replace '-setup\.exe$|\.tar\.gz$|\.pkg$', ''
            [ordered]@{ schemaVersion = 1; outcome = 'passed'; runtimeIdentifier = $rid; artifact = [IO.Path]::GetFileName($artifact); artifactSha256 = (Get-FileHash $artifact -Algorithm SHA256).Hash.ToLowerInvariant(); stagedPayloadSha256 = ('a' * 64); componentCount = 1 } | ConvertTo-Json | Set-Content "$artifact.compliance.json" -Encoding utf8NoBOM
        }
        & (Join-Path $PSScriptRoot 'New-ReleaseManifest.ps1') -Version 1.2.3 -ReleaseTag v1.2.3 -SourceCommit 0123456789abcdef -ArtifactDirectory $temp
        $manifest = Get-Content (Join-Path $temp 'release-manifest.json') -Raw | ConvertFrom-Json
        if ($manifest.artifacts.Count -ne 6) { throw 'Manifest did not record all six artifacts.' }
        Remove-Item (Join-Path $temp 'Threadsmith-1.2.3-linux-arm64.tar.gz')
        try { & (Join-Path $PSScriptRoot 'New-ReleaseManifest.ps1') -Version 1.2.3 -ReleaseTag v1.2.3 -SourceCommit 0123456789abcdef -ArtifactDirectory $temp; throw 'Partial set was accepted.' } catch { if ($_.Exception.Message -eq 'Partial set was accepted.') { throw } }
    } finally { Remove-Item $temp -Recurse -Force }
}
if ($failures.Count -gt 0) { throw ($failures -join [Environment]::NewLine) }
Write-Host 'All release contracts passed.'
