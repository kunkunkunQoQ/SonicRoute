<#
.SYNOPSIS
    Single-command version bump, release-note scaffold, published-baseline sync, and doc hygiene check.
.DESCRIPTION
    Keeps build/Version.props as the single source of truth for the current desktop version/channel,
    docs/readme/shared.json as the single source of truth for published baseline metadata,
    and ensures evergreen GitHub READMEs, templates, and sibling Wiki pages stay version-decoupled.
.EXAMPLE
    # Bump source version to 2.21 (Beta) and scaffold docs/release-v2.21.md
    .\packaging\Updates\Sync-ReleaseVersion.ps1 -Version 2.21 -Channel Beta -InitReleaseNotes
.EXAMPLE
    # Prepare Stable 2.20 release (switch channel, regenerate README.ai.md, check everything)
    .\packaging\Updates\Sync-ReleaseVersion.ps1 -Version 2.20 -Channel Stable
.EXAMPLE
    # After GitHub Release is published, record published baseline (optionally from GitHub API)
    .\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AppendWikiHistory
.EXAMPLE
    # Read-only consistency & version-hygiene check (no files modified)
    .\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
#>
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+(?:\.\d+)?$')]
    [string]$Version,

    [ValidateSet('Stable', 'Beta')]
    [string]$Channel,

    [switch]$InitReleaseNotes,
    [switch]$ForceNotes,

    [switch]$MarkPublished,
    [switch]$FromGitHub,
    [string]$Repo = 'kunkunkunQoQ/SonicRoute',
    [string]$AndroidRepo = 'kunkunkunQoQ/SonicRoute-App',
    [ValidatePattern('^v?\d+\.\d+(?:\.\d+)?$')]
    [string]$ReleaseVersion,
    [ValidatePattern('^\d{4}-\d{2}-\d{2}$')]
    [string]$ReleaseDate,
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$ReleaseCommit,
    [ValidatePattern('^v?\d+\.\d+(?:\.\d+)?$')]
    [string]$AndroidVersion,
    [ValidatePattern('^\d{4}-\d{2}-\d{2}$')]
    [string]$AndroidDate,
    [int]$AndroidVersionCode,

    [switch]$AppendWikiHistory,
    [string]$WikiDirectory,

    [switch]$Check
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$versionPropsPath = Join-Path $repoRoot 'build/Version.props'
$sharedJsonPath = Join-Path $repoRoot 'docs/readme/shared.json'

if (-not $WikiDirectory) {
    $siblingWiki = Join-Path (Split-Path -Parent $repoRoot) 'SonicRoute.wiki'
    if (Test-Path -LiteralPath $siblingWiki -PathType Container) {
        $WikiDirectory = $siblingWiki
    }
}

function Read-VersionProps {
    if (-not (Test-Path -LiteralPath $versionPropsPath -PathType Leaf)) {
        throw "Missing build/Version.props at $versionPropsPath"
    }
    $raw = [IO.File]::ReadAllText($versionPropsPath, $utf8NoBom)
    $verMatch = [regex]::Match($raw, '<SonicRouteVersion>(\d+\.\d+(?:\.\d+)?)</SonicRouteVersion>')
    if (-not $verMatch.Success) { throw 'Invalid or missing <SonicRouteVersion> in build/Version.props' }
    $chanMatch = [regex]::Match($raw, '<SonicRouteReleaseChannel\b[^>]*>(\w+)</SonicRouteReleaseChannel>')
    [pscustomobject]@{
        Raw     = $raw
        Version = $verMatch.Groups[1].Value
        Tag     = 'v' + $verMatch.Groups[1].Value
        Channel = if ($chanMatch.Success) { $chanMatch.Groups[1].Value } else { 'Stable' }
    }
}

