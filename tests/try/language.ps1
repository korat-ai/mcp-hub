. "$PSScriptRoot\common.ps1"
Install-Language ru-RU -ErrorAction Stop | Out-String
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class Texts {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr LoadLibraryEx(string f, IntPtr h, uint flags);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int LoadString(IntPtr h, uint id, StringBuilder s, int n);
}
'@
$sys = "$env:SystemRoot\System32"; $tables = @{}
foreach ($name in 'en-US', 'ru-RU') { $tables[$name] = [Texts]::LoadLibraryEx("$sys\$name\schtasks.exe.mui", 0, 0x22) ; "$name $($tables[$name])" }
[Console]::OutputEncoding = [Text.Encoding]::UTF8
for ($id = 1; $id -lt 3000; $id++) {
  $pair = foreach ($name in 'en-US', 'ru-RU') { $text = [Text.StringBuilder]::new(1000); [void][Texts]::LoadString($tables[$name], $id, $text, 1000); $text.ToString().Trim() }
  if ($pair[0] -match '^(Folder|HostName|TaskName|Next Run Time|Status|Logon Mode|Last Run Time|Last Result|Running|Ready|Disabled|Enabled|N/A|Interactive only)\b.{0,12}$' -or $pair[0] -match 'cannot find|does not exist') { "$id | $($pair[0]) | $($pair[1])" }
}
exit 0
