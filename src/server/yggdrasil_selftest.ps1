# yggdrasil_selftest.ps1 —— Yggdrasil 端点联调自测
# 兼容 Windows PowerShell 2.0+ 与 PowerShell 7（不用 Invoke-WebRequest / ConvertFrom-Json）
# 用法：先启动 xyl_server.exe，然后
#   powershell -NoProfile -ExecutionPolicy Bypass -File D:\Backup\XYL\src\server\yggdrasil_selftest.ps1
# 可选：-BaseUrl http://127.0.0.1:7010

param(
  [string]$BaseUrl = 'http://127.0.0.1:7010'
)

$ErrorActionPreference = 'Stop'
$script:fail = 0

function Show($title, $status, $body) {
  $text = [string]$body
  if ($text.Length -gt 400) { $text = $text.Substring(0, 400) + '...' }
  Write-Host ("[{0}] {1}" -f $status, $title) -ForegroundColor Cyan
  Write-Host ("      " + $text)
}

# 返回 @{ code = <int>; body = <string> }，4xx/5xx 不抛异常
function Call($method, $path, $json) {
  $uri = $BaseUrl + $path
  $req = [System.Net.WebRequest]::Create($uri)
  $req.Method = $method
  $req.Timeout = 15000
  $req.ContentType = 'application/json; charset=utf-8'
  if ($null -ne $json) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $req.ContentLength = $bytes.Length
    $stream = $req.GetRequestStream()
    $stream.Write($bytes, 0, $bytes.Length)
    $stream.Close()
  }
  $resp = $null
  try {
    $resp = $req.GetResponse()
  } catch [System.Net.WebException] {
    $resp = $_.Exception.Response
    if ($null -eq $resp) { throw }
  }
  $code = [int]$resp.StatusCode
  $body = ''
  $rs = $resp.GetResponseStream()
  if ($null -ne $rs) {
    $sr = New-Object System.IO.StreamReader($rs)
    $body = $sr.ReadToEnd()
    $sr.Close()
  }
  $resp.Close()
  return @{ code = $code; body = $body }
}

function Pick($text, $pattern) {
  $m = [regex]::Match([string]$text, $pattern)
  if ($m.Success) { return $m.Groups[1].Value }
  return ''
}

function Check($name, $cond, $detail) {
  if ($cond) {
    Write-Host ("  PASS  " + $name) -ForegroundColor Green
  } else {
    Write-Host ("  FAIL  " + $name + "  " + $detail) -ForegroundColor Red
    $script:fail++
  }
}

Write-Host "=== 1. GET / 元数据 ===" -ForegroundColor Yellow
$r = Call 'GET' '/' $null
Show 'GET /' $r.code $r.body
Check '/ 返回 200' ($r.code -eq 200) ("实际 " + $r.code)
Check '/ 含 meta' ($r.body -match '"meta"') $r.body
Check '/ 含 skinDomains' ($r.body -match '"skinDomains"') $r.body
Check '/ non_email_login=true' ($r.body -match '"feature\.non_email_login"\s*:\s*true') $r.body

Write-Host "=== 2. POST /authserver/authenticate ===" -ForegroundColor Yellow
$r = Call 'POST' '/authserver/authenticate' '{"username":"Steve","password":"pw123","clientToken":"ct-fixed-1","requestUser":true,"agent":{"name":"Minecraft","version":1}}'
Show 'authenticate' $r.code $r.body
Check 'authenticate 200' ($r.code -eq 200) ("实际 " + $r.code)
$token = Pick $r.body '"accessToken"\s*:\s*"([^"]+)"'
$clientToken = Pick $r.body '"clientToken"\s*:\s*"([^"]+)"'
$uuid = Pick $r.body '"selectedProfile"\s*:\s*\{\s*"id"\s*:\s*"([^"]+)"'
Check '含 accessToken' ($token.Length -gt 0) $r.body
Check 'clientToken 原样回传' ($clientToken -eq 'ct-fixed-1') $r.body
Check '含 selectedProfile(name=Steve)' ($r.body -match '"selectedProfile"\s*:\s*\{\s*"id"\s*:"[0-9a-f]{32}"\s*,\s*"name"\s*:\s*"Steve"') $r.body
Check '含 availableProfiles' ($r.body -match '"availableProfiles"') $r.body
Check 'requestUser=true 时含 user' ($r.body -match '"user"\s*:\s*\{') $r.body
Write-Host ("      token=" + $token) -ForegroundColor DarkGray
Write-Host ("      uuid=" + $uuid) -ForegroundColor DarkGray

Write-Host "=== 3. POST /authserver/validate ===" -ForegroundColor Yellow
$r = Call 'POST' '/authserver/validate' ('{"accessToken":"' + $token + '"}')
Show 'validate(valid)' $r.code $r.body
Check 'valid → 204' ($r.code -eq 204) ("实际 " + $r.code)
Check 'valid 无 body' ($r.body.Length -eq 0) $r.body
$r = Call 'POST' '/authserver/validate' '{"accessToken":"deadbeef"}'
Show 'validate(bad)' $r.code $r.body
Check 'bad → 403' ($r.code -eq 403) ("实际 " + $r.code)
Check 'bad → Invalid token.' ($r.body -match 'Invalid token') $r.body

