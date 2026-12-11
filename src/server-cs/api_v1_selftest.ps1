# api_v1_selftest.ps1 —— /api/v1/* 联调自测（C# 版服务端）
# 用法：先启动服务端，然后
#   pwsh -File D:\Backup\XYL\src\server-cs\api_v1_selftest.ps1 [-BaseUrl http://127.0.0.1:7010]
# 依赖 PowerShell 7（-SkipHttpErrorCheck 需要 7.0+），全部用 Invoke-WebRequest 实测。

param([string]$BaseUrl = 'http://127.0.0.1:7010')

$ErrorActionPreference = 'Stop'
$script:fail = 0

function Check($name, $cond, $detail) {
  if ($cond) { Write-Host ("  PASS  " + $name) -ForegroundColor Green }
  else { Write-Host ("  FAIL  " + $name + "  " + $detail) -ForegroundColor Red; $script:fail++ }
}

function Req($method, $path, $body, $token) {
  $h = @{}
  if ($token) { $h['Authorization'] = "Bearer $token" }
  $p = @{
    Uri = ($BaseUrl + $path); Method = $method; Headers = $h
    SkipHttpErrorCheck = $true; TimeoutSec = 120
  }
  if ($null -ne $body -and $body -ne '') {
    $p['Body'] = [Text.Encoding]::UTF8.GetBytes($body)
    $p['ContentType'] = 'application/json; charset=utf-8'
  }
  $r = Invoke-WebRequest @p
  return [pscustomobject]@{ Code = [int]$r.StatusCode; Body = $r.Content; Headers = $r.Headers }
}

function Pick($text, $pattern) {
  $m = [regex]::Match([string]$text, $pattern)
  if ($m.Success) { return $m.Groups[1].Value }
  return ''
}

Write-Host "=== 1. GET /api/v1/health ===" -ForegroundColor Yellow
$r = Req 'GET' '/api/v1/health' $null $null
Write-Host ("  HTTP " + $r.Code + "  " + $r.Body)
Check 'health 200' ($r.Code -eq 200) $r.Code
Check 'ok=true' ($r.Body -match '"ok"\s*:\s*true') $r.Body
Check 'server=xyl' ($r.Body -match '"server"\s*:\s*"xyl"') $r.Body
Check 'version=0.1.0' ($r.Body -match '"version"\s*:\s*"0\.1\.0"') $r.Body
Check 'CORS Allow-Origin' (([string]$r.Headers['Access-Control-Allow-Origin']) -eq '*') $r.Headers['Access-Control-Allow-Origin']
Check 'Content-Length 存在' ($null -ne $r.Headers['Content-Length']) 'missing'
Check 'Connection: close' (([string]$r.Headers['Connection']) -match 'close') $r.Headers['Connection']
Check 'Content-Type 正确' (([string]$r.Headers['Content-Type']) -match 'application/json; charset=utf-8') $r.Headers['Content-Type']

Write-Host "=== 2. POST /api/v1/auth/login（老账号 Steve/pw123，验证 users.json 格式兼容）===" -ForegroundColor Yellow
$r = Req 'POST' '/api/v1/auth/login' '{"username":"Steve","password":"pw123"}' $null
Write-Host ("  HTTP " + $r.Code + "  " + $r.Body)
Check '老账号登录 200' ($r.Code -eq 200) $r.Code
$token = Pick $r.Body '"token"\s*:\s*"([^"]+)"'
$uuid = Pick $r.Body '"uuid"\s*:\s*"([^"]+)"'
Check 'token 为 64 位小写 hex' ($token -match '^[0-9a-f]{64}$') $token
Check 'uuid 为 8-4-4-4-12 小写' ($uuid -match '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$') $uuid
Check 'uuid 与 C++ 版一致(5627dd98-e6be-3c21-b8a8-e92344183641)' ($uuid -eq '5627dd98-e6be-3c21-b8a8-e92344183641') $uuid
Check 'accessToken 同 token' ($r.Body -match ('"accessToken"\s*:\s*"' + [regex]::Escape($token) + '"')) $r.Body
Check 'userType=legacy' ($r.Body -match '"userType"\s*:\s*"legacy"') $r.Body
Write-Host ("  token=" + $token) -ForegroundColor DarkGray

