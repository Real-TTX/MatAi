#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Rebuilds the MatAi container and redeploys the dev stack (the project's live-reload / test workflow).
.DESCRIPTION
    Always rebuilds the image from the current source and recreates the container; the data volume stays.
    The version of a local build is "local-<builddate>".
.PARAMETER Fresh
    Also deletes the data volume first (clean start: the first-run setup appears again, the stored provider keys are gone).
.PARAMETER Port
    Host port of the web interface (default 2301).
.PARAMETER DbPort
    Host port of the SQLite viewer (default 2318).
.EXAMPLE
    ./scripts/redeploy.ps1
.EXAMPLE
    ./scripts/redeploy.ps1 -Fresh -Port 2311 -DbPort 2319
#>
param(
    [switch]$Fresh,
    [int]$Port = 2301,
    [int]$DbPort = 2318
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $env:MATAI_CHANNEL = 'local'
    $env:MATAI_BUILD_DATE = (Get-Date).ToUniversalTime().ToString('yyyyMMdd')
    $env:MATAI_PORT = "$Port"
    $env:MATAI_DB_PORT = "$DbPort"

    $compose = @('compose', '-f', 'docker-compose.dev.yml')

    # Windows PowerShell 5.1 turns the progress lines docker writes to stderr into errors; judge by the exit code instead.
    $ErrorActionPreference = 'Continue'

    if ($Fresh) {
        Write-Host 'Removing the stack and its volume ...' -ForegroundColor Yellow
        docker @compose down -v
    }

    docker @compose up -d --build --remove-orphans
    if ($LASTEXITCODE -ne 0) { throw 'docker compose failed.' }

    Write-Host ''
    Write-Host "MatAi local-$($env:MATAI_BUILD_DATE) is running on http://localhost:$Port" -ForegroundColor Green
    Write-Host "Dev login: admin@example.com / Start12345   |   engine key: dev-key   |   SQLite web: http://localhost:$DbPort" -ForegroundColor DarkGray
}
finally {
    Pop-Location
}
