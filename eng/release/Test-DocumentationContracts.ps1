[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $temporaryRoot "threadsmith-docs-contract-$([Guid]::NewGuid().ToString('N'))"
$source = Join-Path $fixture 'source'
$stage = Join-Path $fixture 'stage'
$bundle = Join-Path $stage 'ThreadsmithDocs'
$validator = Join-Path $PSScriptRoot 'Test-PackagedDocumentation.ps1'

function Assert-Rejected([string] $Name, [string] $ExpectedMessage) {
    try {
        & $validator -StageDirectory $stage -SourceRoot $source | Out-Null
    } catch {
        if ($_.Exception.Message -notlike $ExpectedMessage) { throw }
        Write-Host "PASS $Name"
        return
    }
    throw "$Name was accepted."
}

try {
    # Build a minimal source and matching bundle with an unlisted root page and new nested section.
    foreach ($directory in @('docs/new-section/nested', 'src/Threadsmith.App')) {
        New-Item -ItemType Directory -Path (Join-Path $source $directory) -Force | Out-Null
    }
    New-Item -ItemType Directory -Path $bundle -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $source 'README.md'), "# Help`n[Guide](docs/new-guide.md)`n")
    [IO.File]::WriteAllText((Join-Path $source 'docs/new-guide.md'), "# Guide`n[Details](new-section/nested/details.md)`n")
    [IO.File]::WriteAllText((Join-Path $source 'docs/new-section/nested/details.md'), "# Details`nPublished help.`n")
    $manifest = [ordered]@{
        schemaVersion = 1
        bundleId = 'threadsmith-docs'
        bundleVersion = 1
        allowedFiles = @('manifest.json', 'README.md')
        includedPrefixes = @('docs/')
        requiredFiles = @('README.md')
        excludedPrefixes = @('docs/implementation-plans/', 'docs/features/', 'artifacts/')
    }
    $manifestPath = Join-Path $source 'src/Threadsmith.App/ThreadsmithDocs.manifest.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json))
    Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $bundle 'manifest.json')
    Copy-Item -LiteralPath (Join-Path $source 'README.md') -Destination $bundle
    Copy-Item -LiteralPath (Join-Path $source 'docs') -Destination $bundle -Recurse
    & $validator -StageDirectory $stage -SourceRoot $source | Out-Null
    Write-Host 'PASS new root and nested documentation are admitted without catalog entries'

    # A document omitted from packaging must fail even if it is not a required core page.
    $details = Join-Path $bundle 'docs/new-section/nested/details.md'
    Remove-Item -LiteralPath $details
    Assert-Rejected 'omitted source document' 'Packaged documentation omits source file: docs/new-section/nested/details.md'
    Copy-Item -LiteralPath (Join-Path $source 'docs/new-section/nested/details.md') -Destination $details

    $stale = Join-Path $bundle 'docs/stale.md'
    [IO.File]::WriteAllText($stale, '# Removed')
    Assert-Rejected 'stale document in reused output' 'Packaged documentation contains a stale source file: docs/stale.md'
    Remove-Item -LiteralPath $stale

    [IO.File]::WriteAllText($details, '# Changed')
    Assert-Rejected 'changed published bytes' 'Packaged documentation differs from source: docs/new-section/nested/details.md'
    Copy-Item -LiteralPath (Join-Path $source 'docs/new-section/nested/details.md') -Destination $details -Force

    # Non-documentation and excluded planning content cannot enter the help bundle.
    $generated = Join-Path $bundle 'docs/generated.json'
    [IO.File]::WriteAllText($generated, '{}')
    Assert-Rejected 'generated non-Markdown artifact' 'Packaged documentation contains an unmanifested file: docs/generated.json'
    Remove-Item -LiteralPath $generated

    $planning = Join-Path $bundle 'docs/implementation-plans'
    New-Item -ItemType Directory -Path $planning | Out-Null
    [IO.File]::WriteAllText((Join-Path $planning 'plan.md'), '# Plan')
    Assert-Rejected 'excluded planning content' 'Packaged documentation contains excluded content: docs/implementation-plans/plan.md'
    Remove-Item -LiteralPath $planning -Recurse

    # Links must resolve inside the bundle even when source and published bytes agree.
    $sourceGuide = Join-Path $source 'docs/new-guide.md'
    $publishedGuide = Join-Path $bundle 'docs/new-guide.md'
    [IO.File]::WriteAllText($sourceGuide, "# Guide`n[Missing](missing.md)`n")
    Copy-Item -LiteralPath $sourceGuide -Destination $publishedGuide -Force
    Assert-Rejected 'broken local link' '*missing or escaping local link*missing.md*'
    [IO.File]::WriteAllText($sourceGuide, "# Guide`n[Outside](../../outside.md)`n")
    Copy-Item -LiteralPath $sourceGuide -Destination $publishedGuide -Force
    Assert-Rejected 'escaping local link' '*missing or escaping local link*../../outside.md*'
} finally {
    if (Test-Path -LiteralPath $fixture) {
        $resolved = (Resolve-Path -LiteralPath $fixture).Path
        if ([IO.Path]::GetDirectoryName($resolved) -ne $temporaryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) -or
            [IO.Path]::GetFileName($resolved) -notlike 'threadsmith-docs-contract-*') {
            throw 'Refusing cleanup outside the documentation contract temporary directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
Write-Host 'All documentation contracts passed.'
