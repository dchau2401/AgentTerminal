# agent-usage.ps1 - OPTIONAL helper for the Work Dashboard pipeline.
# Reports agent usage remaining using ONLY local, verifiable sources:
#   claude: Claude Code's own headless report (`claude.exe -p "/usage"`),
#           parsed for the session + weekly windows. No model call is made
#           (the /usage command is a local status report, 0 tokens).
#   codex:  the freshest rate_limits snapshot embedded in Codex session
#           rollout files under ~/.codex/sessions (written by Codex itself
#           from the service response). The active window is the 5h
#           primary while its reset is still ahead, else the weekly
#           secondary; a snapshot whose windows have both rolled is stale
#           and reported as null.
# Anything that cannot be verified is emitted as null (dashboard shows
# "usage unknown"). Output: one JSON object on stdout.
$ErrorActionPreference = 'SilentlyContinue'
$result = @{ claude = $null; codex = $null }

# ---- Claude Code ----
try {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = "$env:USERPROFILE\.local\bin\claude.exe"
    $psi.Arguments = '-p "/usage" --output-format json'
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $out = $proc.StandardOutput.ReadToEnd()
    if (-not $proc.WaitForExit(90000)) { $proc.Kill() }
    $txt = ($out | ConvertFrom-Json).result
    if ($txt -match 'Current session:\s*(\d+)% used.*?resets\s+([^(]+)\(') {
        $entry = @{ used_pct = [int]$Matches[1]; resets = $Matches[2].Trim() }
        if ($txt -match 'Current week \(all models\):\s*(\d+)% used.*?resets\s+([^(]+)\(') {
            $entry.week_used_pct = [int]$Matches[1]
            $entry.week_resets = $Matches[2].Trim()
        }
        $result.claude = $entry
    }
} catch {}

# ---- Codex ----
try {
    $epoch0 = [datetime]'1970-01-01T00:00:00Z'
    $nowEpoch = [long]((Get-Date).ToUniversalTime() - $epoch0).TotalSeconds
    $files = Get-ChildItem "$env:USERPROFILE\.codex\sessions" -Recurse -Filter 'rollout-*.jsonl' |
             Where-Object { $_.LastWriteTime -gt (Get-Date).AddDays(-3) } |
             Sort-Object LastWriteTime -Descending | Select-Object -First 8
    $best = $null; $bestTs = $null; $bestIso = $null
    foreach ($f in $files) {
        $hits = Select-String -Path $f.FullName -Pattern 'rate_limits' -SimpleMatch
        if (-not $hits) { continue }
        try { $j = ($hits | Select-Object -Last 1).Line | ConvertFrom-Json } catch { continue }
        if (-not $j.payload.rate_limits) { continue }
        $ts = [datetime]$j.timestamp
        if ($null -eq $bestTs -or $ts -gt $bestTs) {
            $bestTs = $ts; $best = $j.payload.rate_limits; $bestIso = $j.timestamp
        }
    }
    if ($best) {
        $p = $best.primary; $s = $best.secondary
        if ($p -and [long]$p.resets_at -gt $nowEpoch) {
            $result.codex = @{ used_pct = [double]$p.used_percent; window = 'session';
                               resets_at = [long]$p.resets_at; snapshot_ts = $bestIso }
        } elseif ($s -and [long]$s.resets_at -gt $nowEpoch) {
            $result.codex = @{ used_pct = [double]$s.used_percent; window = 'week';
                               resets_at = [long]$s.resets_at; snapshot_ts = $bestIso }
        }
    }
} catch {}

$result | ConvertTo-Json -Compress -Depth 5
