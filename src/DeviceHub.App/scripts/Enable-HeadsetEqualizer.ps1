# Attaches Equalizer APO to the selected playback or capture endpoint, or to every render device.
# FxProperties is owned by TrustedInstaller, so this takes ownership first.
# Corsair Audio Output Effects are not chained; that virtualizer is the hall sound.
param(
    [string]$EndpointId = ""
)

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Run Enable-HeadsetEqualizer.ps1 from an administrator PowerShell."
    exit 1
}

$preMix = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}"
$postMix = "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}"
$fx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}"
$audio = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio"
$render = Join-Path $audio "Render"
$capture = Join-Path $audio "Capture"

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class TokenGrant {
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool LookupPrivilegeValue(string system, string name, out long luid);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disable, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr needed);
    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attributes; }
    public static void Enable(string name) {
        IntPtr token;
        if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x28, out token))
            throw new System.ComponentModel.Win32Exception();
        long luid;
        if (!LookupPrivilegeValue(null, name, out luid))
            throw new System.ComponentModel.Win32Exception();
        var state = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = 2 };
        if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception();
    }
}
"@
[TokenGrant]::Enable("SeTakeOwnershipPrivilege")
[TokenGrant]::Enable("SeRestorePrivilege")

function Unlock-FxKey([string]$fxPath) {
    $acl = Get-Acl $fxPath
    $admin = New-Object System.Security.Principal.NTAccount("BUILTIN\Administrators")
    $acl.SetOwner($admin)
    Set-Acl -Path $fxPath -AclObject $acl
    $acl = Get-Acl $fxPath
    $rule = New-Object System.Security.AccessControl.RegistryAccessRule(
        $admin,
        [System.Security.AccessControl.RegistryRights]::FullControl,
        [System.Security.AccessControl.InheritanceFlags]::None,
        [System.Security.AccessControl.PropagationFlags]::None,
        [System.Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -Path $fxPath -AclObject $acl
}

function Test-CorsairEndpoint([string]$propertiesPath) {
    if (-not (Test-Path $propertiesPath)) {
        return $false
    }
    $item = Get-Item $propertiesPath
    foreach ($name in $item.GetValueNames()) {
        $value = $item.GetValue($name)
        $text = if ($value -is [byte[]]) { [Text.Encoding]::Unicode.GetString($value) } else { [string]$value }
        if ($text -match "VOID|HS80|HS70|HS60|HS55|HS50|Virtuoso|CORSAIR|VID_1B1C") {
            return $true
        }
    }
    return $false
}

function Resolve-Flow([string]$guid) {
    if (Test-Path (Join-Path $capture $guid)) {
        return "Capture"
    }
    return "Render"
}

function Set-Apo([string]$guid) {
    $flow = Resolve-Flow $guid
    $device = Join-Path (Join-Path $audio $flow) $guid
    $fxPath = Join-Path $device "FxProperties"
    if (-not (Test-Path $device)) {
        return "missing $guid"
    }
    if (-not (Test-Path $fxPath)) {
        New-Item -Path $fxPath -Force | Out-Null
    }
    Unlock-FxKey $fxPath
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey(
        "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\$flow\$guid\FxProperties",
        [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
        [System.Security.AccessControl.RegistryRights]::SetValue -bor [System.Security.AccessControl.RegistryRights]::QueryValues)
    if ($null -eq $key) {
        return "locked $guid"
    }
    $key.SetValue("$fx,1", $preMix, [Microsoft.Win32.RegistryValueKind]::String)
    $key.SetValue("$fx,5", $preMix, [Microsoft.Win32.RegistryValueKind]::String)
    $key.SetValue("$fx,2", $postMix, [Microsoft.Win32.RegistryValueKind]::String)
    $key.SetValue("$fx,7", $postMix, [Microsoft.Win32.RegistryValueKind]::String)
    $written = [string]$key.GetValue("$fx,1")
    $key.Close()
    $child = "HKLM:\SOFTWARE\EqualizerAPO\Child APOs\$guid"
    if (Test-Path $child) {
        Remove-Item -Path $child -Recurse -Force
    }
    if ($written -ne $preMix) {
        return "failed $guid now=$written"
    }
    return "attached $guid"
}

$guids = New-Object System.Collections.Generic.List[string]
if ($EndpointId -match "\{([0-9a-fA-F-]{36})\}$") {
    $guids.Add("{" + $Matches[1] + "}")
}

if ($guids.Count -eq 0) {
    Get-ChildItem $render | ForEach-Object {
        $name = $_.PSChildName
        if ($name -match "^\{[0-9a-fA-F-]{36}\}$" -and -not $guids.Contains($name)) {
            $guids.Add($name)
        }
    }
}

if ($guids.Count -eq 0) {
    Write-Error "No playback endpoint was found."
    exit 1
}

$log = @()
foreach ($guid in $guids) {
    $log += Set-Apo $guid
}

Restart-Service -Name Audiosrv -Force
Start-Sleep -Seconds 2
foreach ($guid in $guids) {
    $log += Set-Apo $guid
}

$log | Set-Content -LiteralPath "$env:TEMP\devicehub-apo-attach.out" -Encoding UTF8
$log | ForEach-Object { Write-Output $_ }
if ($log -notmatch "attached ") {
    exit 1
}
exit 0
