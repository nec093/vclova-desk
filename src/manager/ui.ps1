# Development runner of the manager GUI: compiles the sources in PowerShell and opens the GUI without building
# VClovaDesk.exe (scripts\build.ps1 builds the exe that users run).  Keep this file ASCII-only.
#   ui.ps1               open the GUI (the first-run setup when something is missing)
#   ui.ps1 -Check        only compile (prints "ok")
#   ui.ps1 -Shot <dir>   save a picture of every state to <dir> and quit (clicks nothing)
param([switch]$Check, [string]$Shot = "")
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml, System.Xml
try {
    $src = ""
    foreach ($f in Get-Content -LiteralPath (Join-Path $PSScriptRoot "sources.txt") | Where-Object { $_ -and -not $_.StartsWith("#") }) {
        $src += [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot $f.Trim()), [System.Text.Encoding]::UTF8) + "`n"
    }
    Add-Type -TypeDefinition $src -Language CSharp -ReferencedAssemblies System.Drawing, System.Web.Extensions, System.Numerics, System.Security, `
        System.Management, System.IO.Compression, System.IO.Compression.FileSystem, System.Windows.Forms, `
        PresentationFramework, PresentationCore, WindowsBase, System.Xaml, System.Xml
    if ($Check) { "ok"; exit 0 }
    [void][ClovaEmu.Wpf.AppMain]::Gui((Split-Path -Parent (Split-Path -Parent $PSScriptRoot)), $(if ($Shot) { $Shot } else { [NullString]::Value }))
    exit 0
}
catch {
    if ($Check -or $Shot) { $_ | Out-String; exit 1 }
    [void][System.Windows.MessageBox]::Show(($_ | Out-String), "VClovaDesk")
    exit 1
}
