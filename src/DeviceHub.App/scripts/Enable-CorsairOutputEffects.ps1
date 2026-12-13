# Attaches Corsair Audio Output Effects to each CORSAIR VOID playback endpoint.
# Run once from an elevated PowerShell. Later 5.1 and stereo changes do not need elevation.
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Run Enable-CorsairOutputEffects.ps1 from an administrator PowerShell."
    exit 1
}

$localEffect = "{a68deea6-139a-42eb-b487-f766e45f28bb}"
$globalEffect = "{4f4a5efd-6d2d-4745-b3d5-5de0a5377ef7}"
$fx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}"
$render = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render"
$found = 0

function Test-VoidEndpoint([string]$propertiesPath) {
    $item = Get-Item $propertiesPath
    foreach ($name in $item.GetValueNames()) {
        $value = $item.GetValue($name)
        $text = if ($value -is [byte[]]) { [Text.Encoding]::Unicode.GetString($value) } else { [string]$value }
        if ($text -match "VOID|VID_1B1C&PID_0A51") {
            return $true
        }
    }
    return $false
}

Get-ChildItem $render | ForEach-Object {
    $properties = Join-Path $_.PSPath "Properties"
    if (-not (Test-Path $properties) -or -not (Test-VoidEndpoint $properties)) {
        return
    }

    $found++
    $fxPath = Join-Path $_.PSPath "FxProperties"
    if (-not (Test-Path $fxPath)) {
        New-Item -Path $fxPath | Out-Null
    }

    Set-ItemProperty -Path $fxPath -Name "$fx,1" -Type String -Value $localEffect
    Set-ItemProperty -Path $fxPath -Name "$fx,5" -Type String -Value $localEffect
    Set-ItemProperty -Path $fxPath -Name "$fx,2" -Type String -Value $globalEffect
    Set-ItemProperty -Path $fxPath -Name "$fx,7" -Type String -Value $globalEffect
    Set-ItemProperty -Path $fxPath -Name "$fx,4" -Type String -Value "Corsair Audio Output Effects"
    $association = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},0"
    if ($null -eq (Get-Item $fxPath).GetValue($association)) {
        Set-ItemProperty -Path $fxPath -Name $association -Type String -Value "{DFF21CE6-F70F-11D0-B917-00A0C9223196}"
    }
    Write-Output "Configured $($_.PSChildName)"
}

if ($found -eq 0) {
    Write-Error "No CORSAIR VOID playback endpoint was found."
    exit 1
}

exit 0
