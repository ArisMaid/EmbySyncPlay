# Agent Note: 创建房间前置条件错误契约

Status: implemented

## Problem

NAS 只读日志确认创建接口抛出“请先播放一个视频，再创建同步房间”。当前逻辑将缺少可用 NowPlayingItem 视作 InvalidOperationException，导致 HTTP 500；客户端只读取 statusText，遮蔽实际原因。尚不能据此认定用户未播放，也可能是会话上报尚未完成。

## Decision

部分取代：[等待房间](../feature/2026-11-01-waiting-rooms.md)取消无媒体拒绝创建的规则，下面 HTTP 400 设计是已被取代的历史决定；通用错误解析和不泄露堆栈的要求继续有效。

保留[入口与服务端校验决定](../../implemented/bug-fix/2026-11-01-create-room-entry.md)。缺少有效播放媒体时返回明确的客户端错误；客户端优先读取结构化响应正文，兼容 fetch Response 和旧式 responseJSON/responseText，未知异常用状态码提示，不展示堆栈或 HTML。成功创建协议不变。

## Alternatives considered

允许客户端传任意媒体可避开会话上报延迟，但会绕过已有媒体权限及播放状态边界，缺少线上证据支持这一改动，因此不采用。只翻译 INTERNAL SERVER ERROR 最简单，但仍遮蔽原因，不能解决诊断问题。

## Verification

服务端使用请求/响应及会话替身验证无播放返回 400。前端针对性测试覆盖 fetch、responseJSON、responseText、正文读取失败、未知异常、界面提示及既有成功创建请求。测试工程引用 Microsoft.AspNetCore.App 以加载 Emby 接口依赖的 System.IO.Pipelines，不改变插件运行依赖。尝试在替身环境注册真实 Emby 播放会话时因其运行时依赖缺失出现 NullReferenceException；未将该尝试计为验收通过，真实服务端成功创建仍需部署后验证。

## Consequences

错误原因能到达界面，未知 5xx 的细节仍需查服务端日志。原方案不创建空房间的限制已由[等待房间](../feature/2026-11-01-waiting-rooms.md)取代；当前允许无媒体创建，不再验证无播放返回 400。未知错误不展示服务器内部堆栈。此前线上只读取日志，本地替身验证不代表真实 NAS 端到端验收，不自动部署 NAS。
