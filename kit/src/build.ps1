$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$kit = Split-Path $src -Parent
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('FocusBlur-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
  & $csc /nologo /target:winexe /unsafe /optimize+ "/out:$tmp\FocusBlur.scr" /r:System.Windows.Forms.dll /r:System.Drawing.dll "$src\FocusBlur.cs"
  if ($LASTEXITCODE -ne 0) { throw 'Screensaver build failed' }
  & $csc /nologo /target:winexe /optimize+ "/out:$kit\FocusBlurSetup.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/resource:$tmp\FocusBlur.scr,FocusBlur.scr" "$src\FocusBlurSetup.cs"
  if ($LASTEXITCODE -ne 0) { throw 'Setup build failed' }
} finally {
  Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
