# Clova Desk emulator: tools without a window (ASCII-only file).  The GUI is VClovaDesk.exe.
# Each option runs VClovaDesk.exe with the matching command (src\manager\app.cs):
#   manager.ps1 -PhoneCheck  headless test of the virtual phone (phone.cs): scan, connect to the Clova, list GATT
#   manager.ps1 -PhoneInfo   headless: key exchange with the Clova, then read its information (changes nothing)
#   manager.ps1 -PhoneSetup  headless: the whole initial setup (-Ssid, -Password, -Code, -State)
#   manager.ps1 -Mitm        headless: the MITM proxy on ports 9443 / 9080 (the GUI's capture button starts it too)
#   manager.ps1 -Server      headless: the dummy auth server on https://127.0.0.1:8443
#   manager.ps1 -Certs       certificates for both (setup makes them as well)
param([switch]$PhoneCheck, [switch]$PhoneInfo, [switch]$PhoneSetup, [switch]$PhonePrepare, [switch]$Server, [switch]$Mitm, [switch]$Certs,
      [string]$Ssid = "ClovaEmu", [string]$Password = "", [string]$Code = "emu-auth-code", [string]$State = "emu-state")
$ErrorActionPreference = "Stop"
$a = @()
if ($PhoneCheck) { $a = @("--phone-check") }
elseif ($PhonePrepare) { $a = @("--phone-prepare") }
elseif ($PhoneInfo -or $PhoneSetup) {
    $a = @($(if ($PhoneSetup) { "--phone-setup" } else { "--phone-info" }), "--ssid", $Ssid, "--code", $Code, "--state", $State)
    if ($Password) { $a += @("--password", $Password) }
}
elseif ($Server) { $a = @("--server") }
elseif ($Mitm) { $a = @("--mitm") }
elseif ($Certs) { $a = @("--certs") }
else { "The GUI is VClovaDesk.exe.  See the top of this file for the options."; exit 1 }
& (Join-Path $PSScriptRoot "vclovadesk.ps1") @a
exit $LASTEXITCODE