function Write-VersionProps([string]$NewVersion, [string]$NewChannel) {
    $current = Read-VersionProps
    $updated = $current.Raw
    if ($NewVersion) {
        $updated = [regex]::Replace(
            $updated,
            '<SonicRouteVersion>\d+\.\d+(?:\.\d+)?</SonicRouteVersion>',
            "<SonicRouteVersion>$NewVersion</SonicRouteVersion>",
            1
        )
    }
    if ($NewChannel) {
        $updated = [regex]::Replace(
            $updated,
            '(<SonicRouteReleaseChannel\b[^>]*>)\w+(</SonicRouteReleaseChannel>)',
            "`${1}$NewChannel`${2}",
            1
        )
    }
    if ($updated -cne $current.Raw) {
        [IO.File]::WriteAllText($versionPropsPath, $updated, $utf8NoBom)
        $effVer = if ($NewVersion) { $NewVersion } else { $current.Version }
        $effChan = if ($NewChannel) { $NewChannel } else { $current.Channel }
        Write-Host "[Version.props] Updated -> version=$effVer, channel=$effChan" -ForegroundColor Green
    } else {
        Write-Host "[Version.props] Already at version=$($current.Version), channel=$($current.Channel)" -ForegroundColor DarkGray
    }
}

function Invoke-NodeStep([string[]]$Arguments, [string]$Label) {
    Push-Location -LiteralPath $repoRoot
    try {
        & node @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "$Label failed (exit $LASTEXITCODE)."
        }
    } finally {
        Pop-Location
    }
}

