# Clova Desk emulator manager (GUI, WPF).  Keep this file ASCII-only.
# Compiles ui.cs / ui_panels.cs / ui_log.cs together with core.cs, phone.cs etc. (QMP, serial, logs, BLE)
# on the fly and runs them; the layout is ui.xaml.  Nothing else is needed.
#   ManagerUI.cmd        start the GUI
#   ui.ps1 -Check        only compile (prints "ok")
#   ui.ps1 -Shot <dir>   save a picture of every state to <dir> and quit (clicks nothing)
param([switch]$Check, [string]$Shot = "")
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml, System.Xml
try {
    # core.cs holds the "using" lines; the other files continue it and are appended
    $src = ""
    foreach ($f in "core.cs", "phone.cs", "clovasetup.cs", "server.cs", "mitm.cs", "ui.cs", "ui_panels.cs", "ui_log.cs") {
        $src += [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot $f), [System.Text.Encoding]::UTF8) + "`n"
    }
    Add-Type -TypeDefinition $src -Language CSharp -ReferencedAssemblies System.Drawing, System.Web.Extensions, System.Numerics, System.Security, System.Management, `
        PresentationFramework, PresentationCore, WindowsBase, System.Xaml, System.Xml
    if ($Check) { "ok"; exit 0 }
    [ClovaEmu.Wpf.UiProgram]::Run((Split-Path -Parent (Split-Path -Parent $PSScriptRoot)), $(if ($Shot) { $Shot } else { [NullString]::Value }))
    exit 0
}
catch {
    if ($Check -or $Shot) { $_ | Out-String; exit 1 }
    [void][System.Windows.MessageBox]::Show(($_ | Out-String), "Clova Desk emulator manager")
    exit 1
}
