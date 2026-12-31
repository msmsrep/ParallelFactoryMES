<#
.SYNOPSIS
    配布物に入る第三者ライブラリのライセンス一覧（THIRD-PARTY-NOTICES.txt）を作る。-Check では載せ漏れだけを調べる。

.DESCRIPTION
    発行結果の *.deps.json と画面の _framework/*.wasm から、実際に入るパッケージを拾う
    （csproj の参照だけでは間接的な依存が漏れ、復元結果の全部では開発時だけの依存が混ざるため）。
    ライセンス文は NuGet パッケージに同梱のものを使い、同梱が無いものは build/licenses/ の原文で補う。
    パッケージの版は書かない（版を上げるたびに一覧を直さずに済むようにする）。

    引数なしなら ZIP（win-x64 / linux-x64）とデスクトップ版（win-x64）を一時フォルダへ発行して作り直す。
    Pack-Zip.ps1 / Pack-Msix.ps1 は、発行した中身を -Check で確かめ、載せ漏れがあれば警告する。

.EXAMPLE
    ./build/ThirdPartyNotices.ps1                               # 一覧を作り直す（依存を足した・外したとき）
    ./build/ThirdPartyNotices.ps1 -Check -PublishDirectory <発行先>
#>
[CmdletBinding()]
param(
    # 発行済みのフォルダ。省略時はこのスクリプトが発行する
    [string[]]$PublishDirectory,

    [switch]$Check
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$noticesPath = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt'
$licenseTexts = Join-Path $PSScriptRoot 'licenses'
$clientAssets = Join-Path $repoRoot 'src/MesApp.Client.Web/obj/project.assets.json'

function Read-Json([string]$Path) {
    [IO.File]::ReadAllText($Path) | ConvertFrom-Json
}

function Read-Text([string]$Path) {
    ([IO.File]::ReadAllText($Path) -replace "`r`n?", "`n").Trim()
}

# 発行結果に入っているパッケージ（表示名 → NuGet のパッケージ名と版）
function Get-ShippedPackage([string[]]$Directories) {
    $found = @{}
    foreach ($directory in $Directories) {
        foreach ($file in Get-ChildItem $directory -Filter '*.deps.json' -File) {
            $deps = Read-Json $file.FullName
            foreach ($entry in $deps.targets.($deps.runtimeTarget.name).PSObject.Properties) {
                $type = $deps.libraries.($entry.Name).type
                if ($type -notin 'package', 'runtimepack') { continue }
                if (-not ($entry.Value.runtime -or $entry.Value.native -or $entry.Value.resources)) { continue }

                $id, $version = ($entry.Name -replace '^runtimepack\.', '') -split '/'
                # ランタイムは配布先ごとに名前が違うだけなので、1つにまとめて載せる
                $label = $id -replace '\.(win|linux)-(x64|arm64)$', ''
                $found[$label] = @{ Id = $id; Version = $version }
            }
        }

        # 画面（Blazor WebAssembly）の DLL は deps.json に載らない
        $framework = Join-Path $directory 'wwwroot/_framework'
        if (-not (Test-Path $framework)) { continue }
        $shipped = Get-ChildItem $framework -Filter '*.wasm' -File |
            ForEach-Object { $_.Name -replace '\.[0-9a-z]+\.wasm$', '' }
        $assets = Read-Json $clientAssets
        foreach ($target in $assets.targets.PSObject.Properties) {
            foreach ($entry in $target.Value.PSObject.Properties) {
                if ($entry.Value.type -ne 'package' -or -not $entry.Value.runtime) { continue }
                $names = $entry.Value.runtime.PSObject.Properties.Name |
                    ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }
                if (-not ($names | Where-Object { $_ -in $shipped })) { continue }
                $id, $version = $entry.Name -split '/'
                if (-not $found.ContainsKey($id)) { $found[$id] = @{ Id = $id; Version = $version } }
            }
        }
        foreach ($tfm in $assets.project.frameworks.PSObject.Properties) {
            foreach ($pack in $tfm.Value.downloadDependencies) {
                if ($pack.name -notlike 'Microsoft.NETCore.App.Runtime.Mono.browser-wasm') { continue }
                $found[$pack.name] = @{ Id = $pack.name; Version = ($pack.version -replace '^\[([^,\]]+).*$', '$1') }
            }
        }
    }
    $found
}

$temporary = $null
try {
    if (-not $PublishDirectory) {
        $temporary = Join-Path ([IO.Path]::GetTempPath()) ('mes-notices-' + [Guid]::NewGuid().ToString('N'))
        $targets = @(
            @{ Project = 'src/MesApp.Api/MesApp.Api.csproj'; Runtime = 'win-x64' }
            @{ Project = 'src/MesApp.Api/MesApp.Api.csproj'; Runtime = 'linux-x64' }
            @{ Project = 'src/MesApp.Desktop/MesApp.Desktop.csproj'; Runtime = 'win-x64' }
        )
        $PublishDirectory = foreach ($target in $targets) {
            $output = Join-Path $temporary "$([IO.Path]::GetFileNameWithoutExtension($target.Project))-$($target.Runtime)"
            Write-Host "発行中: $($target.Project) ($($target.Runtime))"
            dotnet publish (Join-Path $repoRoot $target.Project) -c Release -r $target.Runtime --self-contained true `
                -o $output --nologo -v q | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish が失敗しました（$($target.Project) / $($target.Runtime)）。" }
            $output
        }
    }

    $packages = Get-ShippedPackage $PublishDirectory
    if ($packages.Count -eq 0) { throw "パッケージが見つかりません: $($PublishDirectory -join ', ')" }

    if ($Check) {
        $listed = [IO.File]::ReadAllLines($noticesPath) |
            ForEach-Object { if ($_ -match '^- (\S+) \[') { $Matches[1] } }
        $missing = $packages.Keys | Where-Object { $_ -notin $listed } | Sort-Object
        if ($missing) {
            Write-Warning "THIRD-PARTY-NOTICES.txt に載っていないパッケージがあります。build/ThirdPartyNotices.ps1 で作り直してください: $($missing -join ', ')"
        }
        else { Write-Host "ライセンス一覧: 載せ漏れなし（$($packages.Count) 件）" }
        return
    }

    # --- ライセンス文を集める。同じ文は1回だけ載せ、当てはまるパッケージ名を並べる --------------
    $cache = $env:NUGET_PACKAGES
    if (-not $cache) { $cache = Join-Path $HOME '.nuget/packages' }
    $list = [Collections.Generic.List[string]]::new()
    $texts = [ordered]@{}
    function Add-LicenseText([string]$Text, [string]$Name) {
        if (-not $texts.Contains($Text)) { $texts[$Text] = [Collections.Generic.List[string]]::new() }
        $texts[$Text].Add($Name)
    }

    foreach ($name in $packages.Keys | Sort-Object) {
        $package = $packages[$name]
        $folder = Join-Path $cache "$($package.Id.ToLowerInvariant())/$($package.Version)"
        $nuspec = Get-ChildItem $folder -Filter '*.nuspec' -File | Select-Object -First 1
        if (-not $nuspec) { throw "nuspec が見つかりません: $folder" }
        $metadata = ([xml][IO.File]::ReadAllText($nuspec.FullName)).package.metadata
        $isExpression = $metadata.license.type -eq 'expression'
        $license = if ($isExpression) { $metadata.license.'#text' } else { 'see license text' }
        $copyright = "$($metadata.copyright)".Trim()
        $list.Add("- $name [$license] $copyright".TrimEnd())

        $files = @(Get-ChildItem $folder -File |
            Where-Object { $_.Name -match '^(LICENSE|COPYING|NOTICE|THIRD-?PARTY-?NOTICES)(\.(txt|md))?$' } | Sort-Object Name)
        foreach ($file in $files) { Add-LicenseText (Read-Text $file.FullName) $name }

        if (-not ($files | Where-Object { $_.Name -match '^(LICENSE|COPYING)' })) {
            $fallback = Join-Path $licenseTexts "$license.txt"
            if (-not $isExpression -or -not (Test-Path $fallback)) { throw "$name のライセンス文がありません。build/licenses/ に原文を足してください（$license）。" }
            $text = Read-Text $fallback
            # MIT は著作権表示も条件に含まれる。原文ファイルには許諾文しか無いので、パッケージの表示を付ける
            if ($license -eq 'MIT') { $text = "MIT License`n`n$copyright`n`n$text" }
            Add-LicenseText $text $name
        }
        if ($name -like 'SQLitePCLRaw.*') { Add-LicenseText (Read-Text (Join-Path $licenseTexts 'SQLitePCLRaw-NOTICE.txt')) $name }
    }

    $line = '=' * 80
    $out = [Collections.Generic.List[string]]::new()
    $out.Add(@"
Parallel Factory MES - 第三者ライブラリのライセンス / Third-Party Notices

本ソフトウェアの配布物には、以下の第三者ライブラリが含まれます。それぞれのライセンスに従って提供されます。
配布形態（ZIP・Docker・Microsoft Store）によって、含まれないものもあります。
カメラでのコード読み取りに使う barcode-detector / zxing-wasm は wwwroot/lib/barcode-detector/LICENSE.txt にあります。

Distributions of this software include the third-party libraries listed below, each provided under its own license.
Some are not included in every distribution (ZIP, Docker, Microsoft Store).
For barcode-detector / zxing-wasm, see wwwroot/lib/barcode-detector/LICENSE.txt.

（このファイルは build/ThirdPartyNotices.ps1 が作ります。手で直さないでください）

$line
Packages
$line
"@)
    $out.AddRange($list)
    foreach ($text in $texts.Keys) {
        $out.Add("`n$line`nApplies to: $($texts[$text] -join ', ')`n$line`n`n$text")
    }
    $body = (($out -join "`n") -replace "`r`n?", "`n") + "`n"
    [IO.File]::WriteAllText($noticesPath, $body, (New-Object Text.UTF8Encoding $true))
    Write-Host "作成: $noticesPath（$($packages.Count) 件）"
}
finally {
    if ($temporary -and (Test-Path $temporary)) { Remove-Item $temporary -Recurse -Force }
}
