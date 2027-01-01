Import-Module (Join-Path $PSScriptRoot 'SonicRoute.psm1')
Start-SonicRoutePlugin -Nodes @('ping') -Receive {
    param($Frame, $Send)
    if ($Frame.type -eq 'action') {
        & $Send @{type='result'; id=$Frame.id; ok=$true; text='powershell'}
    }
}
