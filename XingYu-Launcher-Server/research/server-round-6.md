# 服务端第 6 轮 · 终审（R6 · research-server-r2）

> 对象：XYL Server v1（`XingYu-Launcher-Server`）。基线：`server-v2` `211540a`（含 c20dfad/448e7f1/96b0aad/9b999a9/fca1f94 全部提交）。本机 `git` 不可用，commit 未独立核实；只读，未改源码/gaps，未构建、未启动服务；仅写本文件。
> R6 关注：R5 三项 now 落地核实 + 本次改动是否引入新缺口 + 是否仍有新的 now 候选。

## 0. 结论

**SATURATED: 无可新增项**。R5 的 now 均已落地且未发现回归；R6 唯一候选 A1（PCL2CE 真实对接冒烟）经 lead 判定归 **B / 手工 QA backlog**——当前自动化环境无法可靠驱动 PCL2CE 的交互式 GUI 与 Java 游戏启动。lead 同时提供历史旁证：本机 `D:\Backup\PCL2CE\PCL\Log5.txt`（2026-12-21）显示 Authlib-Injector 登录并对 `http://127.0.0.1:7010/api/yggdrasil/authserver/validate` 验证成功；已派 task-74 写入 `Third-Party-Launchers`，并**明确不是 v0.2.0 实测**。按 R6 报告预先写明的条件（A1 归 B 则 A 为空），结论更新为 `SATURATED: 无可新增项`；A1 归 B 的理由、非 now 微项与 backlog 保留在 §2–§4。

## 1. R5 落地核实（盘上）

| 项 | 状态与证据 |
|---|---|
| Integrator Guide + 权威入口 | **已落地**：`docs/wiki/Integrator-Guide.md`（148 行，公开面/认证/OAuth2 评估/版本政策）；`README.md:32` 已改“v0.1 历史（归档对照；v2 权威见 03）”；`docs/wiki/README.md:9`、`docs/wiki/API.md:10-11`、`docs/wiki/Development.md:4,64` 已统一指向 `03` + OpenAPI + Third-Party/Integrator |
| Third-Party-Launchers | **已落地，但明确未实测**：`docs/wiki/Third-Party-Launchers.md`（169 行）；:3 写“未在真实 HMCL/PCL2 客户端上实测”，:39-55 的 HMCL/PCL2 操作均标“未在真实客户端实测”；:36 已说明 JVM 信任库与自签证书、:14 根 `/authserver` 404、:16 单用户名=单角色等边界 |
| OpenAPI 3.1 | **已落地并独立复验**：`docs/openapi/xyl-v2.yaml` + `README.md` + `validate.py`；用 DSH 自带 Python 执行：`PASS: openapi=3.1.0, info.version=0.2.0, paths=23, operations=24, yggdrasil=10, refs=64, admin_paths=['/api/v1/admin/features']`（本机 PATH 无 `python`；详见 §3 微项）。范围：23 paths/24 ops，`/api/v1/admin/features` 为唯一 admin 例外；README 明确 B 级 37 管理接口、`/panel/*`、插件 SDK 不纳入 |
| /user 个人中心 | **已落地**：`tests/README.md:166-183` R5 复跑：匿名/已登录 `GET /user` 200，17/17 元素齐全（`user-center/userAvatar/userTitle/info/copyUuid/messagesCard/skinCard/noticeCard/statusCard/securityCard/logout/reload/pf/op/np/np2/pmsg`），引用 panel.css/panel.js/user.js + ALI；已登录 `/api/v1/auth/me` 200，messages/skin/notice/status 均 200；旧断言 A1 465/0/3、A2 HTTP/HTTPS 各 38/0（`:175-177`）；`gaps/T09.md` §9 已记 |
| R5 门禁/回归 | **通过**：冷启动一次完成、先 A2 后 A1；A2 38/0×2、A1 465/0/3（exit 0）；`baseline/r5-20261225-*` 留档；`gaps/T09.md` R5 章记录 /user 改动 |

> 未发现 R5 改动引入后端契约/编译/门禁回归：/user 仅改 PanelCore 页面/UserNav/wwwroot，不改 A 级 API；A1/A2 与 /user 抽检通过。OpenAPI 校验本机已用 DSH 运行时复跑通过（非仅凭声明）。

## 2. A) 现在值得做：无（原 A1 由 lead 归 B）

> **处置**：A1（PCL2CE 真实对接冒烟）**不进入 now**，归 B/手工 QA backlog。理由：自动化环境无法可靠驱动 PCL2CE 的交互式 GUI 与 Java 游戏启动；PCL2 历史日志（`PCL\Log5.txt` 2026-12-21）显示 Authlib-Injector 登录 + `/api/yggdrasil/authserver/validate` 成功，已派 task-74 作为**历史旁证**写入 Third-Party-Launchers，明确**非 v0.2.0 实测**。以下保留原 A1 的证据/范围/理由，供后续手工 QA 直接接续。

