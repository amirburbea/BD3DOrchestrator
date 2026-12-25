$ErrorActionPreference = 'Stop'
$remoteHost = '{{REMOTE_HOST}}'
$remotePort = {{REMOTE_PORT}}
$avs2yuvExe = '{{AVS2YUV_EXE}}'
$headerLine = '{{HEADER_JSON}}' + "`n"
$workdir = (Get-Location).Path

function Read-ExactBytes($stream, [long]$count, [string]$outPath) {
    $fs = [IO.File]::Create($outPath)
    $buf = New-Object byte[] (4MB)
    [long]$remaining = $count
    try {
        while ($remaining -gt 0) {
            $toRead = [int][Math]::Min([long]$buf.Length, [long]$remaining)
            $n = $stream.Read($buf, 0, $toRead)
            if ($n -le 0) { throw "Unexpected EOF receiving $outPath ($remaining bytes remaining)" }
            $fs.Write($buf, 0, $n)
            $remaining -= $n
        }
    } finally {
        $fs.Close()
    }
}

$logPath = Join-Path $workdir '{{LOG_FILE}}'
function Log-Msg([string]$msg) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $msg"
    Write-Host $msg
    Add-Content -Path $logPath -Value $line -Encoding UTF8
}

function Poll-RemoteProgress([Nullable[int]]$totalFrames) {
    $stcp = $null
    try {
        $stcp = [Net.Sockets.TcpClient]::new()
        $ar = $stcp.BeginConnect($remoteHost, $remotePort, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne(1500)) { return }
        $stcp.EndConnect($ar)
        $stcp.ReceiveTimeout = 2000
        $stcp.SendTimeout = 2000
        $snet = $stcp.GetStream()
        $reqBytes = [Text.Encoding]::UTF8.GetBytes('{"status":true}' + "`n")
        $snet.Write($reqBytes, 0, $reqBytes.Length)
        $snet.Flush()
        $sr = New-Object IO.StreamReader($snet, [Text.Encoding]::UTF8)
        $line = $sr.ReadLine()
        if (-not $line) { return }
        $st = $line | ConvertFrom-Json
        if ($st.state -eq 'encoding') {
            $frames = if ($null -ne $st.frames) { [int]$st.frames } else { 0 }
            $fps = if ($null -ne $st.fps) { [double]$st.fps } else { 0.0 }
            $kbps = if ($null -ne $st.kbps) { [double]$st.kbps } else { 0.0 }
            $tot = if ($null -ne $st.total_frames -and [int]$st.total_frames -gt 0) { [int]$st.total_frames } elseif ($null -ne $totalFrames -and $totalFrames -gt 0) { $totalFrames } else { $null }
            $mb = if ($null -ne $st.output_bytes) { [math]::Round([double]$st.output_bytes / 1MB, 0) } else { 0 }
            if ($null -ne $tot -and $tot -gt 0 -and $frames -gt 0) {
                $pctFloat = [math]::Min(100.0, [math]::Max(0.0, ($frames * 100.0) / $tot))
                $pct = [int][math]::Round($pctFloat)
                $pctText = '{0:N1}%' -f $pctFloat
                $etaStr = ''
                if ($st.eta) {
                    $etaStr = " | ETA $($st.eta)"
                } elseif ($fps -gt 0.01) {
                    $remS = [math]::Max(0, ($tot - $frames) / $fps)
                    $etaStr = " | ETA $([TimeSpan]::FromSeconds($remS).ToString('hh\:mm\:ss'))"
                }
                Write-Progress -Id 1 -Activity "{{TAG}} $($st.job)" -Status "$frames frames of $tot [$pctText] ($('{0:N2}' -f $fps) fps, $('{0:N0}' -f $kbps) kb/s, ${mb} MB)$etaStr" -PercentComplete $pct
            } elseif ($frames -gt 0) {
                Write-Progress -Id 1 -Activity "{{TAG}} $($st.job)" -Status "$frames frames ($('{0:N2}' -f $fps) fps, $('{0:N0}' -f $kbps) kb/s, ${mb} MB)"
            } else {
                Write-Progress -Id 1 -Activity "{{TAG}} $($st.job)" -Status "Starting encode..."
            }
        } elseif ($st.state -eq 'sending') {
            Write-Progress -Id 1 -Activity "{{TAG}} $($st.job)" -Status "Transferring output back..." -PercentComplete 100
        }
    } catch {
        # Transient Wi-Fi or older server without status endpoint: never interrupt the encode.
    } finally {
        if ($null -ne $stcp) { $stcp.Close() }
    }
}

