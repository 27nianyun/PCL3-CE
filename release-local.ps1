#Requires -Version 5.1
<#
.SYNOPSIS
    本地发布 PCL₃：构建到 E 盘、上传 GitHub Release，并在确认上传成功后安全清理本地旧版 exe。

.DESCRIPTION
    流程：
      1. 调用 build-local.ps1 构建（自包含单文件），默认输出到 E:\PCL3-Release；
      2. 把构建出的 exe 命名为 PCL3-<版本>-<架构>.exe；
      3. 上传到 GitHub Release（Release 不存在时自动创建，并用 CHANGELOG 对应章节作为说明）；
      4. 回查 Release，确认该资产的名称、状态（uploaded）、大小、SHA-256 与本地文件完全一致；
      5. 只有确认通过后，才逐个核对输出目录里的旧版 exe：
         旧版本已在 GitHub Release 中存在且校验一致的才删除；查不到、仍是草稿、
         校验失败或未上传完成的，一律保留并给出明确提示。

    任何上传异常或确认失败都会中止流程：不会删除任何本地旧版 exe。

.PARAMETER Version
    要发布的版本号，默认读取 Plain Craft Launcher 2\metadata.json 里的 version.base。

.PARAMETER OutputDir
    构建产物与本地 exe 所在目录，默认 E:\PCL3-Release。

.PARAMETER Platform
    x64（默认）或 ARM64。

.PARAMETER Repo
    GitHub 仓库（owner/name），默认从 git remote origin 解析，解析失败用 27nianyun/PCL3-CE。

.PARAMETER SkipBuild
    跳过构建，直接使用输出目录里已有的 exe。

.PARAMETER CleanupOnly
    只做“确认后清理旧版 exe”，不构建也不上传。用于手动整理本地旧版本。

.PARAMETER NoCleanup
    只构建并上传确认，不清理任何本地旧版 exe。

.EXAMPLE
    ./release-local.ps1

.EXAMPLE
    ./release-local.ps1 -SkipBuild

.EXAMPLE
    ./release-local.ps1 -CleanupOnly
#>
[CmdletBinding()]
param(
    [string]$Version = '',

    [string]$OutputDir = 'E:\PCL3-Release',

    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',

    [string]$Repo = '',

    [switch]$SkipBuild,

    [switch]$CleanupOnly,

    [switch]$NoCleanup
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

function Write-Info {
    param([string]$Message)
    Write-Host "[发布] $Message"
}

function Write-WarnLine {
    param([string]$Message)
    Write-Warning $Message
}

# 输出目录必须在 E 盘或显式指定的盘上存在；默认 E:\PCL3-Release 在 E 盘缺失时直接报错
if ([string]::IsNullOrWhiteSpace($OutputDir)) { throw 'OutputDir 不能为空。' }
if ($OutputDir -match '^[A-Za-z]:') {
    $drive = $OutputDir.Substring(0, 2)
    if (-not (Test-Path "$drive\")) {
        throw "输出目录 $OutputDir 位于 $drive 盘，但当前未检测到 $drive 盘。请连接 $drive 盘，或用 -OutputDir 指定其他目录。"
    }
}
$outDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $root $OutputDir }
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

$archLower = if ($Platform -eq 'ARM64') { 'arm64' } else { 'x64' }

if ([string]::IsNullOrWhiteSpace($Version)) {
    $metaPath = Join-Path $root 'Plain Craft Launcher 2\metadata.json'
    if (-not (Test-Path $metaPath)) { throw "找不到 $metaPath，无法确定版本号，请用 -Version 指定。" }
    $meta = Get-Content -Path $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $Version = [string]$meta.version.base
}
if ([string]::IsNullOrWhiteSpace($Version)) { throw '无法确定版本号，请用 -Version 指定。' }
$Version = $Version.Trim().TrimStart('v')

$assetName = "PCL3-$Version-$archLower.exe"
$assetPath = Join-Path $outDir $assetName

if ([string]::IsNullOrWhiteSpace($Repo)) {
    $gitCmd = Get-Command git -ErrorAction SilentlyContinue
    if ($null -ne $gitCmd) {
        $remoteUrl = & $gitCmd.Source -C $root remote get-url origin 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($remoteUrl)) {
            $m = [regex]::Match($remoteUrl.Trim(), 'github\.com[:/](?<repo>[^/]+/[^/]+?)(?:\.git)?/?$')
            if ($m.Success) { $Repo = $m.Groups['repo'].Value }
        }
    }
}
if ([string]::IsNullOrWhiteSpace($Repo)) { $Repo = '27nianyun/PCL3-CE' }

