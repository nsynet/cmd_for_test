# 一键发布 dist\cmd_for_test.exe（效果与 Visual Studio 的 win-x64 发布配置一致）
# 用法：在项目根目录执行  powershell -ExecutionPolicy Bypass -File .\publish.ps1
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root 'src\cmd_for_test\cmd_for_test.csproj'
$dist = Join-Path $root 'dist'

# dist\cmd_for_test.exe 正在运行时无法覆盖，先提示关闭，避免写出半成品。
$running = Get-Process cmd_for_test -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and ($_.Path.StartsWith($dist, [StringComparison]::OrdinalIgnoreCase))
}
if ($running) {
    Write-Host '检测到正在运行的 dist\cmd_for_test.exe，请先关闭它再发布：' -ForegroundColor Yellow
    $running | ForEach-Object { Write-Host ("  PID {0}  {1}" -f $_.Id, $_.Path) }
    exit 1
}

& dotnet publish $project -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    -o $dist --nologo /p:UseSharedCompilation=false --disable-build-servers
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exe = Get-Item (Join-Path $dist 'cmd_for_test.exe')
Write-Host ("发布完成：{0}  ({1:N0} 字节，{2:yyyy-MM-dd HH:mm:ss})" -f $exe.FullName, $exe.Length, $exe.LastWriteTime)
