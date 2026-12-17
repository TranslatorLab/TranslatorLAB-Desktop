param(
    [string]$RootDirectory = (Get-Location).Path,
    [string]$ReportDirectory,
    [string]$ProjectsInventory,
    [switch]$RenderCheck
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
if (-not (Test-Path -LiteralPath $RootDirectory -PathType Container)) { throw '指定的游戏总目录不存在。' }
$packageRoot = Split-Path -Parent $PSScriptRoot
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $packageRoot ('diagnostics\game-tests\' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
$null = New-Item -ItemType Directory -Path $ReportDirectory -Force
$checker = Join-Path $PSScriptRoot 'game-checker\TranslatorLab.Diagnostics.exe'
& $checker --root $RootDirectory --output (Join-Path $ReportDirectory '启动与语言检查.json')
if ($LASTEXITCODE -ne 0) { throw '启动诊断工具未正常完成。' }
$python = Join-Path $packageRoot 'resources\dlss5\runtime\bin\python-3.13.15-embed-amd64\python.exe'
if (Test-Path -LiteralPath $python -PathType Leaf) {
    $routeArguments = @('-B', (Join-Path $PSScriptRoot 'game-checker\real_game_route_simulation.py'), '--root', $RootDirectory, '--count', '10', '--seed', '20260916', '--bridge', (Join-Path $packageRoot 'resources\bridge\bridge.rpy'), '--output', (Join-Path $ReportDirectory '剧情预读模拟.json'))
    if ($ProjectsInventory) { $routeArguments += @('--projects', $ProjectsInventory) }
    & $python @routeArguments
    if ($LASTEXITCODE -ne 0) { throw '剧情预读模拟未正常完成。' }
} else { Write-Warning '此包未包含离线 Python 运行库；启动诊断已完成，预读模拟未运行。' }
$launch = Get-Content -LiteralPath (Join-Path $ReportDirectory '启动与语言检查.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$rows = @('# 游戏兼容性检查报告', '', ('检查目录：' + $RootDirectory), '',
    '启动部分只检查程序选择、运行库、语言与启动参数，不实际创建游戏进程；不调用翻译服务、不执行游戏脚本、不修改存档。历史错误文件仅记录位置和时间，不当作本轮启动失败。', '',
    '## 启动前检查', '', '| 游戏程序 | 结果 | 说明 |', '| --- | --- | --- |')
foreach ($item in $launch.results) {
    $detail = if ($item.reason) { $item.reason } else { '启动准备通过；实际启动未测试' }
    $rows += '| ' + $item.executable.Replace('|','/') + ' | ' + $item.status + ' | ' + $detail.Replace('|','/') + ' |'
}
$routePath = Join-Path $ReportDirectory '剧情预读模拟.json'
if (Test-Path -LiteralPath $routePath) {
    $route = Get-Content -LiteralPath $routePath -Raw -Encoding UTF8 | ConvertFrom-Json
    $rows += @('', '## RenPy 剧情预读模拟', '',
        '每款随机抽取最多 10 个位置，固定种子便于修复后复查。候选只是可能经过的文本；不执行条件、Python 或玩家选择，不能保证实际分支命中，也不代表 API 已译完。其他引擎不适用此模拟。', '',
        '| 游戏 | 样本 | 有后续 | 含候选的样本 | 异常 |', '| --- | --- | --- | --- | --- |')
    foreach ($game in $route.games) {
        if ($game.status -eq 'simulated') {
            $candidateCount = @($game.samples | Where-Object { $_.candidateCount -gt 0 }).Count
            $rows += '| ' + $game.game.Replace('|','/') + ' | ' + @($game.samples).Count + ' | ' + $game.positiveSamples + ' | ' + $candidateCount + ' | ' + $game.errors + ' |'
        } else {
            $note = switch ($game.status) { 'other-engine' { '其他引擎，仅做启动前检查' } 'unavailable' { '注册路径不存在' } default { '读取异常：' + $game.error } }
            $rows += '| ' + $game.game.Replace('|','/') + ' | — | — | — | ' + $note.Replace('|','/') + ' |'
        }
    }
}
if ($RenderCheck -and (Test-Path -LiteralPath $python -PathType Leaf)) {
    Write-Host '正在用各游戏引擎运行独立的图片、中文选项、动画与异常恢复场景；不会读取玩家存档或运行游戏剧情。'
    $renderDirectory = Join-Path $ReportDirectory '引擎渲染检查'
    $renderArguments = @('-B', (Join-Path $PSScriptRoot 'game-checker\real_game_render_check.py'), '--root', $RootDirectory,
        '--bridge', (Join-Path $packageRoot 'resources\bridge'), '--runtime', (Join-Path $packageRoot 'resources\dlss5\runtime'),
        '--scripts', (Join-Path $packageRoot 'resources\dlss5\scripts'), '--gpu-dll', (Join-Path $packageRoot 'resources\dlss5\native\TranslatorLab.Dlss5.Gpu.dll'),
        '--font', (Join-Path $packageRoot 'resources\fonts\NotoSansCJKsc-Regular.otf'), '--native-support', (Join-Path $PSScriptRoot 'game-checker\native-language.rpy'),
        '--fixture', (Join-Path $PSScriptRoot 'game-checker\render_fixture.rpy'), '--output', $renderDirectory)
    if ($ProjectsInventory) { $renderArguments += @('--projects', $ProjectsInventory) }
    & $python @renderArguments
    if ($LASTEXITCODE -ne 0) { Write-Warning '渲染检查包含失败项目；请查看详细日志与截图，不能视为全部兼容。' }
    $renderSummary = Join-Path $renderDirectory 'summary.json'
    if (Test-Path -LiteralPath $renderSummary) {
        $render = Get-Content -LiteralPath $renderSummary -Raw -Encoding UTF8 | ConvertFrom-Json
        $rows += @('', '## 引擎渲染检查', '', '在独立目录运行合成素材与本地译文，实际使用 NVIDIA GPU。相同引擎文件共享一次结果；不等于该游戏完整剧情已通关测试。', '', '| 游戏 | 引擎 | 结果 | 使用相同引擎的既有结果 |', '| --- | --- | --- | --- |')
        foreach ($item in $render.games) {
            $rows += '| ' + $item.game.Replace('|','/') + ' | ' + $item.engine + ' | ' + $item.status + ' | ' + $item.sharedEngineResult + ' |'
        }
    }
}
$rows += @('', '## 中文归属', '', '详细语言清单在“启动与语言检查.json”。目录和汉字仅提供线索；实际启动后，由 RenPy 已加载的语言条目确认中文，并排除翻译器管理目录和引擎公共文件。原生中文逐条保留，缺失外文继续补译。')
[IO.File]::WriteAllText((Join-Path $ReportDirectory '游戏兼容性测试报告.md'), ($rows -join "`r`n"), (New-Object Text.UTF8Encoding($true)))
Write-Host ('报告已保存：' + $ReportDirectory)
Write-Host '完成。报告区分启动前检查、剧情预读模拟和独立引擎渲染场景；没有调用翻译接口或修改玩家存档。'
