# Clova Desk emulator: tools without a window.  The GUI is ManagerUI.cmd / ui.ps1.  Keep this file ASCII-only.
# Compiles core.cs, phone.cs etc. (.NET Framework) on the fly and runs one of them; nothing else is needed.
#   manager.ps1 -Check     only compile (prints "ok"), used to test changes to the .cs files
#   manager.ps1 -PhoneCheck  headless test of the virtual phone (phone.cs): scan, connect to the Clova, list GATT
#   manager.ps1 -PhoneInfo   headless: key exchange with the Clova, then read its information (changes nothing)
#   manager.ps1 -PhoneSetup  headless: the whole initial setup (-Ssid, -Password, -Code, -State)
#   manager.ps1 -Mitm        headless: the MITM proxy on ports 9443 / 9080 (started by the GUI's capture button)
#   manager.ps1 -Server      headless: the dummy auth server on https://127.0.0.1:8443 (until Enter is pressed)
param([switch]$Check, [switch]$PhoneCheck, [switch]$PhoneInfo, [switch]$PhoneSetup, [switch]$PhonePrepare, [switch]$Server, [switch]$Mitm,
      [string]$Ssid = "ClovaEmu", [string]$Password = "", [string]$Code = "emu-auth-code", [string]$State = "emu-state")
$ErrorActionPreference = "Stop"
if (-not ($Check -or $PhoneCheck -or $PhoneInfo -or $PhoneSetup -or $PhonePrepare -or $Server -or $Mitm)) {
    "The GUI is ManagerUI.cmd.  See the top of this file for the options."; exit 1
}
try {
    # core.cs holds the "using" lines; the other files continue its namespace and are appended
    $src = ""
    foreach ($f in "core.cs", "phone.cs", "clovasetup.cs", "server.cs", "mitm.cs") {
        $src += [System.IO.File]::ReadAllText((Join-Path (Join-Path $PSScriptRoot "src\manager") $f), [System.Text.Encoding]::UTF8) + "`n"
    }
    Add-Type -TypeDefinition $src -Language CSharp -ReferencedAssemblies System.Web.Extensions, System.Numerics, System.Security
    if ($Check) { "ok"; exit 0 }
    if ($PhoneCheck) { [ClovaEmu.PhoneCheck]::Run("127.0.0.1", 6402); exit 0 }
    if ($Server) { [ClovaEmu.DummyServer]::RunConsole((Join-Path $PSScriptRoot "work\certs\server.pfx"), "emu", 8443); exit 0 }
    if ($Mitm) { [ClovaEmu.MitmServer]::RunConsole((Join-Path $PSScriptRoot "work\certs\ca.pfx"), "emu", 9443, 9080, (Join-Path $PSScriptRoot "work")); exit 0 }
    if ($PhonePrepare) { [ClovaEmu.PhoneSetupCheck]::Run("127.0.0.1", 6402, $false, "", "", "-", ""); exit 0 }
    if ($PhoneInfo -or $PhoneSetup) { [ClovaEmu.PhoneSetupCheck]::Run("127.0.0.1", 6402, [bool]$PhoneSetup, $Ssid, $Password, $Code, $State); exit 0 }
}
catch {
    $_ | Out-String
    exit 1
}
