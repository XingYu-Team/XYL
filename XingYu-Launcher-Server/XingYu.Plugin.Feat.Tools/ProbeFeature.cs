// ProbeFeature.cs —— 功能 probe：请求调试台（GET /admin/probe + GET /api/v1/admin/probe/info）。
// 浏览器同源 fetch 直调（支持 POST），服务端零转发；危险方法由前端手输 SEND 确认。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

internal sealed class ProbeFeature
{
    private const string PagePath = "/admin/probe";
    private const string InfoPath = "/api/v1/admin/probe/info";

    /// <summary>请求体上限（字节），与前端 BODY_LIMIT、服务端 64KB 上限一致。</summary>
    private const int BodyLimit = 64 * 1024;

    /// <summary>快捷端点清单（按 group 分组渲染）：本模块对"面板有哪些管理接口"的单一出处。</summary>
    private static readonly (string Group, string Label, string Method, string Path)[] Shortcuts =
    {
        // ---- 系统 ----
        ("系统", "健康检查", "GET", "/api/v1/health"),
        ("系统", "公开状态", "GET", "/api/v1/status"),
        ("系统", "管理统计", "GET", "/api/v1/admin/stats"),
        ("系统", "功能清单", "GET", "/api/v1/admin/features"),
        ("系统", "仪表盘指标", "GET", "/api/v1/admin/metrics"),
        ("系统", "版本元数据", "GET", "/api/v1/meta/versions"),
        ("系统", "生效配置", "GET", "/api/v1/admin/config"),
        ("系统", "关于", "GET", "/api/v1/admin/about"),
        ("系统", "存储余量", "GET", "/api/v1/admin/storage"),
        ("系统", "部署自检", "GET", "/api/v1/admin/deploy"),

        // ---- 用户 ----
        ("用户", "用户列表", "GET", "/api/v1/admin/users/list?size=20"),
        ("用户", "在线会话", "GET", "/api/v1/admin/sessions"),
        ("用户", "最近进服", "GET", "/api/v1/admin/online"),
        ("用户", "用户增长", "GET", "/api/v1/admin/growth"),
        ("用户", "创建用户", "POST", "/api/v1/admin/users/create"),
        ("用户", "删除用户", "POST", "/api/v1/admin/users/delete"),
        ("用户", "批量用户操作", "POST", "/api/v1/admin/users/batch"),
        ("用户", "吊销单个会话", "POST", "/api/v1/admin/sessions/revoke"),
        ("用户", "吊销全部会话", "POST", "/api/v1/admin/sessions/revoke-all"),

        // ---- 安全 ----
        ("安全", "安全概览", "GET", "/api/v1/admin/security"),
        ("安全", "访问控制", "GET", "/api/v1/admin/access"),
        ("安全", "审计日志", "GET", "/api/v1/admin/audit?limit=20"),
        ("安全", "访问报表", "GET", "/api/v1/admin/report"),
        ("安全", "封禁列表", "GET", "/api/v1/admin/bans"),
        ("安全", "调整限流", "POST", "/api/v1/admin/security/limit"),
        ("安全", "修改管理员密码", "POST", "/api/v1/admin/password"),
        ("安全", "重置用户密码", "POST", "/api/v1/admin/reset"),
        ("安全", "踢用户下线", "POST", "/api/v1/admin/kick"),
        ("安全", "新增封禁", "POST", "/api/v1/admin/bans/add"),
        ("安全", "解除封禁", "POST", "/api/v1/admin/bans/lift"),
        ("安全", "延长封禁", "POST", "/api/v1/admin/bans/extend"),

        // ---- 数据 ----
        ("数据", "版本缓存", "GET", "/api/v1/admin/cache"),
        ("数据", "数据体检", "GET", "/api/v1/admin/doctor"),
        ("数据", "备份列表", "GET", "/api/v1/admin/backup"),
        ("数据", "恢复差异", "GET", "/api/v1/admin/backupdiff"),
        ("数据", "整站导出预览", "GET", "/api/v1/admin/export"),
        ("数据", "删号快照", "GET", "/api/v1/admin/trash"),
        ("数据", "站内信列表", "GET", "/api/v1/admin/messages"),
        ("数据", "公告列表", "GET", "/api/v1/admin/notices"),
        ("数据", "皮肤池", "GET", "/api/v1/admin/skinpool"),
        ("数据", "皮肤列表", "GET", "/api/v1/admin/skins"),
        ("数据", "自助上传配置", "GET", "/api/v1/admin/skinupload"),
        ("数据", "预热版本缓存", "POST", "/api/v1/admin/cache/warm"),
        ("数据", "删除版本缓存", "POST", "/api/v1/admin/cache/delete"),
        ("数据", "修复孤儿皮肤", "POST", "/api/v1/admin/doctor/fix-orphan-skins"),
        ("数据", "创建备份", "POST", "/api/v1/admin/backup/create"),
        ("数据", "恢复备份", "POST", "/api/v1/admin/backup/restore"),
        ("数据", "快照内用户", "POST", "/api/v1/admin/trash/users"),
        ("数据", "恢复快照", "POST", "/api/v1/admin/trash/restore"),
        ("数据", "发送站内信", "POST", "/api/v1/admin/messages/send"),
        ("数据", "保存公告", "POST", "/api/v1/admin/notices/save"),
        ("数据", "应用默认皮肤", "POST", "/api/v1/admin/skinpool/apply-default"),

        // ---- 运维 ----
        ("运维", "维护模式", "GET", "/api/v1/admin/maintenance"),
        ("运维", "维护计划", "GET", "/api/v1/admin/schedule"),
        ("运维", "定时任务", "GET", "/api/v1/admin/tasks"),
        ("运维", "任务历史", "GET", "/api/v1/admin/tasks/history"),
        ("运维", "实时日志", "GET", "/api/v1/admin/logs?limit=50"),
        ("运维", "日志下载", "GET", "/api/v1/admin/logs/download"),
        ("运维", "审计导出", "GET", "/api/v1/admin/audit/export.csv"),
        ("运维", "执行维护计划", "POST", "/api/v1/admin/schedule/run"),
        ("运维", "执行定时任务", "POST", "/api/v1/admin/tasks/run"),
        ("运维", "Yggdrasil 自检", "POST", "/api/v1/admin/ygtest/run"),
    };

