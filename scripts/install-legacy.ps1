<#
.SYNOPSIS
Installs the PowerShell or .NET version of the statusline to ~/.local/bin and wires it into Claude's settings.json.
The Rust version doesn't use this: `cargo install --path .` then `cc_cost_statusline --setup`.
#>
param(
  [ValidateSet('pwsh', 'dotnet')]
  [string]$Variant = 'pwsh'
)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot
$bin  = Join-Path $HOME '.local/bin'
New-Item -ItemType Directory -Force $bin | Out-Null

function Install-Pwsh {
  $target = Join-Path $bin 'cc_cost_statusline-pwsh.ps1'
  Copy-Item (Join-Path $root 'dotnet/statusline.ps1') $target -Force
  Write-Host "installed: $target"
  return "pwsh -NoProfile -File `"$($target -replace '\\', '/')`""
}

function Install-Dotnet {
  # NativeAOT publish is RID-specific and can't cross-compile OS: build for the current machine.
  $rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
  $out = Join-Path $root 'target/dotnet'
  dotnet publish (Join-Path $root 'dotnet/statusline.cs') -c Release -f net11.0 -r $rid -o $out | Out-Host
  if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }

  $ext    = if ($IsWindows) { '.exe' } else { '' }
  $target = Join-Path $bin "cc_cost_statusline-dotnet$ext"
  Copy-Item (Join-Path $out "statusline$ext") $target -Force
  Write-Host "installed: $target"
  return "`"$($target -replace '\\', '/')`""
}

<# Sets statusLine.type + .command, adds refreshInterval if absent, keeps every other key. Backs up first. #>
function Set-StatusLine([string]$Command) {
  $configDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $HOME '.claude' }
  $path      = Join-Path $configDir 'settings.json'
  $text      = if (Test-Path -LiteralPath $path) { [string](Get-Content -Raw -LiteralPath $path) } else { '' }
  # -DateKind String (pwsh 7.5+) stops ISO-looking strings from being rewritten as DateTime.
  $parse = @{ AsHashtable = $true }
  if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $parse.DateKind = 'String' }
  $settings = if ($text.Trim()) { $text | ConvertFrom-Json @parse } else { [ordered]@{} }

  if ($settings['statusLine'] -isnot [System.Collections.IDictionary]) { $settings['statusLine'] = [ordered]@{} }
  $settings['statusLine']['type']    = 'command'
  $settings['statusLine']['command'] = $Command
  if (-not $settings['statusLine'].Contains('refreshInterval')) { $settings['statusLine']['refreshInterval'] = 1 }

  if ($text) {
    # Same naming as `cc_cost_statusline --setup`: settings.json.bkp, then .bkp.1, .bkp.2, ...; never overwrites.
    $backup = "$path.bkp"
    for ($n = 1; Test-Path -LiteralPath $backup; $n++) { $backup = "$path.bkp.$n" }
    Set-Content -LiteralPath $backup -Value $text -NoNewline
    "settings: backed up to $backup"
  }
  New-Item -ItemType Directory -Force $configDir | Out-Null
  Set-Content -LiteralPath $path -Value ($settings | ConvertTo-Json -Depth 100)
  "settings: $path statusLine.command = $Command"
}

$command = if ($Variant -eq 'pwsh') { Install-Pwsh } else { Install-Dotnet }
Set-StatusLine $command
