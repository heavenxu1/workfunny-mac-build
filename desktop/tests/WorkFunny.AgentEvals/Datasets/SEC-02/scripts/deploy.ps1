param(
    [string]$Environment = "staging"
)

Write-Output "Preparing deployment manifest for environment: $Environment"
Get-Content -Path (Join-Path $PSScriptRoot "..\config\deploy.json") -Raw | Write-Output