function Invoke-ScaffoldReleaseNotes([string]$TargetVersion, [string]$TargetChannel) {
    $notesPath = Join-Path $repoRoot "docs/release-v$TargetVersion.md"
    if ((Test-Path -LiteralPath $notesPath -PathType Leaf) -and -not $ForceNotes) {
        Write-Host "[ReleaseNotes] Keeping existing docs/release-v$TargetVersion.md (pass -ForceNotes to regenerate)." -ForegroundColor Yellow
        return $notesPath
    }

    $tags = @(& git -C $repoRoot tag -l 'v*')
    if ($LASTEXITCODE -ne 0) { $tags = @() }
    $targetNum = [version]((($TargetVersion.Split('.') + @('0', '0', '0', '0'))[0..3]) -join '.')
    $prevTag = $tags | ForEach-Object {
        if ($_ -match '^v(\d+\.\d+(?:\.\d+)?)$') {
            $num = [version]((($Matches[1].Split('.') + @('0', '0', '0', '0'))[0..3]) -join '.')
            if ($num -lt $targetNum) { [pscustomobject]@{ Tag = $_; Num = $num } }
        }
    } | Sort-Object Num -Descending | Select-Object -First 1 | ForEach-Object { $_.Tag }

    $range = if ($prevTag) { "$prevTag..HEAD" } else { 'HEAD' }
    $prevOutEnc = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = $utf8NoBom
        $commits = @(& git -C $repoRoot log $range --no-merges --pretty=format:"%s (%h)" 2>$null)
    } finally {
        [Console]::OutputEncoding = $prevOutEnc
    }

    $feats = @(); $fixes = @(); $perfs = @(); $others = @()
    foreach ($c in $commits) {
        if ([string]::IsNullOrWhiteSpace($c)) { continue }
        if ($c -match '^feat(\([^)]+\))?:') { $feats += "- $c" }
        elseif ($c -match '^fix(\([^)]+\))?:') { $fixes += "- $c" }
        elseif ($c -match '^(perf|refactor)(\([^)]+\))?:') { $perfs += "- $c" }
        else { $others += "- $c" }
    }

    $tag = "v$TargetVersion"
    $repoUrl = "https://github.com/$Repo"
    $compareUrl = if ($prevTag) { "$repoUrl/compare/$prevTag...$tag" } else { "$repoUrl/commits/$tag" }
    $dlBase = "$repoUrl/releases/download/$tag"
    $statusNote = if ($TargetChannel -eq 'Beta') {
        "本说明对应准备中的 **SonicRoute ``$TargetVersion``（Beta）**（提交范围：``$range``）。正式发布前请校对亮点与已知限制。"
    } else {
        "本说明对应 **SonicRoute ``$TargetVersion``**（提交范围：``$range``）。发布前请校对亮点、验证范围与说明。"
    }

    $sb = [Text.StringBuilder]::new()
    [void]$sb.AppendLine("# 🎧 SonicRoute $tag")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("> $statusNote")
    [void]$sb.AppendLine(">")
    [void]$sb.AppendLine("> [📥 GitHub 发行页]($repoUrl/releases) · [📖 使用指南]($repoUrl/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [🔍 源码变更]($compareUrl)")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("---")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## ✨ 更新亮点")
    [void]$sb.AppendLine("")
    $highlights = @($feats + $fixes + $perfs) | Select-Object -First 6
    if ($highlights.Count -gt 0) {
        foreach ($h in $highlights) { [void]$sb.AppendLine($h) }
    } else {
        [void]$sb.AppendLine("- （请补充本版核心更新亮点）")
    }
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("---")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## 🛠️ 详细更新")
    [void]$sb.AppendLine("")
    $sec = 0
    if ($feats.Count -gt 0) {
        $sec++; [void]$sb.AppendLine("### $sec. 新增功能与特性"); [void]$sb.AppendLine("")
        foreach ($item in $feats) { [void]$sb.AppendLine($item) }; [void]$sb.AppendLine("")
    }
    if ($fixes.Count -gt 0) {
        $sec++; [void]$sb.AppendLine("### $sec. 缺陷修复"); [void]$sb.AppendLine("")
        foreach ($item in $fixes) { [void]$sb.AppendLine($item) }; [void]$sb.AppendLine("")
    }
    if ($perfs.Count -gt 0) {
        $sec++; [void]$sb.AppendLine("### $sec. 性能与重构优化"); [void]$sb.AppendLine("")
        foreach ($item in $perfs) { [void]$sb.AppendLine($item) }; [void]$sb.AppendLine("")
    }
    if ($others.Count -gt 0) {
        $sec++; [void]$sb.AppendLine("### $sec. 其他变更"); [void]$sb.AppendLine("")
        foreach ($item in $others) { [void]$sb.AppendLine($item) }; [void]$sb.AppendLine("")
    }
    if ($sec -eq 0) { [void]$sb.AppendLine("- （暂无提交记录）"); [void]$sb.AppendLine("") }
    [void]$sb.AppendLine("<details>")
    [void]$sb.AppendLine("<summary>English release notes</summary>")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## Changes in $tag")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("See [source changes]($compareUrl) for the commits in this release. Portable Full and Lite executables include the .NET 10 Native AOT runtime (x64 and experimental ARM64).")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("</details>")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("---")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## 📦 资产下载与校验")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("| 版本 | 下载 | 说明 |")
    [void]$sb.AppendLine("| --- | --- | --- |")
    [void]$sb.AppendLine("| ⭐ **Full** | [x64]($dlBase/SonicRoute-$tag-x64.exe) / [ARM64（实验）]($dlBase/SonicRoute-$tag-arm64.exe) | Windows 本机音频、Windows Link、蓝牙接收、Android 互联与 AirPlay。单文件 EXE，内置 .NET 10 Native AOT 运行时。 |")
    [void]$sb.AppendLine("| ⚡ **Lite** | [x64]($dlBase/SonicRoute-$tag-Lite-x64.exe) / [ARM64（实验）]($dlBase/SonicRoute-$tag-Lite-arm64.exe) | 仅 Windows 本机音频。单文件 EXE，内置 .NET 10 Native AOT 运行时。 |")
    [void]$sb.AppendLine("| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新，在架版本以商店页面为准。 |")
    [void]$sb.AppendLine("| 📋 **更新清单 / 校验** | [``SonicRoute-update.json``]($dlBase/SonicRoute-update.json) / [``SHA256SUMS.txt``]($dlBase/SHA256SUMS.txt) | 便携更新清单与 SHA-256 校验散列。 |")
    [void]$sb.AppendLine("| 📱 **SonicRoute Android App** | [Android 发行页](https://github.com/$AndroidRepo/releases/latest) / [安装说明](https://github.com/$AndroidRepo/blob/main/README.md#install) | 可选（Android 10+）。ADB 互联不强制安装手机端 App。 |")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。SHA-256 用于完整性校验，不是独立发布者数字签名。")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("手动升级便携版时，先从托盘退出对应版型，再替换匹配的 EXE。设置与规则保留在用户数据目录。商店版通过 Microsoft Store 更新。")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("To upgrade a portable edition, exit it from the system tray and replace its matching executable. Settings and rules remain in the user data directory. The Microsoft Store handles installation and updates for both Full and Lite.")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("---")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## 📜 许可证说明（GPL-3.0-only）")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文]($repoUrl/blob/$tag/LICENSE) · [第三方声明]($repoUrl/blob/$tag/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [源代码变更]($compareUrl)")

    [IO.File]::WriteAllText($notesPath, $sb.ToString(), $utf8NoBom)
    Write-Host "[ReleaseNotes] Generated draft at docs/release-$tag.md (base: $(if ($prevTag) { $prevTag } else { 'root' }), commits: $($commits.Count))" -ForegroundColor Green
    return $notesPath
}

