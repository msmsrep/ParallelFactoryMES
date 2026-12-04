<#
.SYNOPSIS
  見るだけのデモサイトを組み立てる（docs-dev/DemoSiteTasks.md DEMO-01）。

.DESCRIPTION
  src/ は変えない。いつもどおり publish した MesApp.Client.Web の出力を写し、デモ用に次を足す・書き換える。
  - index.html：<base href> をサブパスに、Blazor を自動起動させず demo-boot.js から起動、検索結果に出さない（noindex）
  - demo-sw.js（API を横取りする Service Worker）・demo-boot.js・api-snapshot.json（録った応答）
  圧縮済みの *.br / *.gz は置かない（Pages は使わず、書き換えた index.html と食い違うため）。

.EXAMPLE
  ./scripts/Build-Demo.ps1 -Snapshot <録った api-snapshot.json> -Out <出力フォルダ>
  ./scripts/Build-Demo.ps1 -Snapshot snap.json -Out _site/demo -BasePath /ParallelFactoryMES/demo/
#>
param(
    [Parameter(Mandatory)] [string] $Snapshot,
    [Parameter(Mandatory)] [string] $Out,
    # 公開する場所（先頭と末尾は /）
    [string] $BasePath = '/ParallelFactoryMES/demo/',
    # publish 済みの出力（wwwroot を含むフォルダ）を使うときに指定する。省けばここで publish する
    [string] $PublishDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

if (-not ($BasePath.StartsWith('/') -and $BasePath.EndsWith('/'))) {
    throw "-BasePath は / で始まり / で終わる形にしてください: $BasePath"
}
if (-not (Test-Path $Snapshot)) { throw "録った応答が見つかりません: $Snapshot" }

if (-not $PublishDir) {
    $PublishDir = Join-Path ([IO.Path]::GetTempPath()) ("mes-demo-publish-" + [guid]::NewGuid().ToString('N'))
    Write-Host "publish: $PublishDir"
    dotnet publish (Join-Path $root 'src/MesApp.Client.Web') -c Release -o $PublishDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish に失敗しました。' }
}
$wwwroot = Join-Path $PublishDir 'wwwroot'
if (-not (Test-Path (Join-Path $wwwroot 'index.html'))) { throw "publish の出力に wwwroot/index.html がありません: $PublishDir" }

# 出力先を作り直して写す（*.br / *.gz は除く）
if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item -ItemType Directory -Force $Out | Out-Null
$wwwrootFull = (Resolve-Path $wwwroot).Path
Get-ChildItem $wwwrootFull -Recurse -File |
    Where-Object { $_.Extension -notin '.br', '.gz' } |
    ForEach-Object {
        $dest = Join-Path $Out $_.FullName.Substring($wwwrootFull.Length).TrimStart('\', '/')
        New-Item -ItemType Directory -Force (Split-Path $dest -Parent) | Out-Null
        Copy-Item $_.FullName $dest
    }

# index.html を書き換える。どれか1つでも見つからなければ止める（publish の形が変わった合図）
$indexPath = Join-Path $Out 'index.html'
$html = [IO.File]::ReadAllText($indexPath)
function Replace-Once([string] $text, [string] $pattern, [string] $replacement, [string] $what) {
    $regex = [regex]::new($pattern)
    if (-not $regex.IsMatch($text)) { throw "index.html に $what が見つかりません（publish の出力の形が変わった可能性）。" }
    return $regex.Replace($text, $replacement, 1)
}
$html = Replace-Once $html '<base href="[^"]*"\s*/?>' "<base href=""$BasePath"" />`n    <meta name=""robots"" content=""noindex"" />" '<base href>'
$html = Replace-Once $html '<script src="(_framework/blazor\.webassembly[^"]*\.js)"></script>' '<script src="$1" autostart="false"></script>' 'blazor.webassembly の <script>'
$html = Replace-Once $html '</body>' "    <script src=""demo-boot.js""></script>`n</body>" '</body>'
[IO.File]::WriteAllText($indexPath, $html, [Text.UTF8Encoding]::new($false))

Copy-Item (Join-Path $PSScriptRoot 'demo/demo-sw.js') (Join-Path $Out 'demo-sw.js')
Copy-Item $Snapshot (Join-Path $Out 'api-snapshot.json')
# 録った応答とデモのスクリプトのハッシュを版にする。変われば Service Worker が入れ替わり、前の応答を使い続けない
$hashInput = @($Snapshot, (Join-Path $PSScriptRoot 'demo/demo-sw.js')) | ForEach-Object { (Get-FileHash $_ -Algorithm SHA256).Hash }
$version = (Get-FileHash -InputStream ([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($hashInput -join '')))).Hash.Substring(0, 12).ToLowerInvariant()
$boot = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'demo/demo-boot.js'))
if (-not $boot.Contains('__DEMO_VERSION__')) { throw 'demo-boot.js に __DEMO_VERSION__ がありません。' }
[IO.File]::WriteAllText((Join-Path $Out 'demo-boot.js'), $boot.Replace('__DEMO_VERSION__', $version), [Text.UTF8Encoding]::new($false))

$size = (Get-ChildItem $Out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("デモを組み立てました: {0}（{1:N1} MB、公開先 {2}）" -f (Resolve-Path $Out).Path, $size, $BasePath)
