# docs/openapi — XYL Server v2 OpenAPI 3.1

- 规范文件：[xyl-v2.yaml](xyl-v2.yaml)（OpenAPI **3.1.0**，info.version **0.2.0**）。
- **权威来源**：设计文档 03（`D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`）。本目录文件是**派生入口**：
  先改 03（A 级变更需单独拍板；B 级字段只增不删），再同步本 YAML；冲突以 03 与当前实现为准。
- 本文件**不**声明 admin API 对外稳定，也**不**替代 wiki 的 `API.md`（wiki 由对应文档任务维护并链接本文件；本任务不修改 `docs/wiki/API.md`）。

## 覆盖范围（23 paths / 24 operations）

| 分组 | 操作数 | 路径 |
|---|---|---|
| /api/v1 客户端面 | 13 | `GET /api/v1/health`、`POST /api/v1/auth/login`、`GET /api/v1/auth/me`、`POST /api/v1/auth/logout`、`POST /api/v1/user/password`、`GET /api/v1/status`、`GET /api/v1/notice`、`GET /api/v1/meta/versions`、`GET /api/v1/meta/version/{id}`、`GET/POST /api/v1/user/skin`、`POST /api/v1/user/skin/delete`、`GET /api/v1/admin/features`（唯一纳入的 admin 路径，需管理员令牌） |
| Yggdrasil | 10 | 元数据 `GET /api/yggdrasil/`（`/api/yggdrasil` 为等价别名）、`authenticate`、`refresh`、`validate`、`invalidate`、`signout`、`sessionserver/session/minecraft/profile/{uuid}`、`join`、`hasJoined`、`POST /api/yggdrasil/api/profiles/minecraft` |
| 皮肤纹理 | 1 | `GET /skins/{uuid}.png`（image/png 200 / 404 v1 信封） |

**明确不包含（范围外）**：
- 37 个功能的管理接口 `/api/v1/admin/*`（B 级兼容集；仅 `/api/v1/admin/features` 例外）；B 级管理面不承诺对外稳定。
- 宿主/插件管理路由（`/api/v1/admin/plugins*`、`/admin/plugins`）、面板 HTML 页面（`/admin`、`/user`、`/auth/login`、`/status`、`/notice`）、`/panel/nav`、`/panel/asset/*`。
- 内部插件 SDK / 进程内接口；OAuth2（当前未实现，03 未列）。

## 约定摘要（详见 YAML 的 `info.description` 与 03）

- 认证：`Authorization: Bearer <token>`；玩家令牌（`/api/v1/auth/login` 或 Yggdrasil `authenticate`，共享令牌表）与管理员令牌（`/api/v1/admin/login`）不同；公开操作用 `security: []`。
- `/api/v1/*`：成功 `{"ok":true,"data":…}` / 失败 `{"ok":false,"error":{"code","message"}}`；基础错误码冻结（BAD_REQUEST/BAD_CREDENTIALS/UNAUTHORIZED/NOT_FOUND/UPSTREAM_ERROR/INTERNAL），扩展码 append-only（完整枚举见 `V1ErrorCode`）。
- `/api/yggdrasil/*`：原生 Yggdrasil JSON，不套信封；错误体 `{error,errorMessage}`；204 语义（validate/invalidate/signout/join、profile 不存在、hasJoined 无结果）；错误方法 405。
- 语言协商（N1）：默认 zh-CN；`X-XYL-Lang` → `Accept-Language`（q 降序）→ zh-CN；只本地化 `error.message`（Yggdrasil 仅 429 的 `errorMessage`），状态码 / `error.code` / 信封 / 协议 `error` 串不变；CORS Allow-Headers 不追加 `X-XYL-Lang`。
- 限流：4 条 POST 路径（auth/login、admin/login、yggdrasil authenticate、user/password）按 IP 共用失败桶（默认 5 次/60 秒）；429 + `Retry-After`；`/api/v1/*` 为信封 `RATE_LIMITED`，Yggdrasil 为原生 `ForbiddenOperationException`。
- 基础设施：CORS 头、OPTIONS 204、Content-Length/Connection: close、ALI 只在 HTML —— 在 `info.description` 统一描述，未逐路径重复。
- 示例：登录、authenticate、404 信封（meta 版本 / skins）、429（v1 与 Yggdrasil，含 zh/en 对照）、Yggdrasil 204/403 等；示例值为示意（UUID/令牌/版本等），默认 zh-CN，标注 `en` 的示例演示 `X-XYL-Lang: en`。

## 生成/同步说明

