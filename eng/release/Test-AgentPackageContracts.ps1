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
