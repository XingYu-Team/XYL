# package-server.ps1 — XYL Server 发布打包 + A4 产物扫描（06 §4；Windows PowerShell 2.0 兼容）
# 用法：package-server.cmd [版本] [--dry-run]（默认版本 0.2.0；--dry-run 只做 staging + 扫描）
# 流程：build/out 按白名单复制到 staging -> 黑名单/口令/凭据扫描 -> 9 包 manifest.sha256 校验
#       -> 内嵌 .NET 4.5 ZipFile 助手打包 -> 生成 <zip> 与 <zip>.sha256；新包校验通过后才删旧包。
param(
    [string]$Version = "0.2.0",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$script:Errors = New-Object System.Collections.ArrayList
$script:Warnings = New-Object System.Collections.ArrayList
$script:Latin1 = [System.Text.Encoding]::GetEncoding(28591)

function Add-Err {
    param([string]$Message)
    [void]$script:Errors.Add($Message)
    Write-Host ("[x] " + $Message) -ForegroundColor Red
}
function Add-Warn {
    param([string]$Message)
    [void]$script:Warnings.Add($Message)
    Write-Host ("[!] " + $Message) -ForegroundColor Yellow
}
function Add-Info {
    param([string]$Message)
    Write-Host ("[*] " + $Message)
}
function Get-Sha256Hex {
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [System.IO.File]::OpenRead($Path)
    try { $bytes = $sha.ComputeHash($fs) } finally { $fs.Close(); $sha.Clear() }
    $sb = New-Object System.Text.StringBuilder
    foreach ($b in $bytes) { [void]$sb.Append($b.ToString("x2")) }
    return $sb.ToString()
}
function Copy-Tree {
    param([string]$Src, [string]$Dst)
    if (-not [System.IO.Directory]::Exists($Dst)) { [void][System.IO.Directory]::CreateDirectory($Dst) }
    foreach ($f in [System.IO.Directory]::GetFiles($Src)) {
        [System.IO.File]::Copy($f, [System.IO.Path]::Combine($Dst, [System.IO.Path]::GetFileName($f)), $true)
    }
    foreach ($d in [System.IO.Directory]::GetDirectories($Src)) {
        Copy-Tree $d ([System.IO.Path]::Combine($Dst, [System.IO.Path]::GetFileName($d)))
    }
}
function Get-RelPath {
    param([string]$Base, [string]$Path)
    $b = $Base.TrimEnd('\') + '\'
    if ($Path.Length -ge $b.Length -and $Path.Substring(0, $b.Length).ToLowerInvariant() -eq $b.ToLowerInvariant()) {
        return $Path.Substring($b.Length).Replace('\', '/')
    }
    return $Path.Replace('\', '/')
}
function Test-MatchAny {
    param([string]$Text, [string[]]$Patterns)
    foreach ($p in $Patterns) { if ($Text -match $p) { return $true } }
    return $false
}

# ---------------- 参数与路径 ----------------
if ($Version -notmatch '^[0-9A-Za-z][0-9A-Za-z._-]*$') {
    Add-Err ("版本号非法: " + $Version + "（只允许字母/数字/点/下划线/连字符）")
    exit 1
}
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root "build\out"
$pkgRoot = Join-Path $root "build\package"
$pkgName = "XYL-Server-v" + $Version
$staging = Join-Path $pkgRoot $pkgName
$zipPath = Join-Path $pkgRoot ($pkgName + ".zip")
$zipTmp = Join-Path $pkgRoot ($pkgName + ".zip.new")
$shaPath = $zipPath + ".sha256"
$shaTmp = $shaPath + ".new"
$toolsDir = Join-Path $pkgRoot ".tools"
$zipToolExe = Join-Path $toolsDir "ziptool.exe"
$zipToolCs = Join-Path $toolsDir "ziptool.cs"

if ($DryRun) { Add-Info ("mode=dry-run  version=" + $Version) } else { Add-Info ("mode=package  version=" + $Version) }

# ---------------- 分类规则（06 §4 白名单/黑名单 + A4） ----------------
$blacklistDirSegments = @("backups", "trash", "cache", "skins", ".minecraft", "XYLData", "testdata")
$blacklistFileRegex = @(
    '^server\.json$', '^admin\.password$', '^users\.json$', '^skins\.json$', '^plugins-state\.json$',
    '^ratelimit\.json$', '^audit\.jsonl(\..*)?$', '^.*\.log$',
    '^.*\.pfx$', '^.*\.pem$', '^.*\.key$', '^.*\.p12$', '^.*\.crt$', '^.*\.cer$',
    '^.*\.corrupt-.*$', '^.*\.tmp$', '^.*\.bak$',
    '^\.env(\..*)?$', '^.*\.env$',
    '^.*credential.*$', '^.*ghp.*$', '^.*token.*\.txt$', '^.*secret.*$'
)
$nonReleaseFileRegex = @('^.*\.pdb$')
$allowFileRegex = @(
    '^xyl_server\.exe$', '^createdump\.exe$', '^.*\.dll$',
    '^xyl_server\.deps\.json$', '^xyl_server\.runtimeconfig\.json$',
    '^server\.example\.json$', '^LICENSE$', '^README$'
)
$allowDirs = @("wwwroot", "plugins")

$requiredTop = @("xyl_server.exe", "xyl_server.runtimeconfig.json", "xyl_server.deps.json", "server.example.json", "LICENSE", "README", "wwwroot", "plugins")
$requiredDlls = @("XingYu.SDK.dll", "XingYu.Core.SDK.dll", "XingYu.Web.Server.Core.dll", "XingYu.Web.Server.dll", "XingYu.Plugin.System.dll", "XingYu.Command.System.dll", "XingYu.Console.dll", "XingYu.Down.mgr.dll", "XingYu.Task.System.dll")
$expectedPlugins = @("platform", "panelcore", "feat.admin", "feat.security", "feat.data", "feat.content", "feat.observe", "feat.ops", "feat.tools")

$credRegexes = @(
    'ghp_[A-Za-z0-9]{20,}',
    'github_pat_[A-Za-z0-9_]{20,}',
    'AKIA[0-9A-Z]{16}',
    'sk-[A-Za-z0-9]{20,}',
    'xox[abprs]-[A-Za-z0-9-]{10,}',
    '-----BEGIN [A-Z ]*PRIVATE KEY-----',
    '"(adminPassword|certPassword|password|passwd|secret|client_secret|api[_-]?key|access[_-]?token)"\s*:\s*"[^"]+"',
    'bearer\s+[A-Za-z0-9_\-\.]{20,}'
)
$textExtRegex = '\.(json|md|html|htm|js|css|txt|xml|config)$'
$binaryLiteralAllowed = @("xyl_server.dll", "plugins/feat.security/Main.dll")

# ---------------- 源目录检查 ----------------
if (-not [System.IO.Directory]::Exists($src)) {
    Add-Err ("build/out 不存在，请先运行 build-server.cmd：" + $src)
    exit 1
}
$missing = New-Object System.Collections.ArrayList
foreach ($n in $requiredTop) {
    if (-not (Test-Path -LiteralPath (Join-Path $src $n))) { [void]$missing.Add($n) }
}
foreach ($n in $requiredDlls) {
    if (-not (Test-Path -LiteralPath (Join-Path $src $n))) { [void]$missing.Add($n) }
}
if ($missing.Count -gt 0) {
    Add-Err ("build/out 缺少必需项: " + ($missing -join ", ") + "；请先运行 build-server.cmd clean")
    exit 1
}

# ---------------- staging：只按白名单复制 ----------------
if ([System.IO.Directory]::Exists($staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
[void][System.IO.Directory]::CreateDirectory($staging)
if ([System.IO.File]::Exists($zipTmp)) { [System.IO.File]::Delete($zipTmp) }
if ([System.IO.File]::Exists($shaTmp)) { [System.IO.File]::Delete($shaTmp) }

$skipped = New-Object System.Collections.ArrayList
$copied = 0
foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($src)) {
    $name = [System.IO.Path]::GetFileName($entry)
    $isDir = [System.IO.Directory]::Exists($entry)
    $isBlack = $false
    if ($isDir) {
        foreach ($seg in $blacklistDirSegments) { if ($name.Equals($seg, [System.StringComparison]::OrdinalIgnoreCase)) { $isBlack = $true } }
    } else {
        if (Test-MatchAny $name $blacklistFileRegex) { $isBlack = $true }
    }
    if ($isBlack) { [void]$skipped.Add($name + " [blacklist]"); continue }
    if (-not $isDir) {
        if (Test-MatchAny $name $nonReleaseFileRegex) { [void]$skipped.Add($name + " [non-release]"); continue }
    }
    if ($isDir) {
        if ($allowDirs -notcontains $name) { Add-Err ("build/out 存在未分类目录（白名单外）：" + $name); continue }
        Copy-Tree $entry (Join-Path $staging $name)
        $copied++
    } else {
        if (-not (Test-MatchAny $name $allowFileRegex)) { Add-Err ("build/out 存在未分类文件（白名单外）：" + $name); continue }
        [System.IO.File]::Copy($entry, (Join-Path $staging $name), $true)
        $copied++
    }
}
Add-Info ("staging: copied " + $copied + " top-level entries from build/out")
if ($skipped.Count -gt 0) { Add-Info ("build/out skipped (not packaged): " + ($skipped -join "; ")) }
if ($script:Errors.Count -gt 0) {
    Write-Host "[x] 存在未分类项/复制错误，终止（未生成 zip）。" -ForegroundColor Red
    exit 1
}

# ---------------- staging 结构校验 ----------------
foreach ($n in $requiredTop) {
    if (-not (Test-Path -LiteralPath (Join-Path $staging $n))) { Add-Err ("staging 缺少必需项：" + $n) }
}
foreach ($n in $requiredDlls) {
    if (-not (Test-Path -LiteralPath (Join-Path $staging $n))) { Add-Err ("staging 缺少框架 dll：" + $n) }
}

# 9 个插件包：目录/清单/sha256（A4 门禁）
$pluginsDir = Join-Path $staging "plugins"
if (Test-Path -LiteralPath $pluginsDir) {
    $actualPlugins = @()
    foreach ($d in [System.IO.Directory]::GetDirectories($pluginsDir)) { $actualPlugins += [System.IO.Path]::GetFileName($d) }
    foreach ($p in $expectedPlugins) {
        if ($actualPlugins -notcontains $p) { Add-Err ("缺少插件包：" + $p) }
    }
    foreach ($a in $actualPlugins) {
        if ($expectedPlugins -notcontains $a) { Add-Err ("plugins/ 下出现预期外目录：" + $a) }
    }
    foreach ($p in $expectedPlugins) {
        $dir = Join-Path $pluginsDir $p
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        $main = Join-Path $dir "Main.dll"
        $man = Join-Path $dir "manifest.json"
        if (-not (Test-Path -LiteralPath $main)) { Add-Err ("插件 " + $p + " 缺少 Main.dll"); continue }
        if (-not (Test-Path -LiteralPath $man)) { Add-Err ("插件 " + $p + " 缺少 manifest.json"); continue }
        if (Test-Path -LiteralPath (Join-Path $dir "XingYu.SDK.dll")) { Add-Err ("插件 " + $p + " 目录不应携带 XingYu.SDK.dll（应来自宿主默认 ALC）") }
        $mt = [System.IO.File]::ReadAllText($man, [System.Text.Encoding]::UTF8)
        $mid = ""; $msha = ""; $mentry = ""; $mver = ""
        if ($mt -match '"id"\s*:\s*"([^"]*)"') { $mid = $Matches[1] }
        if ($mt -match '"sha256"\s*:\s*"([^"]*)"') { $msha = $Matches[1] }
        if ($mt -match '"entry"\s*:\s*"([^"]*)"') { $mentry = $Matches[1] }
        if ($mt -match '"version"\s*:\s*"([^"]*)"') { $mver = $Matches[1] }
        if ($mid -ne $p) { Add-Err ("插件 " + $p + " manifest.id=" + $mid + " 与目录名不一致") }
        if ($mentry.Length -eq 0) { Add-Err ("插件 " + $p + " manifest.entry 为空") }
        if ($mver.Length -eq 0) { Add-Err ("插件 " + $p + " manifest.version 为空") }
        if ($msha -notmatch '^[0-9a-f]{64}$') {
            Add-Err ("插件 " + $p + " manifest.sha256 非 64 位小写 hex：" + $msha)
            continue
        }
        $actualSha = Get-Sha256Hex $main
        if ($msha -ne $actualSha) {
            Add-Err ("插件 " + $p + " manifest.sha256 与 Main.dll 不符（manifest=" + $msha + " 实际=" + $actualSha + "）")
        } else {
            Add-Info ("plugin OK: " + $p + " v" + $mver + " Main.dll=" + (Get-Item -LiteralPath $main).Length + "B sha256=" + $actualSha.Substring(0, 12) + "...")
        }
    }
}

# ---------------- A4 扫描：文件名/目录段 ----------------
$allFiles = @([System.IO.Directory]::GetFiles($staging, "*", [System.IO.SearchOption]::AllDirectories))
$allDirs = @([System.IO.Directory]::GetDirectories($staging, "*", [System.IO.SearchOption]::AllDirectories))
foreach ($d in $allDirs) {
    $rel = Get-RelPath $staging $d
    foreach ($seg in $rel.Split('/')) {
        foreach ($bseg in $blacklistDirSegments) {
            if ($seg.Equals($bseg, [System.StringComparison]::OrdinalIgnoreCase)) { Add-Err ("A4: staging 出现黑名单目录段 '" + $bseg + "'：" + $rel) }
        }
    }
}
foreach ($f in $allFiles) {
    $rel = Get-RelPath $staging $f
    $name = [System.IO.Path]::GetFileName($f)
    if (Test-MatchAny $name $blacklistFileRegex) { Add-Err ("A4: staging 出现黑名单文件：" + $rel) }
    if (Test-MatchAny $name $nonReleaseFileRegex) { Add-Err ("A4: staging 出现非发布文件：" + $rel) }
    foreach ($seg in $rel.Split('/')) {
        foreach ($bseg in $blacklistDirSegments) {
            if ($seg.Equals($bseg, [System.StringComparison]::OrdinalIgnoreCase)) { Add-Err ("A4: staging 路径含黑名单目录段 '" + $bseg + "'：" + $rel) }
        }
    }
}

# ---------------- A4 扫描：文本资产旧口令 + 凭据；二进制旧口令字面量 ----------------
$needleAscii = "adminpw-test"
$needleUtf16 = $script:Latin1.GetString([System.Text.Encoding]::Unicode.GetBytes("adminpw-test"))
$textScanned = 0
$binaryScanned = 0
foreach ($f in $allFiles) {
    $rel = Get-RelPath $staging $f
    $name = [System.IO.Path]::GetFileName($f)
    $isText = ($name -ieq "README") -or ($name -ieq "LICENSE") -or ($name -match $textExtRegex)
    if ($isText) {
        $textScanned++
        $text = [System.IO.File]::ReadAllText($f, [System.Text.Encoding]::UTF8)
        if ($text.IndexOf($needleAscii, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Add-Err ("A4: 文本资产含旧出厂口令字面量 adminpw-test：" + $rel)
        }
        foreach ($cra in $credRegexes) {
            if ([regex]::IsMatch($text, $cra, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
                Add-Err ("A4: 文本资产命中凭据模式 /" + $cra + "/：" + $rel)
            }
        }
    } else {
        $binaryScanned++
        $latin = $script:Latin1.GetString([System.IO.File]::ReadAllBytes($f))
        $hitAscii = $latin.IndexOf($needleAscii, [System.StringComparison]::Ordinal) -ge 0
        $hitUtf16 = $latin.IndexOf($needleUtf16, [System.StringComparison]::Ordinal) -ge 0
        if ($hitAscii -or $hitUtf16) {
            if ($binaryLiteralAllowed -contains $rel) {
                Add-Info ("A4: " + $rel + " 含旧口令字面量（仅用于检测旧配置并 WARN，06 §6-2；已知例外，放行）")
            } else {
                Add-Err ("A4: 二进制文件含旧出厂口令字面量 adminpw-test：" + $rel)
            }
        }
    }
}
Add-Info ("A4 scan: " + $textScanned + " text assets (literal + credential patterns), " + $binaryScanned + " binaries (literal bytes)")

$totalBytes = 0
foreach ($f in $allFiles) { $totalBytes += (Get-Item -LiteralPath $f).Length }
Add-Info ("staging: " + $allFiles.Count + " files, " + [Math]::Round($totalBytes / 1MB, 2) + " MB")

if ($script:Errors.Count -gt 0) {
    Write-Host ("[x] A4/校验失败：共 " + $script:Errors.Count + " 项；未生成/未替换 zip。") -ForegroundColor Red
    exit 1
}

if ($DryRun) {
    Write-Host "[+] DRY-RUN OK：staging 与扫描全部通过；未生成 zip、未改动已有 zip。" -ForegroundColor Green
    Write-Host ("    staging: " + $staging)
    exit 0
}

# ---------------- zip 助手（.NET Framework 4.5 ZipFile；内嵌源码，csc 编译） ----------------
$windir = $env:WINDIR
if ([string]::IsNullOrEmpty($windir)) { $windir = "C:\Windows" }
$csc = $null
$fwDir = $null
foreach ($cand in @((Join-Path $windir "Microsoft.NET\Framework64\v4.0.30319\csc.exe"), (Join-Path $windir "Microsoft.NET\Framework\v4.0.30319\csc.exe"))) {
    if ([System.IO.File]::Exists($cand)) { $csc = $cand; $fwDir = Split-Path -Parent $cand; break }
}
if ($null -eq $csc) {
    Add-Err "找不到 .NET Framework 4.x 的 csc.exe（打包需要 System.IO.Compression.ZipFile）"
    exit 1
}
if (-not [System.IO.Directory]::Exists($toolsDir)) { [void][System.IO.Directory]::CreateDirectory($toolsDir) }
$zipToolSrc = @'
using System;
using System.IO;
using System.IO.Compression;
class ZipTool
{
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 3 && args[0] == "zip")
            {
                string src = Path.GetFullPath(args[1]);
                string zip = Path.GetFullPath(args[2]);
                if (File.Exists(zip)) File.Delete(zip);
                ZipFile.CreateFromDirectory(src, zip, CompressionLevel.Optimal, false);
                return 0;
            }
            if (args.Length == 2 && args[0] == "info")
            {
                using (ZipArchive a = ZipFile.OpenRead(Path.GetFullPath(args[1])))
                {
                    long total = 0; int n = 0;
                    foreach (ZipArchiveEntry e in a.Entries) { n++; total += e.Length; }
                    Console.WriteLine(n + " entries, " + total + " bytes uncompressed");
                }
                return 0;
            }
            Console.Error.WriteLine("usage: ziptool zip <dir> <zip> | ziptool info <zip>");
            return 2;
        }
        catch (Exception ex) { Console.Error.WriteLine("ziptool error: " + ex.Message); return 1; }
    }
}
'@
[System.IO.File]::WriteAllText($zipToolCs, $zipToolSrc, [System.Text.Encoding]::ASCII)
$cscArgs = @("/nologo", "/optimize+", ("/r:" + (Join-Path $fwDir "System.IO.Compression.FileSystem.dll")), ("/r:" + (Join-Path $fwDir "System.IO.Compression.dll")), ("/out:" + $zipToolExe), $zipToolCs)
Add-Info "compiling zip helper ..."
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { Add-Err ("ziptool 编译失败（csc 退出码 " + $LASTEXITCODE + "）"); exit 1 }

if ([System.IO.File]::Exists($zipTmp)) { [System.IO.File]::Delete($zipTmp) }
& $zipToolExe "zip" $staging $zipTmp
if ($LASTEXITCODE -ne 0) { Add-Err ("ziptool zip 失败（退出码 " + $LASTEXITCODE + "）"); exit 1 }
$infoText = [string](& $zipToolExe "info" $zipTmp)
if ($LASTEXITCODE -ne 0) { Add-Err "ziptool info 失败"; exit 1 }
$zipEntries = -1
if ($infoText -match '^(\d+) entries') { $zipEntries = [int]$Matches[1] }
if ($zipEntries -ne $allFiles.Count) {
    Add-Err ("zip 条目数 " + $zipEntries + " != staging 文件数 " + $allFiles.Count)
    exit 1
}

$zipSha = Get-Sha256Hex $zipTmp
$zipSize = (Get-Item -LiteralPath $zipTmp).Length
$sidecarText = $zipSha + "  " + $pkgName + ".zip" + [Environment]::NewLine
[System.IO.File]::WriteAllText($shaTmp, $sidecarText, [System.Text.Encoding]::ASCII)

# 先备新包（.new 已生成并校验）再删旧包，最后就位
if ([System.IO.File]::Exists($zipPath)) {
    Add-Info ("old package removed after new package was verified: " + $zipPath)
    [System.IO.File]::Delete($zipPath)
}
if ([System.IO.File]::Exists($shaPath)) { [System.IO.File]::Delete($shaPath) }
[System.IO.File]::Move($zipTmp, $zipPath)
[System.IO.File]::Move($shaTmp, $shaPath)

Write-Host ("[+] package OK: " + $zipPath) -ForegroundColor Green
Write-Host ("    size   : " + $zipSize + " bytes (" + [Math]::Round($zipSize / 1MB, 2) + " MB), entries=" + $zipEntries)
Write-Host ("    sha256 : " + $zipSha)
Write-Host ("    sidecar: " + $shaPath + " (format: <sha256>  <zip name>)")
exit 0