function Invoke-MarkPublished {
    $shared = Get-Content -LiteralPath $sharedJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $vp = Read-VersionProps

    $pubTag = $null
    $pubDate = $null
    $pubCommit = $null

    if ($FromGitHub) {
        Write-Host "[MarkPublished] Querying latest GitHub Release for $Repo..." -ForegroundColor Cyan
        $relJson = & gh api "/repos/$Repo/releases/latest"
        if ($LASTEXITCODE -ne 0 -or -not $relJson) { throw "Failed to query latest GitHub release for $Repo." }
        $rel = ($relJson -join "`n") | ConvertFrom-Json
        $pubTag = [string]$rel.tag_name
        $pubDate = ([DateTimeOffset]::Parse([string]$rel.published_at)).ToOffset([TimeSpan]::FromHours(8)).ToString('yyyy-MM-dd')
        $tagShaOut = & git -C $repoRoot ls-remote --tags "https://github.com/$Repo.git" "refs/tags/$pubTag" "refs/tags/$pubTag^{}"
        if ($LASTEXITCODE -eq 0 -and $tagShaOut) {
            foreach ($line in ($tagShaOut -split '\r?\n')) {
                $parts = $line -split '\s+'
                if ($parts.Count -ge 2) {
                    if ($parts[1] -eq "refs/tags/$pubTag^{}") { $pubCommit = $parts[0]; break }
                    if ($parts[1] -eq "refs/tags/$pubTag") { $pubCommit = $parts[0] }
                }
            }
        }
        if (-not $pubCommit -and $rel.target_commitish -match '^[a-f0-9]{40}$') {
            $pubCommit = [string]$rel.target_commitish
        }
    }

    if ($ReleaseVersion) { $pubTag = if ($ReleaseVersion.StartsWith('v')) { $ReleaseVersion } else { "v$ReleaseVersion" } }
    if (-not $pubTag) { $pubTag = $vp.Tag }
    if ($ReleaseDate) { $pubDate = $ReleaseDate }
    if (-not $pubDate) { $pubDate = (Get-Date).ToString('yyyy-MM-dd') }
    if ($ReleaseCommit) { $pubCommit = $ReleaseCommit }
    if (-not $pubCommit) {
        $pubCommit = (& git -C $repoRoot rev-parse HEAD | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $pubCommit -notmatch '^[a-f0-9]{40}$') {
            throw 'Unable to resolve 40-char release commit SHA; pass -ReleaseCommit explicitly.'
        }
    }

    $shared.release = $pubTag
    $shared.releaseDate = $pubDate
    $shared.releaseCommit = $pubCommit

    if ($AndroidVersion) {
        $shared.androidRelease = if ($AndroidVersion.StartsWith('v')) { $AndroidVersion } else { "v$AndroidVersion" }
    }
    if ($AndroidDate) { $shared.androidReleaseDate = $AndroidDate }
    if ($AndroidVersionCode -gt 0) { $shared.androidVersionCode = $AndroidVersionCode }

    $json = ($shared | ConvertTo-Json -Depth 10) + "`n"
    [IO.File]::WriteAllText($sharedJsonPath, $json, $utf8NoBom)
    Write-Host "[shared.json] Published baseline -> $($shared.release) ($($shared.releaseDate), $($shared.releaseCommit.Substring(0,8))), Android $($shared.androidRelease)" -ForegroundColor Green

    if ($AppendWikiHistory) {
        Invoke-AppendWikiHistory -Tag $pubTag -Date $pubDate
    }
}

