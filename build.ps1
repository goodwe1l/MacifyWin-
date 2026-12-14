$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $root 'src'
$outExe = Join-Path $root 'TitleScroll.exe'
$iconFile = Join-Path $srcDir 'TitleScroll.ico'
$manifestFile = Join-Path $srcDir 'app.manifest'

$csc = Get-ChildItem 'C:\Windows\Microsoft.NET\Framework64\v4.*\csc.exe' -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $csc) {
    throw '未找到 .NET Framework 4.x csc.exe 编译器。'
}

$sources = @(
    (Join-Path $srcDir 'NativeMethods.cs'),
    (Join-Path $srcDir 'IconFactory.cs'),
    (Join-Path $srcDir 'TitleBarEngine.cs'),
    (Join-Path $srcDir 'Program.cs')
)

$commonArgs = @(
    '/nologo',
    '/target:winexe',
    '/optimize+',
    '/platform:anycpu',
    '/warn:4',
    '/utf8output',
    '/reference:System.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll',
    ("/win32manifest:" + $manifestFile)
)

Write-Host '[1/3] 预编译以生成多分辨率应用图标...'
& $csc @commonArgs ("/out:" + $outExe) @sources
if ($LASTEXITCODE -ne 0) {
    throw "预编译失败，退出码: $LASTEXITCODE"
}

Write-Host '[2/3] 生成 TitleScroll.ico...'
$proc = Start-Process -FilePath $outExe -ArgumentList @('--gen-icon', $iconFile) -Wait -PassThru
if ($proc.ExitCode -ne 0 -or -not (Test-Path $iconFile)) {
    throw '生成图标失败。'
}

Write-Host '[3/3] 嵌入图标与清单，编译最终 TitleScroll.exe...'
& $csc @commonArgs ("/win32icon:" + $iconFile) ("/out:" + $outExe) @sources
if ($LASTEXITCODE -ne 0) {
    throw "最终编译失败，退出码: $LASTEXITCODE"
}

$item = Get-Item $outExe
Write-Host ("编译成功: {0} ({1:N1} KB)" -f $item.FullName, ($item.Length / 1KB))
