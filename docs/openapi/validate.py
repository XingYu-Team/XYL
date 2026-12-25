#!/usr/bin/env python3
"""validate.py — 校验 docs/openapi/xyl-v2.yaml 的结构、引用与范围约束（需要 PyYAML）。

用法：python docs/openapi/validate.py [yaml 路径]
返回码：0 = 全部通过；1 = 有失败项。
权威规范仍是 03-api-contract.md；本脚本只做机械校验，不判断字段语义。
"""
import re
import sys
from pathlib import Path

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

try:
    import yaml
except ImportError as exc:  # pragma: no cover
    print("需要 PyYAML：pip install pyyaml（当前环境缺失）")
    raise SystemExit(2) from exc

PATH = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).with_name("xyl-v2.yaml")
METHODS = ("get", "post", "put", "delete", "patch", "head", "options", "trace")
EXPECTED_PATHS = 23
EXPECTED_OPS = 24
EXPECTED_YGG_OPS = 10
EXPECTED_ADMIN_PATHS = ["/api/v1/admin/features"]

errors = []
def fail(msg):
    errors.append(msg)

data = yaml.safe_load(PATH.read_text(encoding="utf-8"))
if not isinstance(data, dict):
    print("FAIL: 顶层不是对象")
    raise SystemExit(1)

if not str(data.get("openapi", "")).startswith("3.1"):
    fail(f"openapi 不是 3.1.x: {data.get('openapi')}")
if data.get("info", {}).get("version") != "0.2.0":
    fail(f"info.version 不是 0.2.0: {data.get('info', {}).get('version')}")

paths = data.get("paths", {})
ops = []
for p, item in paths.items():
    for m, op in (item or {}).items():
        if m in METHODS:
            ops.append((p, m, op))
if len(paths) != EXPECTED_PATHS:
    fail(f"paths 数量 {len(paths)} != {EXPECTED_PATHS}")
if len(ops) != EXPECTED_OPS:
    fail(f"operations 数量 {len(ops)} != {EXPECTED_OPS}")

ygg = [(p, m) for p, m, _ in ops if p.startswith("/api/yggdrasil")]
if len(ygg) != EXPECTED_YGG_OPS:
    fail(f"Yggdrasil 操作数 {len(ygg)} != {EXPECTED_YGG_OPS}")
admin_paths = sorted(p for p in paths if p.startswith("/api/v1/admin"))
if admin_paths != EXPECTED_ADMIN_PATHS:
    fail(f"admin 路径应仅 {EXPECTED_ADMIN_PATHS}，实际 {admin_paths}")

ids = [op.get("operationId") for _, _, op in ops]
if any(not i for i in ids):
    fail("存在缺少 operationId 的操作")
dups = sorted({i for i in ids if ids.count(i) > 1})
if dups:
    fail(f"operationId 重复: {dups}")
for p, m, op in ops:
    if not op.get("summary"):
        fail(f"{m.upper()} {p} 缺 summary")
    if not op.get("tags"):
        fail(f"{m.upper()} {p} 缺 tags")
    if "security" not in op:
        fail(f"{m.upper()} {p} 缺 security（鉴权操作应显式或继承全局；请确认）")

# 收集 $ref 并解析
refs = []
def walk(o):
    if isinstance(o, dict):
        for k, v in o.items():
            if k == "$ref" and isinstance(v, str):
                refs.append(v)
            else:
                walk(v)
    elif isinstance(o, list):
        for x in o:
            walk(x)
walk(data)
for ref in sorted(set(refs)):
    if not ref.startswith("#/"):
        fail(f"外部 $ref 不支持/需人工确认: {ref}")
        continue
    cur = data
    ok = True
    for part in ref[2:].split("/"):
        part = part.replace("~1", "/").replace("~0", "~")
        if isinstance(cur, dict) and part in cur:
            cur = cur[part]
        else:
            ok = False
            break
    if not ok:
        fail(f"$ref 无法解析: {ref}")

# 路径模板参数
for p, item in paths.items():
    for m, op in (item or {}).items():
        if m not in METHODS:
            continue
        names = []
        for prm in op.get("parameters", []):
            if isinstance(prm, dict) and "$ref" in prm:
                nm = prm["$ref"].split("/")[-1]
                target = data.get("components", {}).get("parameters", {}).get(nm, {})
            else:
                target = prm
            if target.get("in") == "path":
                names.append(target.get("name"))
                if not target.get("required"):
                    fail(f"路径参数未标记 required: {m.upper()} {p} {target.get('name')}")
        for ph in re.findall(r"\{([^}]+)\}", p):
            if ph not in names:
                fail(f"路径模板参数未定义: {m.upper()} {p} {{{ph}}}")

# JSON 响应带示例（$ref 响应已在组件内带）
for p, item in paths.items():
    for m, op in (item or {}).items():
        if m not in METHODS:
            continue
        for code, resp in (op.get("responses") or {}).items():
            if not isinstance(resp, dict) or "$ref" in resp:
                continue
            media = (resp.get("content") or {}).get("application/json")
            if media is None:
                continue
            if "example" not in media and "examples" not in media:
                fail(f"JSON 响应缺示例: {m.upper()} {p} {code}")

# 安全方案存在且全局引用可解析
schemes = data.get("components", {}).get("securitySchemes", {})
global_sec = data.get("security") or []
for req in global_sec:
    for name in req:
        if name not in schemes:
            fail(f"全局 security 引用了未定义方案: {name}")

if errors:
    print(f"FAIL ({len(errors)}):")
    for e in errors:
        print("  - " + e)
    raise SystemExit(1)

print(
    f"PASS: openapi={data['openapi']}, info.version={data['info']['version']}, "
    f"paths={len(paths)}, operations={len(ops)}, yggdrasil={len(ygg)}, "
    f"refs={len(set(refs))}, admin_paths={admin_paths}"
)