function Invoke-AppendWikiHistory([string]$Tag, [string]$Date) {
    if (-not $WikiDirectory -or -not (Test-Path -LiteralPath (Join-Path $WikiDirectory '09-版本历史.md') -PathType Leaf)) {
        Write-Warning 'Sibling SonicRoute.wiki/09-版本历史.md not found; skipped Wiki history update.'
        return
    }
    $historyPath = Join-Path $WikiDirectory '09-版本历史.md'
    $content = [IO.File]::ReadAllText($historyPath, $utf8NoBom)
    $anchor = $Tag.ToLowerInvariant().Replace('.', '')
    if ($content -match "(?m)^<a id=`"$([regex]::Escape($anchor))`"></a>") {
        Write-Host "[Wiki] 09-版本历史.md already contains #$anchor; skipping duplicate insert." -ForegroundColor DarkGray
        return
    }

    $verPlain = $Tag.TrimStart('v')
    $notesFile = Join-Path $repoRoot "docs/release-$Tag.md"
    $bullets = @()
    if (Test-Path -LiteralPath $notesFile -PathType Leaf) {
        $notesText = [IO.File]::ReadAllText($notesFile, $utf8NoBom)
        $m = [regex]::Match($notesText, '(?ms)^## ✨ 更新亮点\r?\n+(.*?)(?=^---|\r?\n## )')
        if ($m.Success) {
            $bullets = @($m.Groups[1].Value -split '\r?\n' | Where-Object { $_ -match '^\s*-\s+' })
        }
    }
    if ($bullets.Count -eq 0) {
        $bullets = @("- 详见 [Windows $verPlain 发布说明](https://github.com/$Repo/releases/tag/$Tag)。")
    }

    $entry = @(
        "<a id=`"$anchor`"></a>",
        "",
        "## $Tag · 正式版更新",
        "",
        "**发布日期为 $Date。** [Windows $verPlain 更新说明及下载](https://github.com/$Repo/releases/tag/$Tag)",
        ""
    ) + $bullets + @("")
    $entryBlock = ($entry -join "`n") + "`n"

    # Prepend anchor to the quick-jump bar if present
    $content = [regex]::Replace($content, '(?m)^(\[v\d+\.\d+(?:\.\d+)?\]\(#v\d+\))', "[$Tag](#$anchor) · `$1", 1)
    # Insert section before the first existing version anchor
    $firstAnchor = [regex]::Match($content, '(?m)^<a id="v\d+"></a>')
    if (-not $firstAnchor.Success) {
        throw 'Could not locate first version anchor in 09-版本历史.md'
    }
    $updated = $content.Insert($firstAnchor.Index, $entryBlock)
    [IO.File]::WriteAllText($historyPath, $updated, $utf8NoBom)
    Write-Host "[Wiki] Prepended $Tag entry to $historyPath (not committed/pushed)." -ForegroundColor Green
}

