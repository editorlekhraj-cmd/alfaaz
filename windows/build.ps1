# Builds "Alfaaz.exe" with the C# compiler that ships with Windows, then runs the self-test.
param([string]$exe = (Join-Path (Split-Path $PSScriptRoot) 'Alfaaz.exe'))
$ErrorActionPreference = 'Stop'
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$net\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 "/out:$exe" "/lib:$net\WPF" "/win32icon:$PSScriptRoot\app.ico" `
    /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Speech.dll `
    "/resource:$PSScriptRoot\Window.xaml,Window.xaml" "$PSScriptRoot\TextCopy.cs"
if ($LASTEXITCODE) { throw 'Compile failed' }
$log = "$env:TEMP\alfaaz-test.log"
$test = Start-Process $exe -ArgumentList '--selftest' -Wait -PassThru -RedirectStandardError $log
if ($test.ExitCode) { Get-Content $log; throw 'Self-test failed' }
"OK: $exe"
