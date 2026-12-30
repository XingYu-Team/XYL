# Wiki 文档源（docs/wiki/）

本目录是 **GitHub Wiki 的源文件**，按 Wiki 的约定命名（`_Sidebar.md` 是侧栏）。
内容与 `docs/` 下的契约文档各有分工：

| 位置 | 面向谁 | 内容 |
|---|---|---|
| `docs/wiki/` | 使用者 / 新加入的开发者 | 上手、架构、功能索引、运维、排障 |
| `docs/API.md` | 实现者/对照 | **v0.1 历史**字段契约（归档；顶部有 v2 差异横幅） |
| `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md` | 实现者/集成方 | **v2 契约权威**（A/B 级；配套 00–07 设计基线） |
| `docs/PANEL.md` | 实现者/对照 | **v0.1 历史**：旧 C# 面板模块机制（已归档；v2 见 [Development](Development) 与 [Panel Features](Panel-Features)） |
| `docs/SECURITY.md` | 部署者/对照 | **v0.1 历史**安全说明（已归档；v2 见 [Security & Deployment](Security-and-Deployment)） |
| `docs/PITFALLS.md` | 排障 | 历史踩坑记录（含 v1/v2 经验，持续补充） |
| `docs/HANDOFF.md` | 维护者/对照 | **v0.1.1 历史归档**交接材料（v2 入口见根 README 与 `XingYu-Launcher-Server/README.md`） |
| `docs/openapi/` | 实现者/集成方 | v2 OpenAPI 描述与校验脚本（派生文件；与 03 冲突以 03 为准） |
| `docs/PLUGIN-SYSTEM.md` / `sdk/plugin/README.md` | 插件作者/维护者 | **客户端插件系统首版**：PluginKit v1 移植、out-of-process/C ABI、plugin.ini、构建、托管、安全边界与未实现项 |

## 页面清单

| 文件 | Wiki 页面 |
|---|---|
| `Home.md` | Home（首页） |
| `Getting-Started.md` | Getting Started |
| `Client.md` | Client（启动器） |
| `Server.md` | Server（服务端） |
| `Panel-Features.md` | Panel Features（37 个功能） |
| `API.md` | API |
| `Third-Party-Launchers.md` | Third-Party Launchers（HMCL/PCL2 等接入） |
| `Integrator-Guide.md` | Integrator Guide（外部对接/认证模型/版本政策） |
| `Security-and-Deployment.md` | Security & Deployment |
| `Troubleshooting.md` | Troubleshooting |
| `Development.md` | Development |
| `_Sidebar.md` | 侧栏导航（不出现在页面列表里） |

## 如何发布到 GitHub Wiki

GitHub Wiki 是**独立仓库**（`XYL.wiki.git`），不在主仓库里。

1. 先在网页上打开仓库的 **Wiki** 标签，点一次「Create the first page」让它初始化
2. 然后：

```bat
git clone https://github.com/<owner>/XYL.wiki.git wiki-repo
copy docs\wiki\*.md wiki-repo\
cd wiki-repo
git add -A
git commit -m "docs: 同步 Wiki"
git push
```

`Home.md` 会自动成为首页，`_Sidebar.md` 自动成为侧栏。

> 也可以在网页上逐页粘贴，但用 `git` 一次性同步更省事，也便于以后更新。

## 更新约定

- 功能清单（37 个）以运行时 `GET /api/v1/admin/features` 为准；**新增功能后记得同步
  `Panel-Features.md`**，但不要把断言数、测试通过数、版本、功能数这类易漂移的数字散写在多个页面里。
- 易漂移数字以运行时与测试脚本/原始记录为权威（如 `XingYu-Launcher-Server/tests/README.md` 与 `baseline/`）；`Home.md` 的「当前状态」只做摘要并注明证据入口，改测试/实现后同步摘要即可。
- 排障页只写**实际踩过**的坑，并标注是环境问题还是代码问题。
- 当前态文档与历史归档要显式区分：历史文件加归档横幅/表内标注，当前入口指向 v2 权威源。
