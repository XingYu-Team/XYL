# web_panel_selftest.ps1 —— 内置 Web 面板联调自测
# 前提：服务端已启动，且 server.json 配置了 adminPassword（与 -AdminPassword 一致）
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File D:\Backup\XYL\src\server-cs\web_panel_selftest.ps1
#       -BaseUrl http://127.0.0.1:7010 -AdminPassword adminpw-test

param(
  [string]$BaseUrl = 'http://127.0.0.1:7010',
  [string]$AdminPassword = 'adminpw-test',
  [string]$User = 'Steve',
  [string]$OldPassword = 'pw123',
  [string]$TmpPassword = 'reset-pw-1'
)

$ErrorActionPreference = 'Stop'
$script:fail = 0

function Show($title, $status, $body) {
  $text = [string]$body
  if ($text.Length -gt 200) { $text = $text.Substring(0, 200) + '...' }
  Write-Host ("[{0}] {1}" -f $status, $title) -ForegroundColor Cyan
  Write-Host ("      " + $text)
}

function Call($method, $path, $json, $token) {
  $req = [System.Net.WebRequest]::Create($BaseUrl + $path)
  $req.Method = $method
  $req.Timeout = 20000
  $req.AllowAutoRedirect = $false
  $req.ContentType = 'application/json; charset=utf-8'
  if ($token) { $req.Headers.Add('Authorization', 'Bearer ' + $token) }
  if ($null -ne $json) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $req.ContentLength = $bytes.Length
    $s = $req.GetRequestStream()
    $s.Write($bytes, 0, $bytes.Length)
    $s.Close()
  }
  $resp = $null
  try { $resp = $req.GetResponse() } catch [System.Net.WebException] {
    $resp = $_.Exception.Response
    if ($null -eq $resp) { throw }
  }
  $code = [int]$resp.StatusCode
  $ctype = [string]$resp.ContentType
  $loc = [string]$resp.Headers['Location']
  $ali = [string]$resp.Headers['X-Authlib-Injector-API-Location']
  $body = ''
  $rs = $resp.GetResponseStream()
  if ($null -ne $rs) {
    $sr = New-Object System.IO.StreamReader($rs)
    $body = $sr.ReadToEnd()
    $sr.Close()
  }
  $resp.Close()
  return @{ code = $code; body = $body; ctype = $ctype; location = $loc; ali = $ali }
}

function Pick($text, $pattern) {
  $m = [regex]::Match([string]$text, $pattern)
  if ($m.Success) { return $m.Groups[1].Value }
  return ''
}

function Check($name, $cond, $detail) {
  if ($cond) { Write-Host ("  PASS  " + $name) -ForegroundColor Green }
  else { Write-Host ("  FAIL  " + $name + "  " + $detail) -ForegroundColor Red; $script:fail++ }
}

# ---------------------------------------------------------------- 1) 页面
Write-Host "=== 1. 三个页面（应为 HTML，不是 JSON，且带 ALI 头）===" -ForegroundColor Yellow
foreach ($p in '/auth/login', '/user', '/admin') {
  $r = Call 'GET' $p $null $null
  Show ("GET " + $p + "  ALI=" + $r.ali) $r.code $r.body
  Check ($p + " 200") ($r.code -eq 200) $r.code
  Check ($p + " 是 HTML") ($r.ctype -match 'text/html' -and $r.body -match '<!doctype html') $r.ctype
  Check ($p + " 不含统一信封") (-not ($r.body -match '"ok"\s*:\s*true')) 'unexpected json'
  Check ($p + " 带 ALI 头") ($r.ali -eq '/api/yggdrasil/') ("实际 '" + $r.ali + "'")
}
$r = Call 'GET' '/assets/panel.css' $null $null
Show 'GET /assets/panel.css' $r.code $r.body
Check 'css 200' ($r.code -eq 200) $r.code
Check 'css 是 text/css' ($r.ctype -match 'text/css') $r.ctype