### A1（已归 B）[S] 用本机 PCL2CE 做一次真实第三方启动器对接冒烟（补齐 Third-Party-Launchers 的“未实测”）
- **类型**：QA / 对接验证；**是否需新契约：否**（不改服务端协议、不改令牌、不加根路径；只记录结果并更新文档）。
- **新证据**：`D:\Backup\PCL2CE` 实际存在 `PCL2_CE_Release_x64.exe`（23,486,024 B）、`PCLCE.exe`（8,182,272 B）、`Plain Craft Launcher 2.exe`（6,028,283 B）与 `.minecraft/`（本轮目录检查）；但 `docs/wiki/Third-Party-Launchers.md:3,39-55` 仍标“未启动并完成账户配置/未在真实 HMCL/PCL2 上实测”。R5 报告把它列为 B 的理由是外部 launcher 不可得，现已不成立。
- **最小范围/验收**：在**临时部署**（复制 build/out 到 `%TEMP%\xyl-r6-pcl2`，按 tests/README 推荐配置，不碰 build/out）启动 v2；PCL2CE 添加“外置登录/authlib-injector”账户，分别试**根地址**与 `/api/yggdrasil/`（一个即可，按界面）；验证：登录成功、角色（单一离线 UUID）、profile/skin、`skinDomains "*"`、JVM 对 HTTPS 自签证书的处理（如有）、`hasJoined/join` 至少一项（可用 A2 脚本辅助）；记录 PCL2CE 版本/日期/配置/失败原文与截图或日志；把结果写回 `Third-Party-Launchers.md`（PCL2CE 已测/未测结论；HMCL 仍未测）。
- **价值**：把“协议层预期兼容”变成证据；PCL2CE 是最可能暴露 ALI 头、JAR 注入、自签 TLS、`skinDomains`、profile/加入语义差异的真实第三方客户端；同时满足 R5 遗留的对接边界验证。
- **风险/工作量**：**S**（1–2 小时，若 Java/GUI/网络可用）。风险：本机无 PATH 下 `java`；PCL2CE 可能需下载运行时/网络受限；测试账号与临时部署的生产数据隔离；失败需先区分“launcher/环境问题”与“服务端兼容问题”，不得以修改断言或掩盖失败收尾。**若 PCL2CE 无法启动，记录环境阻塞并保留“未实测”结论**。
- **对口**：QA/lead（执行与记录）+ 平台插件负责人（Yggdrasil/ALI/证书）+ 文档（更新 Third-Party-Launchers）；不需要改代码，若发现服务端兼容缺陷另立修复任务。

## 3. 非 now 的本次新观察（不改变 SATURATED 结论）

1. **OpenAPI 校验入口可复现性（S，非 now）**：`docs/openapi/README.md:46-50` 写 `python docs\openapi\validate.py`，但本机 PATH 无 `python`，且脚本需 PyYAML（`validate.py:17-21`）。本轮用 DSH 自带 Python 跑通（PASS）；建议 README 注“Python 3 + PyYAML”，或加一个自动探测的 wrapper。属文档/工具链微项，不影响 spec 通过。
2. **/user 的真实浏览器/CEF 验收**：`gaps/T09.md` R5 章仍写“真实浏览器/CEF 下 /user 视觉与 A1 门禁（lead 重建后跑）”；A1 门禁已由 r5 复跑覆盖，但**视觉/键盘/读屏**仍需真实浏览器/CEF 走查；A1 只是只读 GET/HTML 字符串。属既有 A1 浏览器 E2E 欠账的延伸，非新后端缺口，暂放 backlog。
3. **HMCL 仍未实测**：即使完成 PCL2CE，HMCL 仍无证据；在 Third-Party-Launchers 中继续标未测，勿扩大宣称。
4. **/user 17/17 是 HTML 快照**：R5 抽检为页面元素/接口 200，不覆盖 JS 交互（复制/降级/401/大列表边界）；T09 §9 已列未验证项，属已记录 QA 欠账。

## 4. B/C 保持 R5 结论

- **B（不重开）**：OAuth2（RFC 7636/8628/7009/7662、refresh rotation、scope 模型）、OIDC discovery（C）、PAT/API Key、Webhook/事件、通用 API 配额、可运行 sample plugin/SDK 外部指南、管理 API 公开化、浏览器 E2E/CI、回滚脚本、T3 资产等——按 R5 报告与既有 backlog 维持；本轮无新证据推翻。**A1（PCL2CE 实机冒烟）现归此处**：手工 QA backlog；task-74 的 PCL2 历史日志旁证不等同 v0.2.0 实测。
- **C（明确排除）**：用 OAuth2/OIDC 取代/挂在 Yggdrasil 上；`/.well-known/openid-configuration`；根 `/authserver` 别名；把 37 个管理接口写入对外稳定契约/OpenAPI；v1 第三方插件市场/签名；v1 改 Cookie/CSRF；静态明文 API Key。

## 5. 饱和判断

**SATURATED: 无可新增项**。R5 三项 now 均已落地且门禁/文档/校验通过；R6 唯一候选 A1 经 lead 判定归 B/手工 QA（自动化环境无法可靠驱动 PCL2CE 的交互式 GUI 与 Java 启动），因此 A 为空。task-74 的 PCL2 历史日志仅作旁证，**不构成 v0.2.0 实测**；本机 PCL2CE 上“第三方启动器实机”仍保留为 B/手工 QA 欠账。其余均为既有 backlog/产品决策或非 now 微项，未发现新的 now 级代码/契约候选。

## 6. 本轮未做（只读边界）

- 未启动 PCL2CE（仅目录检查），未运行构建/服务/门禁；未改源码/gaps/docs/tests/build；未执行 git；仅写本文件。
- 未实际执行 HMCL/PCL2 登录，因此不宣称其兼容性；A1 已由 lead 归 B/手工 QA，task-74 的历史 PCL2 日志仅作旁证，不等同 v0.2.0 实测。
