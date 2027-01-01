function Start-SonicRoutePlugin {
    [CmdletBinding()]
    param([string[]]$Nodes = @(), [Parameter(Mandatory)][scriptblock]$Receive)
    $ErrorActionPreference = 'Stop'
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $env:SR_PLUGIN_PIPE, [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(4000)
        $outgoing = [IO.StreamWriter]::new($pipe, $utf8, 4096, $true)
        $outgoing.AutoFlush = $true
        $outgoing.NewLine = [string][char]10
        $send = {
            param($Message)
            $outgoing.WriteLine((ConvertTo-Json -InputObject $Message -Compress -Depth 64))
        }.GetNewClosure()
        & $send @{ type='hello'; api=1; token=$env:SR_PLUGIN_TOKEN; verb='split' }
        $handshake = [IO.StreamReader]::new($pipe, $utf8, $false, 4096, $true)
        if (($handshake.ReadLine() | ConvertFrom-Json).type -ne 'split') { throw 'split unavailable' }
        $rx = [IO.Pipes.NamedPipeClientStream]::new('.', $env:SR_PLUGIN_PIPE + '.rx', [IO.Pipes.PipeDirection]::In)
        $rx.Connect(4000)
        $inputStream = [IO.StreamReader]::new($rx, $utf8)
        $config = $inputStream.ReadLine() | ConvertFrom-Json
        if ($config.type -ne 'configure') { throw 'expected configure' }
        & $send @{ type='register'; nodes=@($Nodes); verb='host.describe' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        & $Receive $config $send
        $read = $inputStream.ReadLineAsync()
        while ($true) {
            if ($clock.ElapsedMilliseconds -ge 4000) {
                & $send @{ type='heartbeat' }
                $clock.Restart()
            }
            if (!$read.Wait([int][Math]::Max(1, 4000 - $clock.ElapsedMilliseconds))) { continue }
            if ($null -eq $read.Result) { break }
            $frame = $read.Result | ConvertFrom-Json
            if ($frame.type -eq 'shutdown') { break }
            if ($frame.type -ne 'pong') { & $Receive $frame $send }
            $read = $inputStream.ReadLineAsync()
        }
    }
    finally {
        if ($inputStream) { $inputStream.Dispose() }
        if ($rx) { $rx.Dispose() }
        if ($handshake) { $handshake.Dispose() }
        if ($outgoing) { $outgoing.Dispose() }
        $pipe.Dispose()
    }
}

Export-ModuleMember -Function Start-SonicRoutePlugin