- **不是代码生成**：手工从 03 与当前实现派生。实现对照文件：
  - 宿主内建：`XingYu.Server.App/BuiltInRoutes.cs`（health、admin/features）；
  - platform：`XingYu.Plugin.Platform/{AccountRoutes,MetaRoutes,MetaService,YggdrasilRoutes,SkinRoutes}.cs`；
  - feat.content `NoticesFeature.cs`（notice）、feat.tools `StatusFeature.cs`（status）、feat.admin `UserSkinFeature.cs`（user/skin）；
  - 管线：`XingYu.Web.Server.Core/WebPipeline.cs`（404/429/500、语言协商）、`RateLimitOptions.cs`（受保护路径）、`XingYu.SDK/Envelope.cs`（错误码）。
- 同步清单（改 03 后）：
  1. 更新对应 path 的请求/响应 schema、状态码、示例；
  2. 错误码只增不改（`V1ErrorCode`）；新增码同步 03 §1.1 与 `ErrorCodes`；
  3. 发布版本升级时更新 `info.version` 与示例中的版本号；
  4. 跑 `validate.py`；更新本 README 的操作数/范围；
  5. 管理面（B 级）新增端点**不要**默认加入本文件；如确需纳入客户端面，先更新 03 并说明理由（`admin/features` 是唯一已纳入的例外，因 03 §1.3 冻结表列出）。
- 不修改 `docs/wiki/API.md`（由对应文档任务维护并链接本文件）。

## 校验

`validate.py` 依赖 **Python 3** + **PyYAML**（脚本 `import yaml`；缺失时会打印「需要 PyYAML：pip install pyyaml（当前环境缺失）」并以退出码 2 结束）。**本机 PATH 中没有 `python` / `python3` / `py`**（2026-12-25 实测），因此提供两条命令路径：

**A. 用 DSH 自带 Python（本机推荐，已含 PyYAML 6.0.4，无需安装）**

```powershell
# PowerShell（路径按本机实际安装位置；执行 `load_workspace_dependencies` 可取得 python 路径）
& 'C:\Users\Administrator\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe' docs\openapi\validate.py
```

```cmd
REM cmd.exe 下同样可用
"C:\Users\Administrator\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe" docs\openapi\validate.py
```

**B. 用 PATH 里的 Python（需 Python 3 + PyYAML；本机 PATH 无 python 时先装/加 PATH）**

```powershell
python -m pip install pyyaml   # 首次需要
python docs\openapi\validate.py
# 或 python3 / py -3（按系统实际命令）
```

**C. 指定 YAML 路径**：`validate.py [yaml 路径]`（默认校验同目录的 `xyl-v2.yaml`）。

- 依赖说明：Python 3（脚本使用 `pathlib` 等标准库）+ PyYAML（本机 DSH 自带 Python 为 PyYAML 6.0.4）；**不依赖**第三方 OpenAPI 校验器（外部 `openapi-spec-validator` 未安装、未使用）。脚本只做机械校验，不判断字段语义；权威仍是 03。
- 检查：YAML 可解析、OpenAPI 3.1、路径/操作计数（23/24）、operationId 唯一、Yggdrasil 10 操作、admin 路径仅 `features`、`$ref` 全部可解析、路径模板参数均有定义、JSON 响应带示例。
- 2026-12-25 实测（用 DSH 自带 Python 重新运行）：**PASS** `openapi=3.1.0, info.version=0.2.0, paths=23, operations=24, yggdrasil=10, refs=64, admin_paths=['/api/v1/admin/features']`，exit 0。外部 `openapi-spec-validator` 未安装，未运行；结构化校验由 `validate.py` + 人工核对 03/实现完成。
- **未做**：对真实服务器回放示例（契约测试/响应校验）；建议后续接入 Schemathesis/Dredd 类工具。

## 已知限制

- N1 覆盖范围之外的中文错误文案（如部分业务 400/403/503、Yggdrasil 4xx 的 `errorMessage`）未本地化；本文件不把未覆盖项写成 en。
- Yggdrasil `profile` 不存在是 **204** 不是 404；`hasJoined` 无结果/缺参/重复消费为 204（按实现与 03 §1.3）。
- `/api/v1/status` 中部分计数当前可能恒为 0（`versionsCached`/`requests60`/`requestsTotal`，以实现为准）；schema 仅承诺字段名/类型存在。
- `/api/v1/admin/features` 虽在 03 §1.3 A 级冻结表，但仍需管理员令牌；其纳入不代表其余 admin API 对外稳定。
- `termsOfService` 未设置（内部项目）。