Write-Host "=== 3. GET /api/v1/auth/me ===" -ForegroundColor Yellow
$r = Req 'GET' '/api/v1/auth/me' $null $token
Write-Host ("  HTTP " + $r.Code + "  " + $r.Body)
Check 'me 200' ($r.Code -eq 200) $r.Code
Check 'username=Steve' ($r.Body -match '"username"\s*:\s*"Steve"') $r.Body
Check 'uuid 一致' ($r.Body -match ('"uuid"\s*:\s*"' + [regex]::Escape($uuid) + '"')) $r.Body
Check 'issuedAt 存在' ($r.Body -match '"issuedAt"\s*:\s*\d+') $r.Body
$r = Req 'GET' '/api/v1/auth/me' $null $null
Write-Host ("  无 token -> HTTP " + $r.Code + "  " + $r.Body)
Check '无 token 401' ($r.Code -eq 401) $r.Code
Check 'code=UNAUTHORIZED' ($r.Body -match '"code"\s*:\s*"UNAUTHORIZED"') $r.Body

Write-Host "=== 4. 错误密码 / 参数校验 ===" -ForegroundColor Yellow
$r = Req 'POST' '/api/v1/auth/login' '{"username":"Steve","password":"wrong"}' $null
Write-Host ("  HTTP " + $r.Code + "  " + $r.Body)
Check '错误密码 401' ($r.Code -eq 401) $r.Code
Check 'code=BAD_CREDENTIALS' ($r.Body -match '"code"\s*:\s*"BAD_CREDENTIALS"') $r.Body
$r = Req 'POST' '/api/v1/auth/login' '{bad json' $null
Check '坏 JSON 400' ($r.Code -eq 400) $r.Code
Check 'code=BAD_REQUEST' ($r.Body -match '"code"\s*:\s*"BAD_REQUEST"') $r.Body

Write-Host "=== 5. GET /api/v1/meta/versions ===" -ForegroundColor Yellow
$r = Req 'GET' '/api/v1/meta/versions' $null $null
Write-Host ("  HTTP " + $r.Code + "  正文长度 " + $r.Body.Length)
Check 'versions 200' ($r.Code -eq 200) $r.Code
Check 'ok=true' ($r.Body -match '"ok"\s*:\s*true') $r.Body
Check '含 latest' ($r.Body -match '"latest"') $r.Body
$count = ([regex]::Matches($r.Body, '"id"\s*:\s*"[^"]+"')).Count
Write-Host ("  版本条目数: " + $count)
Check '版本条目数 > 40（未裁剪）' ($count -gt 40) $count
$urls = [regex]::Matches($r.Body, '"url"\s*:\s*"([^"]+)"')
$rewritten = 0; $wrong = 0
foreach ($m in $urls) {
  if ($m.Groups[1].Value.StartsWith('http://127.0.0.1:7010/api/v1/meta/version/')) { $rewritten++ } else { $wrong++ }
}
Write-Host ("  url 已重写 " + $rewritten + " 条，未重写 " + $wrong + " 条")
if ($urls.Count -gt 0) { Write-Host ("  示例: " + $urls[0].Groups[1].Value) }
Check '全部 url 已重写' ($wrong -eq 0 -and $rewritten -gt 40) ("wrong=" + $wrong)
Check '1.20.1 出现在清单中' ($r.Body -match '"id"\s*:\s*"1\.20\.1"') 'not found'
$t0 = Get-Date
$r2 = Req 'GET' '/api/v1/meta/versions' $null $null
$ms = [int]((Get-Date) - $t0).TotalMilliseconds
Write-Host ("  第二次请求耗时 " + $ms + "ms（应命中缓存）")
Check '缓存命中 < 500ms' ($ms -lt 500) $ms

