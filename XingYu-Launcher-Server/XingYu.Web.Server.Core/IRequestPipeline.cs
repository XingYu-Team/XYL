// IRequestPipeline.cs —— Web 层请求管线抽象：接收解析后的 WebRequest，产出 WebResponse。
using XingYu.Sdk;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 请求管线（CORS → OPTIONS 204 → 限流/Pre 链 → 路由 → Observe 链 → 404/500 兜底）。
/// Web.Server 只负责 TCP/TLS/HTTP 解析与响应写出；业务分发通过 <see cref="IRequestDispatcher"/> 注入（由 App/Plugin.System 桥接 Core.SDK 的 COW 路由表）。
/// </summary>
public interface IRequestPipeline
{
    /// <summary>处理一次请求，返回待写出的响应（宿主头由 Web.Server 统一追加）。</summary>
    Task<WebResponse> HandleAsync(WebRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 路由/钩子桥接：由宿主装配实现（App 用 Core.SDK 的 COW 路由表/钩子链桥接）。
/// 方法语义与旧 FeatureRouter 一一对应：Pre 返回 true = 已写响应短路；Dispatch 返回 false = 未命中（由管线写 404）。
/// </summary>
public interface IRequestDispatcher
{
    /// <summary>执行该请求快照上的 Pre 钩子链（按注册顺序；任一返回 true 即短路）。</summary>
    Task<bool> RunPreAsync(ReqCtx ctx);

    /// <summary>按方法+路径 O(1) 精确分发到路由处理器；返回 true = 已处理（含已写响应）。</summary>
    Task<bool> DispatchAsync(ReqCtx ctx);

    /// <summary>Observe 观察者链（只观察；异常不得影响响应）。elapsedMs 为本次请求耗时。</summary>
    void Observe(ReqCtx ctx, long elapsedMs);
}
