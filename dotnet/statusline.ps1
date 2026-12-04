[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ClaudeDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $HOME '.claude' }

# $script:sw = [Diagnostics.StopWatch]::StartNew()

$script:None = "`e[0m";
$script:Black = "`e[0;30m";
$script:LBlack = "`e[1;30m";
$script:DBlack = "`e[2;30m";
$script:Red = "`e[0;31m";
$script:LRed = "`e[1;31m";
$script:DRed = "`e[2;31m";
$script:Green = "`e[0;32m";
$script:LGreen = "`e[1;32m";
$script:DGreen = "`e[2;32m";
$script:Yellow = "`e[0;33m";
$script:LYellow = "`e[1;33m";
$script:DYellow = "`e[2;33m";
$script:Blue = "`e[0;34m";
$script:LBlue = "`e[1;34m";
$script:DBlue = "`e[2;34m";
$script:Purple = "`e[0;35m";
$script:LPurple = "`e[1;35m";
$script:DPurple = "`e[2;35m";
$script:Cyan = "`e[0;36m";
$script:LCyan = "`e[1;36m";
$script:DCyan = "`e[2;36m";
$script:White = "`e[0;37m";
$script:LWhite = "`e[1;37m";
$script:DWhite = "`e[2;37m";
$script:BYellow = "`e[93m";
$script:Olive = "`e[38;2;128;128;0m";
$script:Orange = "`e[38;5;172m";
$script:Italic = "`e[3m";
$script:NoItalic = "`e[23m";


function Call-OtherStatusLineScript {
  param(
    [string]$ScriptPath,
    [string]$Input
  )
  $originalIn = [Console]::In
  $originalOut = [Console]::Out
  $reader = [System.IO.StringReader]::new($Input)
  $writer = [System.IO.StringWriter]::new()
  try {
    [Console]::SetIn($reader)
    [Console]::SetOut($writer)
    # Execute child script while suppressing standard PS pipeline output
    # so ONLY the intercepted [Console]::Write content is returned
    & $ScriptPath | Out-Null
  }
  finally {
    # Restore standard console streams
    [Console]::SetOut($originalOut)
    [Console]::SetIn($originalIn)
    # Capture output before disposing writer
    $capturedText = $writer.ToString()
    $writer.Dispose()
    $reader.Dispose()
  }
  return $capturedText
}


function getCavemanStatus() {
  param([string]$InputRaw)
  $cavemanPath = "$ClaudeDir\plugins\cache\*\caveman\*\src\hooks\caveman-statusline.ps1"
  $CavemanScript = Get-ChildItem -Path $cavemanPath -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
  if ($CavemanScript -and (Test-Path -LiteralPath $CavemanScript)) {
    $Raw = Call-OtherStatusLineScript -ScriptPath $CavemanScript -Input $InputRaw
    # plugin cache file hardcodes orange (`e[38;5;172m); swap for our $Orange var so it stays in sync if the palette above ever changes.
    return $Raw -replace [regex]::Escape("`e[38;5;172m"), $Orange -replace [regex]::Escape("`e[0m"), $None
  }
}

# Add any other statusline scripts
function getOthersStatus() {
  param([string]$InputRaw)
  $OthersScriptPath = Join-Path $ClaudeDir 'statusline-others.ps1'
  if (Test-Path -LiteralPath $OthersScriptPath) {
    return Call-OtherStatusLineScript -ScriptPath $OthersScriptPath -Input $InputRaw
  }
}

function mergeHashtable() {
  param(
    [Parameter(Mandatory = $true)][hashtable]$To,
    [Parameter(Mandatory = $true)]$From
  )
  if ($From) {
    $From.psobject.Properties | Where-Object {
      [string]::IsNullOrWhitespace($To[$_.Name])
    } | ForEach-Object {
      $To[$_.Name] = $_.Value
    }
  }
}


# Reads the tail of the session transcript for two independent facts:
# - LastCall: timestamp of the most recent usage-bearing turn (any turn).
# - Ttl: which ephemeral bucket is in force (1h vs 5m). TTL is a session-wide
#   property set by the API key/org, so it's safe to look further back for the
#   nearest turn that actually wrote a cache entry - a pure cache-hit turn
#   reports both ephemeral buckets as 0 and must not be read as "5m".
function getLastUsageInfo([string]$TranscriptPath) {
  if (-not $TranscriptPath -or -not (Test-Path -LiteralPath $TranscriptPath)) { return $null }

  $RET = @{}
  try {
    $Lines = Get-Content -LiteralPath $TranscriptPath -Tail 20 -ErrorAction Stop
    # $Lines = Get-Content -LiteralPath $TranscriptPath -ErrorAction Stop

    for ($i = $Lines.Count - 1; $i -ge 0; $i--) {
      $Entry = $Lines[$i] | ConvertFrom-Json -ErrorAction SilentlyContinue
      if (!$Entry) {
        continue;
      }
      mergeHashtable -From $Entry -To $Ret
      if ($Entry.message.usage) {
        mergeHashtable -From $Entry.message.usage -To $Ret
        mergeHashtable -From $Entry.message.usage.cache_creation -To $Ret
      }
      if (!$RET.LastCall -and $RET.timestamp) {
        $ParsedTs = [DateTime]$RET.timestamp
        if ($ParsedTs.Kind -ne [DateTimeKind]::Utc) { $ParsedTs = $ParsedTs.ToUniversalTime() }
        $RET.LastCall = [DateTimeOffset]::new($ParsedTs).ToUnixTimeSeconds()
      }
      if (!$RET.TTL) {
        if ($RET.ephemeral_1h_input_tokens -gt 0) {
          $RET.TTL = 1 * 60 * 60;
        } elseif ($RET.ephemeral_5m_input_tokens -gt 0) {
          $RET.TTL = 5 * 60;
        }
      }
      if ($RET.LastCall -and $RET.TTL) {
        return $RET
      }
    }
  } catch {}
  return $RET
}