Write-Host "=== 6. GET /api/v1/meta/version/1.20.1 ===" -ForegroundColor Yellow
$r = Req 'GET' '/api/v1/meta/version/1.20.1' $null $null
Write-Host ("  HTTP " + $r.Code + "  正文长度 " + $r.Body.Length)
Check 'version 200' ($r.Code -eq 200) $r.Code
Check 'data.id=1.20.1' ($r.Body -match '"id"\s*:\s*"1\.20\.1"') $r.Body.Substring(0, [Math]::Min(200, $r.Body.Length))
Check '含 mainClass' ($r.Body -match '"mainClass"') 'missing'
Check '含 downloads' ($r.Body -match '"downloads"') 'missing'
Check '含 libraries' ($r.Body -match '"libraries"') 'missing'
Check '含 assetIndex' ($r.Body -match '"assetIndex"') 'missing'
Write-Host ("  mainClass=" + (Pick $r.Body '"mainClass"\s*:\s*"([^"]+)"'))
Write-Host ("  client.size=" + (Pick $r.Body '"client"\s*:\s*\{[^}]*"size"\s*:\s*(\d+)'))
Check 'cache/version_1.20.1.json 已落盘' (Test-Path 'D:\Backup\XYL\build-server-cs\out\cache\version_1.20.1.json') 'missing'

Write-Host "=== 7. GET /api/v1/meta/version/999.999 ===" -ForegroundColor Yellow
$r = Req 'GET' '/api/v1/meta/version/999.999' $null $null
Write-Host ("  HTTP " + $r.Code + "  " + $r.Body)
Check '不存在版本 404' ($r.Code -eq 404) $r.Code
Check 'code=NOT_FOUND' ($r.Body -match '"code"\s*:\s*"NOT_FOUND"') $r.Body

Write-Host "=== 8. logout / 未知路径 / OPTIONS ===" -ForegroundColor Yellow
$r = Req 'POST' '/api/v1/auth/logout' $null $token
Write-Host ("  logout HTTP " + $r.Code + "  " + $r.Body)
Check 'logout 200' ($r.Code -eq 200) $r.Code
Check 'loggedOut=true' ($r.Body -match '"loggedOut"\s*:\s*true') $r.Body
$r = Req 'GET' '/api/v1/auth/me' $null $token
Check '注销后 token 失效 401' ($r.Code -eq 401) $r.Code
$r = Req 'GET' '/api/v1/nope' $null $null
Write-Host ("  未知路径 HTTP " + $r.Code + "  " + $r.Body)
Check '未知路径 404' ($r.Code -eq 404) $r.Code
$r = Req 'OPTIONS' '/api/v1/auth/login' $null $null
Write-Host ("  OPTIONS HTTP " + $r.Code + "  正文长度 " + $r.Body.Length)
Check 'OPTIONS 204' ($r.Code -eq 204) $r.Code
Check 'OPTIONS 无正文' ([string]::IsNullOrEmpty($r.Body)) $r.Body.Length
Check 'OPTIONS 带 CORS' (([string]$r.Headers['Access-Control-Allow-Origin']) -eq '*') $r.Headers['Access-Control-Allow-Origin']

Write-Host "=== 9. users.json 未被破坏（格式仍与 C++ 版兼容）===" -ForegroundColor Yellow
$uf = 'D:\Backup\XYL\build-server-cs\out\users.json'
Check 'users.json 存在' (Test-Path $uf) 'missing'
$txt = Get-Content $uf -Raw
Write-Host ("  " + $txt)
Check 'version=1' ($txt -match '"version"\s*:\s*1') $txt
Check 'Steve.salt 为 32 位 hex' ($txt -match '"salt"\s*:\s*"[0-9a-f]{32}"') $txt
Check 'Steve.hash 为 64 位 hex' ($txt -match '"hash"\s*:\s*"[0-9a-f]{64}"') $txt
Check '无明文密码' (-not ($txt -match 'pw123')) $txt

Write-Host ""
if ($script:fail -eq 0) { Write-Host "全部通过" -ForegroundColor Green; exit 0 }
Write-Host ("失败 " + $script:fail + " 项") -ForegroundColor Red
exit 1
