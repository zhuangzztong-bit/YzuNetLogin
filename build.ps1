$ErrorActionPreference = "Stop"
$dev = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dev "src"
$out = Join-Path $dev "YzuNetLogin.exe"
$mf = Join-Path $src "app.manifest"
$ico = Join-Path $dev "yzu_app_icon.ico"
$csc = Join-Path $env:windir "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" }
& $csc /nologo /codepage:65001 /target:winexe /debug:pdbonly /out:$out /win32manifest:$mf /win32icon:$ico /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll (Join-Path $src "LicCore.cs") (Join-Path $src "Licensing.cs") (Join-Path $src "Core.cs") (Join-Path $src "Ui.cs") (Join-Path $src "AssemblyInfo.cs")
if ($LASTEXITCODE -ne 0) { throw ("csc failed: " + $LASTEXITCODE) }
Write-Output ("built: " + $out)