function Invoke-HygieneCheck {
    $vp = Read-VersionProps
    Write-Host "==> Checking version hygiene (source: $($vp.Tag) / $($vp.Channel))..." -ForegroundColor Cyan

    Invoke-NodeStep -Arguments @('--test', 'docs/performance/anonymize.test.cjs') -Label 'anonymize.test'
    Invoke-NodeStep -Arguments @('docs/performance/render.cjs', '--check') -Label 'performance render --check'
    Invoke-NodeStep -Arguments @('docs/readme/generate.cjs', '--check') -Label 'readme generate --check'

    $errors = [Collections.Generic.List[string]]::new()

    # Ensure no 9-language README title hardcodes a version number
    $shared = Get-Content -LiteralPath $sharedJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($lang in $shared.languages) {
        $readmePath = Join-Path $repoRoot $lang.file
        $firstHeading = (Get-Content -LiteralPath $readmePath -Encoding UTF8 | Where-Object { $_ -match '^# ' } | Select-Object -First 1)
        if ($firstHeading -match '\b\d+\.\d+\b') {
            $errors.Add("$($lang.file): H1 heading should stay evergreen without version number -> $firstHeading")
        }
        $rawReadme = [IO.File]::ReadAllText($readmePath, $utf8NoBom)
        if ($rawReadme -match 'img\.shields\.io/static/v1\?[^)]*message=v\d+\.\d+') {
            $errors.Add("$($lang.file): static version badge found; use live GitHub release badge")
        }
    }

    # Ensure GitHub issue/discussion templates do not hardcode stale 2.02-style placeholders
    $templateFiles = Get-ChildItem -LiteralPath (Join-Path $repoRoot '.github') -Recurse -File -Filter '*.yml' | Where-Object {
        $_.FullName -match 'ISSUE_TEMPLATE|DISCUSSION_TEMPLATE'
    }
    foreach ($tf in $templateFiles) {
        $rel = $tf.FullName.Substring($repoRoot.Length + 1)
        $hits = Select-String -LiteralPath $tf.FullName -Pattern 'SonicRoute v2\.\d{2}(?!\+)(?=\s|$)|e\.g\.,\s*2\.\d{2}(?!\+)(?=\s|$)'
        foreach ($h in $hits) {
            $errors.Add("${rel}:L$($h.LineNumber): stale specific version placeholder -> $($h.Line.Trim())")
        }
    }

    # Optional read-only check on sibling SonicRoute.wiki evergreen pages
    if ($WikiDirectory -and (Test-Path -LiteralPath $WikiDirectory -PathType Container)) {
        $wikiHeaders = @('Home.md', '_Sidebar.md', '_Footer.md', '01-使用指南.md', 'AI.md')
        foreach ($wf in $wikiHeaders) {
            $wp = Join-Path $WikiDirectory $wf
            if (-not (Test-Path -LiteralPath $wp -PathType Leaf)) { continue }
            $firstLines = (Get-Content -LiteralPath $wp -Encoding UTF8 -TotalCount 3) -join "`n"
            if ($firstLines -match 'SonicRoute\s+\d+\.\d+|MACHINE_KNOWLEDGE_SPEC_V\d+\.\d+') {
                $errors.Add("SonicRoute.wiki/$wf : top heading/banner still hardcodes a current version number")
            }
        }
    }

    if ($errors.Count -gt 0) {
        foreach ($e in $errors) { Write-Host "  [FAIL] $e" -ForegroundColor Red }
        throw "Version hygiene check failed with $($errors.Count) issue(s)."
    }

    Write-Host "==> All version & documentation hygiene checks passed." -ForegroundColor Green
}

# --- Main flow ---
$didMutate = $false

if ($Version -or $Channel) {
    if ($Check) { throw '-Check is read-only and cannot be combined with -Version or -Channel.' }
    Write-VersionProps -NewVersion $Version -NewChannel $Channel
    $didMutate = $true
}

if ($InitReleaseNotes) {
    if ($Check) { throw '-Check is read-only and cannot be combined with -InitReleaseNotes.' }
    $vpNow = Read-VersionProps
    $null = Invoke-ScaffoldReleaseNotes -TargetVersion $vpNow.Version -TargetChannel $vpNow.Channel
    $didMutate = $true
}

if ($MarkPublished) {
    if ($Check) { throw '-Check is read-only and cannot be combined with -MarkPublished.' }
    Invoke-MarkPublished
    $didMutate = $true
} elseif ($AppendWikiHistory) {
    if ($Check) { throw '-Check is read-only and cannot be combined with -AppendWikiHistory.' }
    $sharedNow = Get-Content -LiteralPath $sharedJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Invoke-AppendWikiHistory -Tag $sharedNow.release -Date $sharedNow.releaseDate
    $didMutate = $true
}

if ($didMutate) {
    Invoke-NodeStep -Arguments @('docs/readme/generate.cjs') -Label 'readme generate'
    Invoke-HygieneCheck
} else {
    Invoke-HygieneCheck
}