    /// <summary>危险方法清单：前端判断是否要求手输 SEND（与前端内置规则取并集）。只做提示与拦截，不做权限判断。</summary>
    private static readonly (string Method, string PathContains, string Reason)[] Dangerous =
    {
        ("POST", "/delete", "会删除数据且通常不可撤销"),
        ("POST", "/revoke", "会立即让会话/令牌失效"),
        ("POST", "/batch", "批量操作会一次影响多个用户"),
        ("POST", "/fix-", "会写盘修改线上数据"),
        ("POST", "/restore", "会用备份或快照覆盖当前数据"),
        ("POST", "/kick", "会踢掉在线用户"),
        ("POST", "/reset", "会重置用户密码"),
        ("POST", "/apply-default", "会把整站皮肤切到默认值"),
        ("POST", "/password", "会修改密码凭据"),
        ("POST", "/run", "会立即执行一次任务或计划"),
        ("POST", "/create", "会写入新数据"),
        ("POST", "/add", "会写入新数据"),
        ("POST", "/save", "会覆盖保存内容"),
        ("POST", "/send", "会向用户投递消息"),
        ("POST", "/limit", "会改变限流配置"),
        ("POST", "/lift", "会解除封禁"),
        ("POST", "/extend", "会延长封禁"),
    };

    private readonly IPluginContext _ctx;

    internal ProbeFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Feature("probe", "请求调试台", PagePath);
        _ctx.Nav("工具", PagePath, "请求调试台");
        _ctx.Page(PagePath, "probe");
        _ctx.Route("GET", InfoPath, InfoAsync);
    }

    /// <summary>
    /// GET /api/v1/admin/probe/info —— 页面所需清单：同源相对基准、是否启用 HTTPS、请求体上限、
    /// 快捷端点、危险方法规则、已装配功能 id/title。不含绑定地址、端口、密码、令牌、文件路径。
    /// </summary>
    private async Task InfoAsync(ReqCtx req)
    {
        if (!await ToolsCommon.RequireAdminAsync(req, _ctx)) return;

        var features = await ToolsCommon.GetFeatureItemsAsync(req, _ctx).ConfigureAwait(false);
        await req.WriteOkAsync(new
        {
            origin = "/",
            httpsEnabled = _ctx.Config.HttpsEnabled,
            bodyLimit = BodyLimit,
            shortcuts = Shortcuts.Select(s => new { group = s.Group, label = s.Label, method = s.Method, path = s.Path }).ToArray(),
            features = features.Select(f => new { id = f.Id, title = f.Title }).ToArray(),
            dangerous = Dangerous.Select(d => new { method = d.Method, pathContains = d.PathContains, reason = d.Reason }).ToArray(),
        });
    }
}