Write-Host "=== 2. 根路径入口页（200 + meta refresh + ALI，不再是 Yggdrasil 元数据）===" -ForegroundColor Yellow
$r = Call 'GET' '/' $null $null
Show ('GET /  ALI=' + $r.ali) $r.code $r.body
Check '根路径 200' ($r.code -eq 200) $r.code
Check '根路径是 HTML' ($r.body -match '<!doctype html') $r.body.Substring(0, [Math]::Min(80, $r.body.Length))
Check '根路径含 meta refresh' ($r.body -match 'http-equiv="refresh"') $r.body
Check '根路径不再返回 Yggdrasil 元数据' (-not ($r.body -match '"skinDomains"')) $r.body
Check '根路径带 ALI 头' ($r.ali -eq '/api/yggdrasil/') ("实际 '" + $r.ali + "'")

Write-Host "=== 2b. /api/yggdrasil/* 的 JSON 响应不应带 ALI 头（避免自指）===" -ForegroundColor Yellow
$r = Call 'GET' '/api/yggdrasil/' $null $null
Show ('GET /api/yggdrasil/  ALI=[' + $r.ali + ']') $r.code $r.body
Check '元数据 200' ($r.code -eq 200) $r.code
Check '元数据是 JSON（含 skinDomains）' ($r.body -match '"skinDomains"') $r.body
Check 'JSON 响应不带 ALI 头' ([string]::IsNullOrEmpty($r.ali)) ("实际 '" + $r.ali + "'")

# ---------------------------------------------------------------- 3) 管理员登录
Write-Host "=== 3. 管理员登录 ===" -ForegroundColor Yellow
$r = Call 'POST' '/api/v1/admin/login' '{"password":"definitely-wrong"}' $null
Show 'admin/login(错密码)' $r.code $r.body
Check '错密码 401' ($r.code -eq 401) $r.code
Check 'code=UNAUTHORIZED' ($r.body -match '"code"\s*:\s*"UNAUTHORIZED"') $r.body

$r = Call 'POST' '/api/v1/admin/login' ('{"password":"' + $AdminPassword + '"}') $null
Show 'admin/login(正确)' $r.code $r.body
Check '正确密码 200' ($r.code -eq 200) $r.code
$adminToken = Pick $r.body '"token"\s*:\s*"([^"]+)"'
Check '拿到管理员 token(64 hex)' ($adminToken -match '^[0-9a-f]{64}$') $adminToken

$r = Call 'GET' '/api/v1/admin/stats' $null $null
Show 'admin/stats(无 token)' $r.code $r.body
Check '无 token 401' ($r.code -eq 401) $r.code

# ---------------------------------------------------------------- 4) stats / users
Write-Host "=== 4. 管理台统计与用户列表 ===" -ForegroundColor Yellow
$r = Call 'GET' '/api/v1/admin/stats' $null $adminToken
Show 'admin/stats' $r.code $r.body
Check 'stats 200' ($r.code -eq 200) $r.code
foreach ($f in 'users', 'activeTokens', 'versionsCached', 'bind', 'port') {
  Check ('stats 含 ' + $f) ($r.body -match ('"' + $f + '"\s*:')) $r.body
}

$r = Call 'GET' '/api/v1/admin/users' $null $adminToken
Show 'admin/users' $r.code $r.body
Check 'users 200' ($r.code -eq 200) $r.code
Check 'users 是数组' ($r.body -match '"ok"\s*:\s*true\s*,\s*"data"\s*:\s*\[') $r.body
Check ('含用户 ' + $User) ($r.body -match ('"username"\s*:\s*"' + $User + '"')) $r.body
Check '条目含 uuid/createdAt/iconline' (($r.body -match '"uuid"\s*:') -and ($r.body -match '"createdAt"\s*:') -and ($r.body -match '"iconline"\s*:')) $r.body

# ---------------------------------------------------------------- 5) 管理员重置密码
Write-Host "=== 5. 管理员重置密码 → 新密码可登录 ===" -ForegroundColor Yellow
$r = Call 'POST' '/api/v1/admin/reset' ('{"username":"' + $User + '","newPassword":"' + $TmpPassword + '"}') $adminToken
Show 'admin/reset' $r.code $r.body
Check 'reset 200' ($r.code -eq 200) $r.code
Check 'reset ok=true' ($r.body -match '"reset"\s*:\s*true') $r.body