$ghCmd = Get-Command gh -ErrorAction SilentlyContinue
if ($null -eq $ghCmd) {
    throw '未找到 gh（GitHub CLI）。请先安装 gh 并执行 gh auth login，再运行本脚本。'
}
$ghPath = $ghCmd.Source

function Invoke-Gh {
    param([string[]]$GhArgs)
    # 5.1 下原生命令的 stderr 在 ErrorActionPreference=Stop 时会变成终止错误，这里必须临时放宽，
    # 否则 gh 的普通提示（如 release not found）会直接中断脚本。
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $ghPath @GhArgs 2>&1
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{
        ExitCode = $code
        Output   = (($output | ForEach-Object { "$_" }) -join "`n").Trim()
    }
}

# 先确认 gh 已登录，避免白等一次完整构建后才发现无法上传
$authCheck = Invoke-Gh @('auth', 'status')
if ($authCheck.ExitCode -ne 0) {
    throw "gh 尚未登录或登录已失效，请先执行 gh auth login。详细信息：$($authCheck.Output)"
}

# 读取指定版本的 Release；不存在或查询失败返回 $null
function Get-ReleaseInfo {
    param([string]$Tag)
    $r = Invoke-Gh @('release', 'view', $Tag, '--repo', $Repo, '--json', 'isDraft,tagName,assets')
    if ($r.ExitCode -ne 0) { return $null }
    try {
        return ($r.Output | ConvertFrom-Json)
    } catch {
        return $null
    }
}

# 严格核对：Release 已发布、资产状态 uploaded、大小一致、SHA-256 摘要一致
function Test-AssetConfirmed {
    param(
        [string]$Tag,
        [string]$Name,
        [string]$FilePath
    )

    if (-not (Test-Path $FilePath)) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "本地文件不存在：$FilePath" }
    }

    $release = Get-ReleaseInfo -Tag $Tag
    if ($null -eq $release) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "GitHub 上查不到 Release $Tag" }
    }
    if ([bool]$release.isDraft) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "Release $Tag 仍是草稿，尚未正式发布" }
    }

    $asset = $release.assets | Where-Object { $_.name -eq $Name } | Select-Object -First 1
    if ($null -eq $asset) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "Release $Tag 中没有资产 $Name" }
    }
    if ($asset.state -and [string]$asset.state -ne 'uploaded') {
        return [pscustomobject]@{ Confirmed = $false; Reason = "资产 $Name 的状态为 $($asset.state)，上传尚未完成" }
    }

    $localFile = Get-Item -Path $FilePath
    if ([int64]$asset.size -ne [int64]$localFile.Length) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "大小不一致（本地 $($localFile.Length) 字节，Release $($asset.size) 字节）" }
    }

    $digest = [string]$asset.digest
    if ([string]::IsNullOrWhiteSpace($digest) -or -not $digest.StartsWith('sha256:')) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "Release 未提供 $Name 的 SHA-256 摘要，无法确认内容一致" }
    }
    $localHash = (Get-FileHash -Path $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $remoteHash = $digest.Substring(7).ToLowerInvariant()
    if ($localHash -ne $remoteHash) {
        return [pscustomobject]@{ Confirmed = $false; Reason = "SHA-256 不一致（本地 $localHash，Release $remoteHash）" }
    }

    return [pscustomobject]@{ Confirmed = $true; Reason = 'Release 已发布且名称、状态、大小、SHA-256 全部一致' }
}

function Wait-AssetConfirmed {
    param(
        [string]$Tag,
        [string]$Name,
        [string]$FilePath,
        [int]$Attempts = 6,
        [int]$DelaySeconds = 5
    )
    $last = [pscustomobject]@{ Confirmed = $false; Reason = '尚未校验' }
    for ($i = 1; $i -le $Attempts; $i++) {
        $last = Test-AssetConfirmed -Tag $Tag -Name $Name -FilePath $FilePath
        if ($last.Confirmed) { return $last }
        if ($i -lt $Attempts) {
            Write-Info "第 $i 次确认未通过（$($last.Reason)），$DelaySeconds 秒后重试…"
            Start-Sleep -Seconds $DelaySeconds
        }
    }
    return $last
}