try {
    Log-Msg "{{TAG}} Connecting to ${remoteHost}:${remotePort}..."
    $tcp = [Net.Sockets.TcpClient]::new($remoteHost, $remotePort)
    $tcp.SendBufferSize = 4MB
    $tcp.ReceiveBufferSize = 4MB
    $tcp.Client.SetSocketOption([Net.Sockets.SocketOptionLevel]::Socket, [Net.Sockets.SocketOptionName]::KeepAlive, $true)
    $net = $tcp.GetStream()

    $headerBytes = [Text.Encoding]::UTF8.GetBytes($headerLine)
    $net.Write($headerBytes, 0, $headerBytes.Length)
    $net.Flush()

    Log-Msg "{{TAG}} Streaming Y4M from avs2yuv64..."
    $psi = [Diagnostics.ProcessStartInfo]::new($avs2yuvExe, "`"$workdir\__ENCODE_3D_MOVIE.avs`" -o -")
    $psi.WorkingDirectory = $workdir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $proc = [Diagnostics.Process]::Start($psi)

    $expectedFrames = {{EXPECTED_FRAMES}}
    $stderrBuf = [Text.StringBuilder]::new()
    $stderrLineTask = $proc.StandardError.ReadLineAsync()
    $copyTask = $proc.StandardOutput.BaseStream.CopyToAsync($net, 4MB)
    while (-not $copyTask.Wait(5000)) {
        while ($null -ne $stderrLineTask -and $stderrLineTask.IsCompleted) {
            $errLine = $stderrLineTask.GetAwaiter().GetResult()
            if ($null -eq $errLine) {
                $stderrLineTask = $null
                break
            }
            [void]$stderrBuf.AppendLine($errLine)
            if ($null -eq $expectedFrames -and $errLine -match '(\d+)\s+frames') {
                $expectedFrames = [int]$Matches[1]
            }
            $stderrLineTask = $proc.StandardError.ReadLineAsync()
        }
        Poll-RemoteProgress $expectedFrames
    }
    $copyTask.GetAwaiter().GetResult()
    $net.Flush()
    Log-Msg "{{TAG}} Y4M CopyTo complete; shutting down send side."
    $tcp.Client.Shutdown([Net.Sockets.SocketShutdown]::Send)
    $proc.WaitForExit()
    while ($null -ne $stderrLineTask) {
        $errLine = $stderrLineTask.GetAwaiter().GetResult()
        if ($null -eq $errLine) { break }
        [void]$stderrBuf.AppendLine($errLine)
        if ($null -eq $expectedFrames -and $errLine -match '(\d+)\s+frames') {
            $expectedFrames = [int]$Matches[1]
        }
        $stderrLineTask = $proc.StandardError.ReadLineAsync()
    }
    $avsStderr = $stderrBuf.ToString().Trim()
    if ($avsStderr) { Log-Msg $avsStderr }
    Log-Msg "{{TAG}} avs2yuv64 exited with code $($proc.ExitCode)."
    if ($proc.ExitCode -ne 0) {
        throw "avs2yuv64 exited with code $($proc.ExitCode); aborting so truncated output is never muxed."
    }

    Log-Msg "{{TAG}} Waiting for remote {{ENC_NAME}} to finish..."
    $respBuf = New-Object IO.MemoryStream
    $oneByte = New-Object byte[] 1
    $readTask = $net.ReadAsync($oneByte, 0, 1)
    while ($true) {
        while (-not $readTask.Wait(5000)) {
            Poll-RemoteProgress $expectedFrames
        }
        $got = $readTask.GetAwaiter().GetResult()
        if ($got -le 0) { throw "Remote host closed connection before sending status" }
        if ($oneByte[0] -eq 10) { break }
        $respBuf.WriteByte($oneByte[0])
        $readTask = $net.ReadAsync($oneByte, 0, 1)
    }
    Write-Progress -Id 1 -Activity "{{TAG}}" -Completed
    $resp = [Text.Encoding]::UTF8.GetString($respBuf.ToArray()) | ConvertFrom-Json
    [long]$outBytes = if ($null -ne $resp.output_bytes) { [long]$resp.output_bytes } else { [long]$resp.hevc_bytes }
    Log-Msg "{{TAG}} Remote exit=$($resp.exit), out=$outBytes bytes, csv=$($resp.csv_bytes) bytes"

    $outPath = Join-Path $workdir '{{OUT_FILE}}'
    $csvPath = Join-Path $workdir 'x265_mv.csv'
    if ($outBytes -gt 0) {
        Read-ExactBytes $net $outBytes $outPath
    }
    if ($resp.csv_bytes -gt 0) {
        Read-ExactBytes $net ([long]$resp.csv_bytes) $csvPath
    }

    if ([int]$resp.exit -ne 0) {
        throw "Remote {{ENC_NAME}} exited with code $($resp.exit)"
    }
    if ($null -ne $expectedFrames) {
        if ($null -ne $resp.encoded_frames) {
            $encodedFrames = [int]$resp.encoded_frames
            if ($encodedFrames -ne $expectedFrames) {
                throw "Frame count mismatch: avs2yuv reported $expectedFrames, {{ENC_NAME}} encoded $encodedFrames."
            }
            Log-Msg "{{TAG}} Verified exact frame count: $encodedFrames frames."
        } elseif (Test-Path $csvPath) {
            $rows = Import-Csv $csvPath
            if ($rows -and $rows.Count -gt 0) {
                $row = $rows[0]
                $iCount = 0; $pCount = 0; $bCount = 0
                [int]::TryParse("$($row.'I count')".Trim(), [ref]$iCount) | Out-Null
                [int]::TryParse("$($row.'P count')".Trim(), [ref]$pCount) | Out-Null
                [int]::TryParse("$($row.'B count')".Trim(), [ref]$bCount) | Out-Null
                $encodedFrames = $iCount + $pCount + $bCount
                if ($encodedFrames -ne $expectedFrames) {
                    throw "Frame count mismatch: avs2yuv reported $expectedFrames, {{ENC_NAME}} CSV encoded $encodedFrames."
                }
                Log-Msg "{{TAG}} Verified exact frame count: $encodedFrames frames."
            }
        }
    }

    $net.Close()
    $tcp.Close()

    if ($resp.ack_token) {
        $ackTcp = [Net.Sockets.TcpClient]::new($remoteHost, $remotePort)
        $ackNet = $ackTcp.GetStream()
        $ackLine = (@{ ack = "$($resp.ack_token)" } | ConvertTo-Json -Compress) + "`n"
        $ackBytes = [Text.Encoding]::UTF8.GetBytes($ackLine)
        $ackNet.Write($ackBytes, 0, $ackBytes.Length)
        $ackNet.Flush()
        $ackNet.Close()
        $ackTcp.Close()
        Log-Msg "{{TAG}} Sent OK ACK token."
    }
    exit 0
} catch {
    Log-Msg "{{TAG}} ERROR: $_"
    throw
}