$r = Call 'POST' '/api/v1/auth/login' ('{"username":"' + $User + '","password":"' + $OldPassword + '"}') $null
Show 'auth/login(旧密码，应失败)' $r.code $r.body
Check '旧密码已失效 401' ($r.code -eq 401) $r.code
Check 'code=BAD_CREDENTIALS' ($r.body -match '"code"\s*:\s*"BAD_CREDENTIALS"') $r.body

$r = Call 'POST' '/api/v1/auth/login' ('{"username":"' + $User + '","password":"' + $TmpPassword + '"}') $null
Show 'auth/login(新密码)' $r.code $r.body
Check '新密码可登录 200' ($r.code -eq 200) $r.code
$userToken = Pick $r.body '"token"\s*:\s*"([^"]+)"'
Check '拿到用户 token' ($userToken.Length -eq 64) $userToken

# ---------------------------------------------------------------- 6) 用户自助改密
Write-Host "=== 6. 用户自助改密 → 旧 token 失效 ===" -ForegroundColor Yellow
$r = Call 'POST' '/api/v1/user/password' ('{"oldPassword":"wrong-old","newPassword":"' + $OldPassword + '"}') $userToken
Show 'user/password(旧密码错)' $r.code $r.body
Check '旧密码错 401' ($r.code -eq 401) $r.code

$r = Call 'POST' '/api/v1/user/password' ('{"oldPassword":"' + $TmpPassword + '","newPassword":"' + $OldPassword + '"}') $userToken
Show 'user/password(正确，改回原密码)' $r.code $r.body
Check '改密 200' ($r.code -eq 200) $r.code
Check 'changed=true' ($r.body -match '"changed"\s*:\s*true') $r.body

$r = Call 'GET' '/api/v1/auth/me' $null $userToken
Show 'auth/me(改密前的旧 token)' $r.code $r.body
Check '旧 token 已失效 401' ($r.code -eq 401) $r.code

$r = Call 'POST' '/api/v1/auth/login' ('{"username":"' + $User + '","password":"' + $OldPassword + '"}') $null
Show 'auth/login(改回后的密码)' $r.code $r.body
Check '改回后的密码可登录 200' ($r.code -eq 200) $r.code
$token2 = Pick $r.body '"token"\s*:\s*"([^"]+)"'

# ---------------------------------------------------------------- 7) 踢下线
Write-Host "=== 7. 管理员踢下线 ===" -ForegroundColor Yellow
$r = Call 'POST' '/api/v1/admin/kick' ('{"username":"' + $User + '"}') $adminToken
Show 'admin/kick' $r.code $r.body
Check 'kick 200' ($r.code -eq 200) $r.code
Check 'kicked=true' ($r.body -match '"kicked"\s*:\s*true') $r.body
$r = Call 'GET' '/api/v1/auth/me' $null $token2
Show 'auth/me(踢下线之后)' $r.code $r.body
Check '被踢后 token 失效 401' ($r.code -eq 401) $r.code

# ---------------------------------------------------------------- 8) 越权与校验
Write-Host "=== 8. 越权与参数校验 ===" -ForegroundColor Yellow
$r = Call 'GET' '/api/v1/admin/users' $null 'deadbeefdeadbeef'
Show 'admin/users(伪造 token)' $r.code $r.body
Check '伪造 token 401' ($r.code -eq 401) $r.code

$r = Call 'POST' '/api/v1/admin/reset' ('{"username":"' + $User + '","newPassword":"' + ('x' * 65) + '"}') $adminToken
Show 'admin/reset(新密码超 64 位)' $r.code $r.body
Check '超长新密码 400' ($r.code -eq 400) $r.code

$r = Call 'POST' '/api/v1/admin/reset' '{"username":"NoSuchUser","newPassword":"pw1"}' $adminToken
Show 'admin/reset(用户不存在)' $r.code $r.body
Check '不存在用户 404' ($r.code -eq 404) $r.code

$r = Call 'POST' '/api/v1/user/password' '{"oldPassword":"a","newPassword":"b"}' $null
Show 'user/password(无 token)' $r.code $r.body
Check '无 token 401' ($r.code -eq 401) $r.code

Write-Host ""
if ($script:fail -eq 0) { Write-Host "全部通过" -ForegroundColor Green; exit 0 }
Write-Host ("失败 " + $script:fail + " 项") -ForegroundColor Red
exit 1