# 逐个核对并清理输出目录中的旧版 exe：确认已成功上传到 Release 的才删除
function Remove-ConfirmedOldExes {
    param(
        [string]$Directory,
        [string]$KeepName
    )

    $deleted = 0
    $kept = 0
    $files = Get-ChildItem -Path $Directory -Filter 'PCL3-*.exe' -File -ErrorAction SilentlyContinue
    foreach ($file in $files) {
        if ($file.Name -eq $KeepName) { continue }

        $m = [regex]::Match($file.Name, '^PCL3-(?<ver>.+)-(?<arch>x64|arm64)\.exe$', 'IgnoreCase')
        if (-not $m.Success) {
            Write-WarnLine "已保留旧版 exe：$($file.Name)（文件名不符合 PCL3-<版本>-<架构>.exe，无法确认对应哪个 Release）"
            $kept++
            continue
        }

        $oldVersion = $m.Groups['ver'].Value
        $check = Test-AssetConfirmed -Tag $oldVersion -Name $file.Name -FilePath $file.FullName
        if (-not $check.Confirmed) {
            Write-WarnLine "已保留旧版 exe：$($file.Name)（原因：$($check.Reason)。未确认已上传到 Release，为避免误删不做删除）"
            $kept++
            continue
        }

        try {
            Remove-Item -Path $file.FullName -Force
            Write-Info "已删除旧版 exe：$($file.Name)（Release $oldVersion 已确认上传）"
            $deleted++
        } catch {
            Write-WarnLine "已保留旧版 exe：$($file.Name)（删除失败：$($_.Exception.Message)）"
            $kept++
        }
    }

    return [pscustomobject]@{ Deleted = $deleted; Kept = $kept }
}

# 从 CHANGELOG.md 里截取当前版本的章节作为 Release 说明
function Get-ChangelogNotes {
    param([string]$ReleaseVersion)
    $changelogPath = Join-Path $root 'CHANGELOG.md'
    if (Test-Path $changelogPath) {
        $lines = Get-Content -Path $changelogPath -Encoding UTF8
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match "^##\s+$([regex]::Escape($ReleaseVersion))(\s|（|\(|$)") {
                $start = $i
                break
            }
        }
        if ($start -ge 0) {
            $end = $lines.Count - 1
            for ($j = $start + 1; $j -lt $lines.Count; $j++) {
                if ($lines[$j] -match '^##\s+') { $end = $j - 1; break }
            }
            $section = ($lines[$start..$end] -join "`n").Trim()
            if (-not [string]::IsNullOrWhiteSpace($section)) {
                return "$section`n`n### 下载`n`n| 文件 | 说明 |`n| --- | --- |`n| ``$assetName`` | Windows $Platform 版本 |`n"
            }
        }
    }
    return "## PCL₃ $ReleaseVersion`n`n发布版本 $ReleaseVersion。`n`n### 下载`n`n| 文件 | 说明 |`n| --- | --- |`n| ``$assetName`` | Windows $Platform 版本 |`n"
}

# ============ 仅清理模式 ============
if ($CleanupOnly) {
    Write-Info "仅清理模式：逐个核对 $outDir 中的旧版 exe，确认已上传到 Release $Repo 的才删除。"
    $result = Remove-ConfirmedOldExes -Directory $outDir -KeepName $assetName
    Write-Info "清理完成：已删除 $($result.Deleted) 个，保留 $($result.Kept) 个。"
    exit 0
}

# ============ 1. 构建 ============
if (-not $SkipBuild) {
    Write-Info "开始构建（输出到 $outDir）…"
    try {
        & (Join-Path $root 'build-local.ps1') -Configuration Release -Platform $Platform -OutputDir $outDir -SelfContained
    } catch {
        Write-Host "[发布] 构建失败：$($_.Exception.Message)" -ForegroundColor Red
        Write-Host '[发布] 已中止：未上传、未删除任何本地旧版 exe。' -ForegroundColor Yellow
        exit 1
    }
    if (-not $?) {
        Write-Host '[发布] 构建失败，已中止：未上传、未删除任何本地旧版 exe。' -ForegroundColor Red
        exit 1
    }
} else {
    Write-Info '已跳过构建，使用输出目录中现有的 exe。'
}

