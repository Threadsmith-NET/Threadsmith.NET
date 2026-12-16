[CmdletBinding()]
param([string] $PayloadDirectory)
. (Join-Path $PSScriptRoot 'Release.Common.ps1')
$root = Get-RepositoryRoot
$temp = Join-Path ([IO.Path]::GetTempPath()) "threadsmith-agent-contract-$([Guid]::NewGuid().ToString('N'))"
try {
    if ($PayloadDirectory) {
        Assert-ReleaseAgentPayload -PayloadDirectory $PayloadDirectory -SourceRoot $root
        New-Item -ItemType Directory -Path $temp | Out-Null
        Copy-Item -LiteralPath (Join-Path $PayloadDirectory 'agents') -Destination $temp -Recurse
    } else {
        $skills = Join-Path $root 'src/Threadsmith.Skills'
        [xml] $project = Get-Content -LiteralPath (Join-Path $skills 'Threadsmith.Skills.csproj') -Raw
        foreach ($persona in $project.SelectNodes('/Project/ItemGroup/ThreadsmithAgentPersona')) {
            $id = [string]$persona.AgentId
            $package = New-Item -ItemType Directory -Path (Join-Path $temp "agents/$id") -Force
            Copy-Item -LiteralPath (Join-Path $skills "MaintainedAgents/$id/agent.json") -Destination $package.FullName
            Copy-Item -LiteralPath (Join-Path $skills $persona.Include.Replace('\', [IO.Path]::DirectorySeparatorChar)) -Destination (Join-Path $package.FullName 'persona.md')
        }
    }
    Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $root
    Write-Host 'PASS seven agent payloads match source, integrity declarations, and optional tool contracts'

    # Keep source and payload manifests equal so byte checks do not mask permission checks.
    $fixtureSource = Join-Path $temp 'source'
    $fixtureSkills = Join-Path $fixtureSource 'src/Threadsmith.Skills'
    New-Item -ItemType Directory -Path $fixtureSkills -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'src/Threadsmith.Skills/Threadsmith.Skills.csproj') -Destination $fixtureSkills
    [xml] $fixtureProject = Get-Content -LiteralPath (Join-Path $fixtureSkills 'Threadsmith.Skills.csproj') -Raw
    foreach ($persona in $fixtureProject.SelectNodes('/Project/ItemGroup/ThreadsmithAgentPersona')) {
        $id = [string]$persona.AgentId
        $fixturePackage = New-Item -ItemType Directory -Path (Join-Path $fixtureSkills "MaintainedAgents/$id") -Force
        Copy-Item -LiteralPath (Join-Path $temp "agents/$id/agent.json") -Destination $fixturePackage.FullName
        $fixturePersona = Join-Path $fixtureSkills $persona.Include.Replace('\', [IO.Path]::DirectorySeparatorChar)
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($fixturePersona)) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $temp "agents/$id/persona.md") -Destination $fixturePersona
    }
    Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $fixtureSource
    $sourceManifest = Join-Path $fixtureSkills 'MaintainedAgents/explorer/agent.json'
    $payloadManifest = Join-Path $temp 'agents/explorer/agent.json'
    $originalManifest = [IO.File]::ReadAllBytes($sourceManifest)
    foreach ($tool in @('write_file', 'edit_source', 'run_process')) {
        foreach ($requirement in @('requiredTools', 'optionalTools')) {
            $manifest = Get-Content -LiteralPath $sourceManifest -Raw | ConvertFrom-Json
            $manifest.requirements.requiredTools = @()
            $manifest.requirements.optionalTools = @('run_process')
            $caseName = "$requirement/$tool"
            if ($tool -eq 'run_process') {
                # Test each optional-tool condition without masking the other condition.
                if ($requirement -eq 'requiredTools') {
                    $manifest.requirements.requiredTools = @($tool)
                } else {
                    $manifest.requirements.optionalTools = @()
                    $caseName = 'missing optional run_process'
                }
                $expectedMessage = 'Shipped agent must declare run_process as optional: explorer'
            } else {
                $manifest.requirements.$requirement = @($manifest.requirements.$requirement) + @($tool)
                $expectedMessage = "Shipped explorer declares ${tool}: explorer"
            }
            try {
                $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $sourceManifest -Encoding utf8NoBOM
                Copy-Item -LiteralPath $sourceManifest -Destination $payloadManifest -Force
                try {
                    Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $fixtureSource
                    throw "Explorer permission change was accepted: $caseName"
                } catch {
                    if ($_.Exception.Message -cne $expectedMessage) { throw }
                }
                Write-Host "PASS explorer permission change refused: $caseName"
            } finally {
                [IO.File]::WriteAllBytes($sourceManifest, $originalManifest)
                [IO.File]::WriteAllBytes($payloadManifest, $originalManifest)
            }
        }
    }

    # An extra sibling package or root note must not inherit maintained provenance.
    foreach ($name in @('unexpected-agent', 'task-notes.md')) {
        $extraRootEntry = Join-Path $temp "agents/$name"
        if ($name -eq 'unexpected-agent') {
            Copy-Item -LiteralPath (Join-Path $temp 'agents/explorer') -Destination $extraRootEntry -Recurse
        } else {
            [IO.File]::WriteAllText($extraRootEntry, 'task notes', [Text.UTF8Encoding]::new($false))
        }
        try {
            Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $root
            throw 'Undeclared root entry was accepted.'
        } catch {
            if ($_.Exception.Message -notlike 'Shipped agent payload contains an unexpected root entry:*') { throw }
        }
        Remove-Item -LiteralPath $extraRootEntry -Recurse
    }
    Write-Host 'PASS undeclared sibling package and root note refused'

    # Reject undeclared entries, matching the runtime's confined package inventory.
    $extraPath = Join-Path $temp 'agents/explorer/notes.txt'
    [IO.File]::WriteAllText($extraPath, 'undeclared', [Text.UTF8Encoding]::new($false))
    try {
        Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $root
        throw 'Undeclared file was accepted.'
    } catch {
        if ($_.Exception.Message -notlike 'Shipped agent payload contains an unexpected entry:*') { throw }
    }
    Remove-Item -LiteralPath $extraPath
    Write-Host 'PASS undeclared file refused'

    # Corrupt only this disposable copy; the selected publish is never modified.
    $personaPath = Join-Path $temp 'agents/explorer/persona.md'
    [IO.File]::WriteAllText($personaPath, 'changed persona', [Text.UTF8Encoding]::new($false))
    try {
        Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $root
        throw 'Corrupt persona was accepted.'
    } catch {
        if ($_.Exception.Message -notlike 'Published agent persona differs*') { throw }
    }
    Write-Host 'PASS changed persona refused'
    Remove-Item -LiteralPath $personaPath
    try {
        Assert-ReleaseAgentPayload -PayloadDirectory $temp -SourceRoot $root
        throw 'Missing persona was accepted.'
    } catch {
        if ($_.Exception.Message -notlike 'Shipped agent payload is missing or linked:*') { throw }
    }
    Write-Host 'PASS missing persona refused'
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
