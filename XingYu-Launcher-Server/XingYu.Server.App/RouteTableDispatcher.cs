// RouteTableDispatcher.cs —— 把 Core.SDK 的 COW 路由表/钩子链桥接到 Web 层 IRequestDispatcher。
// 一次请求在 Pre 开始时抓取路由快照并在 Dispatch/Observe 期间复用：热重载/注销不影响在途请求（01 §4）。
using System.Linq;
using XingYu.Core.Sdk;
using XingYu.Sdk;
using XingYu.Web.Server.Core;

namespace XingYu.Server.App;

internal sealed class RouteTableDispatcher : IRequestDispatcher
{
    private readonly RouteTable _routes;
    private readonly Func<string, int> _ownerTier;
    private readonly AsyncLocal<RouteSnapshot> _flight = new();

    /// <param name="routes">COW 路由表。</param>
    /// <param name="ownerTier">属主 → tier（1=platform、2=panelcore、3=feature）；传 null 时全部视为 0（兼容旧行为）。</param>
    public RouteTableDispatcher(RouteTable routes, Func<string, int> ownerTier = null)
    {
        _routes = routes ?? throw new ArgumentNullException(nameof(routes));
        _ownerTier = ownerTier ?? (_ => 0);
    }

    public async Task<bool> RunPreAsync(ReqCtx ctx)
    {
        var snapshot = _routes.Current;
        _flight.Value = snapshot;   // 本请求后续阶段持有同一快照
        // Pre 链按属主 tier 倒序（T3→T2→T1）；同 tier 用 LINQ 稳定排序保持登记顺序。
        // 旧宿主在 Dispatch 前统一跑维护/限流等 Pre，platform 的路径参数端点（/skins、
        // yggdrasil profile 等）在路由分发后段；倒序后等价旧语义（task-43）。
        foreach (var pre in snapshot.PreHooks.OrderByDescending(p => _ownerTier(p.Owner ?? "")))
        {
            bool handled;
            try
            {
                handled = await pre.Hook(ctx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Error($"前置钩子异常 [{pre.Owner}]: {ex.Message}");
                continue;
            }
            if (handled) return true;
        }
        return false;
    }

    public async Task<bool> DispatchAsync(ReqCtx ctx)
    {
        var snapshot = _flight.Value ?? _routes.Current;
        if (snapshot.TryGetRoute(ctx.Method, ctx.Path, out var route))
        {
            await route.Handler(ctx).ConfigureAwait(false);
            return true;
        }
        // 页面仅对 GET 生效；未命中返回 false，由管线写 404 信封
        if (string.Equals(ctx.Method, "GET", StringComparison.OrdinalIgnoreCase) &&
            snapshot.TryGetPage(ctx.Path, out var page))
        {
            await page.Handler(ctx).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    public void Observe(ReqCtx ctx, long elapsedMs)
    {
        var snapshot = _flight.Value ?? _routes.Current;
        foreach (var o in snapshot.Observers)
        {
            try
            {
                o.Observer(ctx, elapsedMs);
            }
            catch (Exception ex)
            {
                AppLog.Error($"请求观察者异常 [{o.Owner}]: {ex.Message}");
            }
        }
        _flight.Value = null;
    }
}
