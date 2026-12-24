# yggdrasil_selftest.ps1 —— Yggdrasil 端点联调自测（前缀已迁移到 /api/yggdrasil）
# 兼容 Windows PowerShell 2.0+ 与 PowerShell 7（不用 Invoke-WebRequest / ConvertFrom-Json）
# 用法：先启动 xyl_server.exe，然后
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\yggdrasil_selftest.ps1
# 可选：-BaseUrl http://127.0.0.1:7010
# HTTPS + 自签证书（tests/README.md 的推荐门禁配置）时加 -AllowSelfSigned：
#   pwsh -File tests\yggdrasil_selftest.ps1 -BaseUrl https://127.0.0.1:17011 -AllowSelfSigned
#   （仅把传输层换成 Invoke-WebRequest -SkipCertificateCheck；断言不变，需 PowerShell 7+）
# 来源：旧 src/server-cs/yggdrasil_selftest.ps1 的副本（断言未改；仅注释与 -AllowSelfSigned 传输开关）

param(
  [string]$BaseUrl = 'http://127.0.0.1:7010',
  [switch]$AllowSelfSigned
)

$ErrorActionPreference = 'Stop'
$script:fail = 0
$script:P = '/api/yggdrasil'

function Show($title, $status, $body) {
  $text = [string]$body
  if ($text.Length -gt 400) { $text = $text.Substring(0, 400) + '...' }
  Write-Host ("[{0}] {1}" -f $status, $title) -ForegroundColor Cyan
  Write-Host ("      " + $text)
}