# ============ 2. 整理要上传的 exe ============
$sourceExe = $null
foreach ($candidate in @('Plain Craft Launcher 2.exe', 'PCL₃-CE.exe', 'PCL3-CE.exe')) {
    $p = Join-Path $outDir $candidate
    if (Test-Path $p) { $sourceExe = $p; break }
}
if ($null -eq $sourceExe -and (Test-Path $assetPath)) {
    $sourceExe = $assetPath
} elseif ($null -eq $sourceExe) {
    $newest = Get-ChildItem -Path $outDir -Filter '*.exe' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike 'PCL3-*' } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if ($null -ne $newest) { $sourceExe = $newest.FullName }
}
if ($null -eq $sourceExe) {
    throw "输出目录 $outDir 中没有找到可发布的 exe，已中止：未上传、未删除任何本地旧版 exe。"
}

if ([System.IO.Path]::GetFullPath($sourceExe) -ne [System.IO.Path]::GetFullPath($assetPath)) {
    Move-Item -Path $sourceExe -Destination $assetPath -Force
    Write-Info "已生成发布文件：$assetName"
} else {
    Write-Info "使用已存在的发布文件：$assetName"
}

$localFile = Get-Item -Path $assetPath
$localHash = (Get-FileHash -Path $assetPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Info "本地文件：$($localFile.FullName)（$([math]::Round($localFile.Length / 1MB, 1)) MB，SHA-256 $localHash）"

# ============ 3~5. 上传、确认、清理（任一环节异常都不删除旧版） ============
$exitCode = 0
try {
    $release = Get-ReleaseInfo -Tag $Version
    if ($null -eq $release) {
        Write-Info "Release $Version 不存在，正在创建并上传 $assetName …"
        $notes = Get-ChangelogNotes -ReleaseVersion $Version
        $notesFile = [System.IO.Path]::GetTempFileName()
        try {
            [System.IO.File]::WriteAllText($notesFile, $notes, (New-Object System.Text.UTF8Encoding($false)))
            $r = Invoke-Gh @('release', 'create', $Version, $assetPath, '--repo', $Repo, '--title', "PCL₃ $Version", '--notes-file', $notesFile)
        } finally {
            if (Test-Path $notesFile) { Remove-Item -Path $notesFile -Force -ErrorAction SilentlyContinue }
        }
    } else {
        Write-Info "Release $Version 已存在，正在上传（覆盖同名资产）$assetName …"
        $r = Invoke-Gh @('release', 'upload', $Version, $assetPath, '--repo', $Repo, '--clobber')
    }

    if ($r.ExitCode -ne 0) {
        throw "gh 上传失败（退出码 $($r.ExitCode)）：$($r.Output)"
    }

    Write-Info '上传返回成功，正在向 GitHub 回查确认资产…'
    $confirm = Wait-AssetConfirmed -Tag $Version -Name $assetName -FilePath $assetPath
    if (-not $confirm.Confirmed) {
        throw "无法确认 $assetName 已成功上传到 Release $Version：$($confirm.Reason)"
    }
    Write-Info "确认成功：$($confirm.Reason)"

    if ($NoCleanup) {
        Write-Info '已指定 -NoCleanup，不清理任何本地旧版 exe。'
    } else {
        $result = Remove-ConfirmedOldExes -Directory $outDir -KeepName $assetName
        Write-Info "旧版清理：已删除 $($result.Deleted) 个，保留 $($result.Kept) 个。"
    }

    Write-Info "发布完成：$Repo Release $Version → $assetName"
    Write-Info "供使用者下载：https://github.com/$Repo/releases/download/$Version/$assetName"
} catch {
    $exitCode = 1
    Write-Host "[发布] 失败：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host "[发布] 已保留本地旧版 exe，未删除任何文件。请确认上传状态后重新运行；如需手动整理，可执行 ./release-local.ps1 -CleanupOnly（同样只在确认后删除）。" -ForegroundColor Yellow
}

exit $exitCode
