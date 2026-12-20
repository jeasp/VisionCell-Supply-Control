param(
    [string] $Exe = "$PSScriptRoot/bin/Debug/net8.0-windows/Teaching.App.exe",
    [string] $Report = "$PSScriptRoot/obj/layout-report.txt"
)

$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $Exe -PathType Leaf)) {
    throw "Build the WPF executable before checking layout: $Exe"
}

$reportPath = [IO.Path]::GetFullPath($Report)
New-Item -ItemType Directory -Path (Split-Path -Parent $reportPath) -Force | Out-Null
$arguments = @('--check-layout', ('"' + $reportPath + '"'))
$process = Start-Process -FilePath $Exe -ArgumentList $arguments -PassThru -Wait -WindowStyle Hidden
if (!(Test-Path -LiteralPath $reportPath -PathType Leaf)) {
    throw 'The WPF layout check did not produce a report.'
}

$result = Get-Content -LiteralPath $reportPath
$result
if ($process.ExitCode -ne 0 -or @($result | Where-Object { $_ -match '^PASS ' }).Count -ne 4) {
    throw 'The WPF layout check requires four passing viewports.'
}
