[CmdletBinding()]
param(
    [string]$PythonPath = "python",
    [string]$HostAddress = "127.0.0.123",
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$python = (Get-Command $PythonPath -ErrorAction Stop).Source
$output = Join-Path $repoRoot ("artifacts\qa\loopback-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $output -Force | Out-Null
$ready = Join-Path $output "ready.json"
$audit = Join-Path $output "authentication.jsonl"
$serverScript = Join-Path $PSScriptRoot "qa\read_only_servers.py"
$server = Start-Process -FilePath $python -ArgumentList @(
    "`"$serverScript`"", "--host", $HostAddress, "--ready", "`"$ready`"", "--audit", "`"$audit`"") `
    -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $output "server.stdout.log") `
    -RedirectStandardError (Join-Path $output "server.stderr.log")
$previousVariables = @{}
$fixtureVariables = @{
    PANEL_EXTRACTOR_LOOPBACK_TEST_HOST = $HostAddress
    PANEL_EXTRACTOR_LOOPBACK_TEST_FTP_PORT = "0"
    PANEL_EXTRACTOR_LOOPBACK_TEST_SFTP_PORT = "0"
    PANEL_EXTRACTOR_FTP_TEST_HOST = $HostAddress
    PANEL_EXTRACTOR_FTP_TEST_PORT = "21"
    PANEL_EXTRACTOR_FTP_TEST_USERNAME = "normal"
    PANEL_EXTRACTOR_FTP_TEST_PASSWORD = "password"
}
foreach ($name in $fixtureVariables.Keys)
{
    $previousVariables[$name] = [Environment]::GetEnvironmentVariable($name, "Process")
}
Push-Location $repoRoot
try
{
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (!(Test-Path -LiteralPath $ready))
    {
        if ($server.HasExited -or [DateTime]::UtcNow -ge $deadline)
        {
            Get-Content (Join-Path $output "server.stderr.log") | Write-Host
            throw "The loopback QA servers did not start."
        }
        Start-Sleep -Milliseconds 100
    }

    $ports = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
    $fixtureVariables.PANEL_EXTRACTOR_FTP_TEST_PORT = [string]$ports.ftp_port
    $fixtureVariables.PANEL_EXTRACTOR_LOOPBACK_TEST_FTP_PORT = [string]$ports.ftp_port
    $fixtureVariables.PANEL_EXTRACTOR_LOOPBACK_TEST_SFTP_PORT = [string]$ports.sftp_port
    foreach ($name in $fixtureVariables.Keys)
    {
        [Environment]::SetEnvironmentVariable($name, $fixtureVariables[$name], "Process")
    }
    $arguments = @("test", "PanelExtractor.sln", "--configuration", "Release",
        "--filter", "TestCategory=Loopback|FullyQualifiedName~ReadOnlyFtpClientIntegrationTests",
        "--logger", "trx;LogFileName=loopback.trx",
        "--results-directory", $output)
    if ($NoBuild) { $arguments += "--no-build" }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Loopback transport tests failed." }
    $attempts = @(Get-Content -LiteralPath $audit | ForEach-Object { $_ | ConvertFrom-Json })
    $accepted = @($attempts | Where-Object accepted)
    $rejected = @($attempts | Where-Object { !$_.accepted })
    if ($attempts.Count -ne 13 -or $accepted.Count -ne 10 -or $rejected.Count -ne 3)
    {
        throw "Unexpected login attempt counts; check $audit for retries or skipped authentication."
    }
    Write-Host "Loopback QA evidence: $output"
}
finally
{
    foreach ($name in $previousVariables.Keys)
    {
        [Environment]::SetEnvironmentVariable($name, $previousVariables[$name], "Process")
    }
    if (!$server.HasExited)
    {
        New-Item -ItemType File -Path ([IO.Path]::ChangeExtension($ready, ".stop")) -Force | Out-Null
        if (!$server.WaitForExit(5000)) { Stop-Process -Id $server.Id -Force }
    }
    Pop-Location
}