function getContextString($Data) {
  $RET = @{
    MainLine = $null;
    WARN     = $null;
  }
  if (!$Data) { return $RET }

  $sections = [Collections.Generic.List[string]]::new()
  if ($Data.cost -and $Data.cost.total_cost_usd) {
    $FormattedCost = "${LGreen}`$$([string]::Format('{0:N2}', $Data.cost.total_cost_usd))"
    $sections.Add($FormattedCost) | Out-Null
  }

  if ($Data.context_window) {
    $CW = $Data.context_window
    # Totals/percentage come straight from the harness - no need to re-derive them.
    [uint64]$Total = [uint64]$CW.total_input_tokens + [uint64]$CW.total_output_tokens
    $PercentUsed = $CW.used_percentage
    $TotalColor = if ($Data.exceeds_200k_tokens) { $Yellow } else { $Green }
    if ($PercentUsed -ge 50) { $TotalColor = $Orange }
    if ($PercentUsed -ge 80) { $TotalColor = $LRed }
    $Percent = if ($PercentUsed) { " ${Yellow}${Italic}${PercentUsed}${DYellow}%" }
    $TotalTokens = [string]::Format('{0:N0}', $Total).Replace(',', '_')

    $TotalTokens = "${Cyan}Tokens${None}:${TotalColor}$TotalTokens${None}$Percent"
    $sections.Add($TotalTokens) | Out-Null

    if ($CW.current_usage) {
      $Usage = $CW.current_usage
      $tokenTypes = [ordered]@{};
      $tokenTypes['read'] = $Usage.cache_read_input_tokens
      $tokenTypes['write'] = $Usage.cache_creation_input_tokens
      # $tokenTypes['in'] = $Usage.input_tokens
      # $tokenTypes['out'] = $Usage.output_tokens
      # Uncached tokens:
      $tokenTypes['new'] = $Usage.input_tokens + $Usage.output_tokens
      $tokenTypes = $tokenTypes.GetEnumerator() | Where-Object { $_.Value } | ForEach-Object {
        $s = "$($_.Key)${LBlue}:${Olive}$([string]::Format('{0:N0}', $_.Value))";
        $str = $s -replace ',', '_';
        "${Blue}${Italic}${str}$LBlack"
      }
      $tokenTypes = $tokenTypes -join "; "
      $sections.Add($tokenTypes) | Out-Null
    }
  }
  $ModelParts = @(
    $Data.model.id,
    $Data.effort.level,
    $(if ($Data.thinking.enabled) { 'thinking' }),
    $(if ($Data.fast_mode) { 'fast' })
  ) | Where-Object { $_ } | ForEach-Object { "${Purple}$_" }

  $Model = [string]::Join("${DWhite}:", $ModelParts)
  $sections.Add($Model) | Out-Null

  if ($Data.transcript_path) {
    $TranscriptPath = $Data.transcript_path
    $LastUsageInfo = getLastUsageInfo $TranscriptPath
    if ($LastUsageInfo.LastCall -and $LastUsageInfo.TTL) {
      $Now = [DateTimeOffset]::Now.ToUnixTimeSeconds()
      $Elapsed = $Now - $LastUsageInfo.LastCall
      $Remaining = $LastUsageInfo.TTL - $Elapsed
      if ($Remaining -le 0) {
        $RET.WARN = "${LRED}WARNING ${Orange}EXPIRED:$LWhite$Italic Next Prompt will reparse all tokens at full price!"

        $Mins = [math]::Floor($Elapsed / 60)
        $Secs = $Elapsed % 60
        $expiration = "${LWhite}!!EXPIRED${Orange}: ${None}${LRED}${Mins}${Cyan}m${LRED}${Secs}${Cyan}s${LBlack}${LWhite}!!"
      } else {
        $Mins = [math]::Floor($Remaining / 60)
        $Secs = $Remaining % 60
        $PctElapsed = $Elapsed / $LastUsageInfo.TTL
        $MinColor = if ($PctElapsed -ge 0.85) { $LRed } elseif ($PctElapsed -ge 0.7) { $Yellow } else { $Yellow }
        $expiration = "${Green}Expires${LBlue}: ${None}${MinColor}${Mins}${Cyan}m${MinColor}$('{0:D2}' -f $Secs)${Cyan}s${LBlack}"
      }
      $sections.Add($expiration) | Out-Null
    }
  }
  $formatted = ($sections | Where-Object { $_ } | ForEach-Object { "${None}$_${None}" }) -join "$LPurple|"
  $RET.MainLine = "${LPurple}[${formatted}${LPurple}]${None}"
  return $RET
}


try {
  $InputRaw = [Console]::In.ReadToEnd()
  if ([string]::IsNullOrWhiteSpace($InputRaw)) { return }

  $Data = $InputRaw | ConvertFrom-Json
  $status = getContextString $Data
  $caveman = getCavemanStatus $InputRaw
  $other = getOthersStatus  $InputRaw
  $mainline = (@(
    # "Elapsed: $($sw.Elapsed.Milliseconds)",
    $status.MainLine,
    $caveman,
    $other
  ) | Where-Object { $_ }) -join " $None| "
  if ($mainline) {
    [Console]::WriteLine($mainline)
  }
  if ($status.WARN) {
    [Console]::WriteLine($status.WARN)
  }

} catch {
  [Console]::WriteLine("$_")
}