Write-Host "=== 4. POST /authserver/refresh ===" -ForegroundColor Yellow
$r = Call 'POST' '/authserver/refresh' ('{"accessToken":"' + $token + '","clientToken":"ct-fixed-1","requestUser":true}')
Show 'refresh' $r.code $r.body
Check 'refresh 200' ($r.code -eq 200) ("实际 " + $r.code)
$newToken = Pick $r.body '"accessToken"\s*:\s*"([^"]+)"'
Check '换发新 token' ($newToken.Length -gt 0 -and $newToken -ne $token) $r.body
Check 'clientToken 保持不变' ((Pick $r.body '"clientToken"\s*:\s*"([^"]+)"') -eq 'ct-fixed-1') $r.body
Check '不含 availableProfiles' (-not ($r.body -match '"availableProfiles"')) $r.body
$r = Call 'POST' '/authserver/validate' ('{"accessToken":"' + $token + '"}')
Show 'validate(旧 token)' $r.code $r.body
Check '旧 token 已吊销 → 403' ($r.code -eq 403) ("实际 " + $r.code)

Write-Host "=== 5. GET /sessionserver/session/minecraft/profile/{uuid} ===" -ForegroundColor Yellow
$r = Call 'GET' ("/sessionserver/session/minecraft/profile/" + $uuid + "?unsigned=false") $null
Show 'profile(存在)' $r.code $r.body
Check 'profile 200' ($r.code -eq 200) ("实际 " + $r.code)
Check 'id 为无横线 UUID 且与登录一致' ((Pick $r.body '"id"\s*:\s*"([^"]+)"') -eq $uuid) $r.body
Check 'name=Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
Check 'properties 为空数组' ($r.body -match '"properties"\s*:\s*\[\s*\]') $r.body
$r = Call 'GET' '/sessionserver/session/minecraft/profile/00000000000000000000000000000000' $null
Show 'profile(不存在)' $r.code $r.body
Check '不存在 → 204' ($r.code -eq 204) ("实际 " + $r.code)

Write-Host "=== 6. 进服会话 join / hasJoined ===" -ForegroundColor Yellow
$r = Call 'POST' '/sessionserver/session/minecraft/join' ('{"accessToken":"' + $newToken + '","selectedProfile":"' + $uuid + '","serverId":"srv-selftest-1"}')
Show 'join' $r.code $r.body
Check 'join 204' ($r.code -eq 204) ("实际 " + $r.code)
$r = Call 'GET' '/sessionserver/session/minecraft/hasJoined?username=Steve&serverId=srv-selftest-1&ip=127.0.0.1' $null
Show 'hasJoined(命中)' $r.code $r.body
Check 'hasJoined 200' ($r.code -eq 200) ("实际 " + $r.code)
Check 'hasJoined name=Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
$r = Call 'GET' '/sessionserver/session/minecraft/hasJoined?username=Steve&serverId=srv-nope&ip=127.0.0.1' $null
Show 'hasJoined(未命中)' $r.code $r.body
Check '未命中 → 204' ($r.code -eq 204) ("实际 " + $r.code)

Write-Host "=== 7. POST /api/profiles/minecraft ===" -ForegroundColor Yellow
$r = Call 'POST' '/api/profiles/minecraft' '["Steve","Alex","NoSuchUser"]'
Show 'profiles' $r.code $r.body
Check 'profiles 200' ($r.code -eq 200) ("实际 " + $r.code)
Check '含 Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
Check '不返回不存在的名字' (-not ($r.body -match 'NoSuchUser')) $r.body

Write-Host "=== 8. invalidate / signout ===" -ForegroundColor Yellow
$r = Call 'POST' '/authserver/invalidate' ('{"accessToken":"' + $newToken + '"}')
Show 'invalidate' $r.code $r.body
Check 'invalidate 204' ($r.code -eq 204) ("实际 " + $r.code)
$r = Call 'POST' '/authserver/signout' '{"username":"Steve","password":"wrong-pw"}'
Show 'signout(密码错)' $r.code $r.body
Check '密码错 → 403' ($r.code -eq 403) ("实际 " + $r.code)
Check '密码错 → Invalid credentials.' ($r.body -match 'Invalid credentials') $r.body
$r = Call 'POST' '/authserver/signout' '{"username":"Steve","password":"pw123"}'
Show 'signout(正确)' $r.code $r.body
Check 'signout 204' ($r.code -eq 204) ("实际 " + $r.code)

Write-Host ""
if ($script:fail -eq 0) {
  Write-Host "全部通过" -ForegroundColor Green
  exit 0
} else {
  Write-Host ("失败 " + $script:fail + " 项") -ForegroundColor Red
  exit 1
}