# 返回 @{ code = <int>; body = <string> }，4xx/5xx 不抛异常
function Call($method, $path, $json) {
  $uri = $BaseUrl + $path
  # 测试专用传输层开关：HTTPS 自签证书（R2-46）。断言不变，仅容忍本机自签证书。
  if ($AllowSelfSigned -and $uri.StartsWith('https://', [System.StringComparison]::OrdinalIgnoreCase)) {
    $p = @{ Uri = $uri; Method = $method; SkipCertificateCheck = $true; UseBasicParsing = $true; TimeoutSec = 15; ErrorAction = 'Stop' }
    if ($null -ne $json) {
      $p['ContentType'] = 'application/json; charset=utf-8'
      $p['Body'] = [Text.Encoding]::UTF8.GetBytes($json)
    }
    try {
      $r = Invoke-WebRequest @p
      return @{ code = [int]$r.StatusCode; body = [string]$r.Content }
    } catch {
      $resp = $_.Exception.Response
      if ($null -eq $resp) { throw }
      $code = [int]$resp.StatusCode.value__
      $body = ''
      if ($null -ne $_.ErrorDetails -and $null -ne $_.ErrorDetails.Message) { $body = [string]$_.ErrorDetails.Message }
      return @{ code = $code; body = $body }
    }
  }
  $req = [System.Net.WebRequest]::Create($uri)
  $req.Method = $method
  $req.Timeout = 15000
  $req.AllowAutoRedirect = $false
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

Write-Host "=== 0. 路由迁移检查：/ 不再提供元数据，两种 yggdrasil 写法都要有元数据 ===" -ForegroundColor Yellow
$r = Call 'GET' '/' $null
Show 'GET / (旧路径，应已不是元数据)' $r.code $r.body
Check 'GET / 不再返回 Yggdrasil 元数据' (-not ($r.body -match '"skinDomains"')) $r.body
$r = Call 'GET' ($P + '/') $null
Show 'GET /api/yggdrasil/' $r.code $r.body
Check '带尾斜杠返回元数据' ($r.code -eq 200 -and $r.body -match '"skinDomains"') $r.body
$rNoSlash = Call 'GET' $P $null
Show 'GET /api/yggdrasil (无尾斜杠)' $rNoSlash.code $rNoSlash.body
Check '无尾斜杠同样返回元数据' ($rNoSlash.code -eq 200 -and $rNoSlash.body -match '"skinDomains"') $rNoSlash.body

Write-Host "=== 1. GET /api/yggdrasil/ 元数据 ===" -ForegroundColor Yellow
$r = Call 'GET' ($P + '/') $null
Show 'GET /api/yggdrasil/' $r.code $r.body
Check '元数据 200' ($r.code -eq 200) ("实际 " + $r.code)
Check '含 meta' ($r.body -match '"meta"') $r.body
Check '含 skinDomains' ($r.body -match '"skinDomains"') $r.body
Check 'non_email_login=true' ($r.body -match '"feature\.non_email_login"\s*:\s*true') $r.body

Write-Host "=== 2. POST /api/yggdrasil/authserver/authenticate ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/authserver/authenticate') '{"username":"Steve","password":"pw123","clientToken":"ct-fixed-1","requestUser":true,"agent":{"name":"Minecraft","version":1}}'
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

Write-Host "=== 3. POST /api/yggdrasil/authserver/validate ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/authserver/validate') ('{"accessToken":"' + $token + '"}')
Show 'validate(valid)' $r.code $r.body
Check 'valid → 204' ($r.code -eq 204) ("实际 " + $r.code)
Check 'valid 无 body' ($r.body.Length -eq 0) $r.body
$r = Call 'POST' ($P + '/authserver/validate') '{"accessToken":"deadbeef"}'
Show 'validate(bad)' $r.code $r.body
Check 'bad → 403' ($r.code -eq 403) ("实际 " + $r.code)
Check 'bad → Invalid token.' ($r.body -match 'Invalid token') $r.body

Write-Host "=== 4. POST /api/yggdrasil/authserver/refresh ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/authserver/refresh') ('{"accessToken":"' + $token + '","clientToken":"ct-fixed-1","requestUser":true}')
Show 'refresh' $r.code $r.body
Check 'refresh 200' ($r.code -eq 200) ("实际 " + $r.code)
$newToken = Pick $r.body '"accessToken"\s*:\s*"([^"]+)"'
Check '换发新 token' ($newToken.Length -gt 0 -and $newToken -ne $token) $r.body
Check 'clientToken 保持不变' ((Pick $r.body '"clientToken"\s*:\s*"([^"]+)"') -eq 'ct-fixed-1') $r.body
Check '不含 availableProfiles' (-not ($r.body -match '"availableProfiles"')) $r.body
$r = Call 'POST' ($P + '/authserver/validate') ('{"accessToken":"' + $token + '"}')
Show 'validate(旧 token)' $r.code $r.body
Check '旧 token 已吊销 → 403' ($r.code -eq 403) ("实际 " + $r.code)

Write-Host "=== 5. GET /api/yggdrasil/sessionserver/session/minecraft/profile/{uuid} ===" -ForegroundColor Yellow
$r = Call 'GET' ($P + '/sessionserver/session/minecraft/profile/' + $uuid + '?unsigned=false') $null
Show 'profile(存在)' $r.code $r.body
Check 'profile 200' ($r.code -eq 200) ("实际 " + $r.code)
Check 'id 为无横线 UUID 且与登录一致' ((Pick $r.body '"id"\s*:\s*"([^"]+)"') -eq $uuid) $r.body
Check 'name=Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
Check 'properties 为空数组' ($r.body -match '"properties"\s*:\s*\[\s*\]') $r.body
$r = Call 'GET' ($P + '/sessionserver/session/minecraft/profile/00000000000000000000000000000000') $null
Show 'profile(不存在)' $r.code $r.body
Check '不存在 → 204' ($r.code -eq 204) ("实际 " + $r.code)

Write-Host "=== 6. 进服会话 join / hasJoined ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/sessionserver/session/minecraft/join') ('{"accessToken":"' + $newToken + '","selectedProfile":"' + $uuid + '","serverId":"srv-selftest-1"}')
Show 'join' $r.code $r.body
Check 'join 204' ($r.code -eq 204) ("实际 " + $r.code)
$r = Call 'GET' ($P + '/sessionserver/session/minecraft/hasJoined?username=Steve&serverId=srv-selftest-1&ip=127.0.0.1') $null
Show 'hasJoined(命中)' $r.code $r.body
Check 'hasJoined 200' ($r.code -eq 200) ("实际 " + $r.code)
Check 'hasJoined name=Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
$r = Call 'GET' ($P + '/sessionserver/session/minecraft/hasJoined?username=Steve&serverId=srv-nope&ip=127.0.0.1') $null
Show 'hasJoined(未命中)' $r.code $r.body
Check '未命中 → 204' ($r.code -eq 204) ("实际 " + $r.code)

Write-Host "=== 7. POST /api/yggdrasil/api/profiles/minecraft ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/api/profiles/minecraft') '["Steve","Alex","NoSuchUser"]'
Show 'profiles' $r.code $r.body
Check 'profiles 200' ($r.code -eq 200) ("实际 " + $r.code)
Check '含 Steve' ($r.body -match '"name"\s*:\s*"Steve"') $r.body
Check '不返回不存在的名字' (-not ($r.body -match 'NoSuchUser')) $r.body

Write-Host "=== 8. invalidate / signout ===" -ForegroundColor Yellow
$r = Call 'POST' ($P + '/authserver/invalidate') ('{"accessToken":"' + $newToken + '"}')
Show 'invalidate' $r.code $r.body
Check 'invalidate 204' ($r.code -eq 204) ("实际 " + $r.code)
$r = Call 'POST' ($P + '/authserver/signout') '{"username":"Steve","password":"wrong-pw"}'
Show 'signout(密码错)' $r.code $r.body
Check '密码错 → 403' ($r.code -eq 403) ("实际 " + $r.code)
Check '密码错 → Invalid credentials.' ($r.body -match 'Invalid credentials') $r.body
$r = Call 'POST' ($P + '/authserver/signout') '{"username":"Steve","password":"pw123"}'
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
