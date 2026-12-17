<#
.SYNOPSIS
    Launch standalone Glider for Windows (.NET 10 C# / WPF app + local Glider Python brain).
#>
$ErrorActionPreference = "Stop"
$AppRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

# Load .env variables from this standalone folder only (never echo secrets)
$envPath = Join-Path $AppRoot ".env"
if (Test-Path $envPath) {
    Get-Content $envPath | ForEach-Object {
        $line = $_.Trim()
        if ($line -and -not $line.StartsWith("#")) {
            $parts = $line -split "=", 2
            if ($parts.Length -eq 2) {
                $name = $parts[0].Trim()
                $val = $parts[1].Trim()
                if ($val -and -not [Environment]::GetEnvironmentVariable($name, "Process")) {
                    [Environment]::SetEnvironmentVariable($name, $val, "Process")
                }
            }
        }
    }
}

$env:DOTNET_CLI_HOME = Join-Path $AppRoot ".scratch\.dotnet"
$env:APPDATA = Join-Path $AppRoot ".scratch\.appdata"
$env:LOCALAPPDATA = Join-Path $AppRoot ".scratch\.localappdata"
$env:NUGET_PACKAGES = Join-Path $AppRoot ".scratch\nuget"

$Exe = Join-Path $AppRoot "src\Glider.App\bin\Debug\net10.0-windows10.0.19041.0\Glider.exe"
if (-not (Test-Path $Exe)) {
    & dotnet build (Join-Path $AppRoot "Glider.sln") --no-restore -p:UseSharedCompilation=false -m:1
}

Start-Process -FilePath $Exe -WorkingDirectory $AppRoot
