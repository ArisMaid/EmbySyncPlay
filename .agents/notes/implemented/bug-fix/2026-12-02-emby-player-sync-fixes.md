# Agent Note: 真实 Emby 播放层适配与同步状态机修复

Status: implemented

## Problem

在完成[同步成员生命周期与单一状态处理](2026-11-03-sync-lifecycle.md)后，独立审查与生产 `client.js` VM 复现暴露出插件在真实 Emby Web（含 HLS/MSE、转码、STRM 外链与反向代理）环境下仍无法稳定完成同步播放：

1. **媒体身份识别错用 API**：`getCurrentItemId()` 仅读取 `playbackManager.getPlayerInfo()` 下的 `nowPlayingItem`/`item`，但真实 Emby Web 的 `getPlayerInfo()` 仅返回播放器能力描述，不含当前播放项。HLS（`blob:` URL）或 STRM 外链无法命中 `/videos/{id}` 正则，导致 `isExpectedMedia(video)` 恒为 `false`，心跳、暂停、拖动与命令执行全部静默失效。
2. **未适配转码时间轴**：前端全部直接读写裸 `<video>.currentTime`。在 Emby 转码或带 `StartTimeTicks` 偏移的流中，`<video>.currentTime` 从 0 开始计时，造成建房覆盖绝对进度、观众双倍跳偏或反复错误对齐。
3. **暂停态抑制窗死循环**：房间处于 `Paused` 且播放器因关键帧停靠偏差 >250ms 时，心跳返回快照每 250ms 触发一次 `executeCommand("Pause")`，持续将 `suppressUntil` 推后 800ms，导致用户无法点击恢复播放。
4. **入房加载对齐误播暂停房**：`scheduleLoadAlignment` 首轮（`readyState === 0`）即置 `playbackApplied = true`，随后 Emby `playbackManager.play()` 自动起播时不再暂停，且 `play` 事件误发 `Play` 控制覆盖暂停房；10 秒硬超时对 STRM 慢首帧也偏短。
5. **Seek 回声风暴**：`isExpectedProgrammaticSeek` 仅允许 0.75s 误差与 1200ms 窗口，遇关键帧吸附或慢分片加载即误判为用户拖动，并由 `finishLocalSeek` 强制 `force = true` 绕过 `suppressUntil` 反向广播回声。
6. **入房首跳未校时与后端延迟模型不一致**：`joinRoom`/`createRoom`/`refreshStatus` 未利用响应里的 `ServerUnixMs` 采样校时，跨设备时钟差直接变成入房大偏差；服务端 `HandleHeartbeatAsync` 计算 `DriftMs` 未扣除 `RTT / 2`，公网高 RTT 下持续误触发 `Nudge`/`Correct`。
7. **边界状态机与反代兼容**：全员超时非活跃后 `AllActiveMembersReady` 对空集返回 `true` 导致房间在无人在线时自动空跑；`Holding` 期间 `Seek` 会强行把状态改回 `Playing`；HTTP-only 下房主切片会对自身重复调用 `playExpectedMedia`；`DELETE /SyncPlay/Rooms/{Code}` 依赖请求体在部分反代会被剥离；子路径反代下硬编码 `/web/configurationpage` 会 404，且 Emby 路由初始化可能提前覆盖 `#syncplay=xxx`。

## Decision

- **真实 Emby 播放层读取与绝对时间轴封装**：
  - `getCurrentItemId()` 优先读取 `playbackManager.currentItem()`，其次 `playbackManager.getPlayerState()?.NowPlayingItem`，最后仅作兼容兜底读取 `getPlayerInfo()`。
  - 统一使用 `getEmbyPlayerState()`、`getPlaybackOffsetSeconds(video)`、`getPlaybackPositionSeconds(video)` 与 `getPlaybackDurationSeconds(video)`，基于标准 Emby API DTO 字段 `PlayState.PositionTicks`（恒为 Ticks）与 `PlayMethod` 识别转码/偏移流；存在偏移且目标超出当前可 seek 窗口时委托 `playbackManager.seek(ticks)`，无偏移时保持 `<video>.currentTime` 低延迟直调。
- **同步状态机与抑制窗修正**：
  - `reconcileRoomPlayback` 按 `mediaEpoch:revision:state` 记录暂停对齐标识 `lastPausedAlignKey`，同一修订下已暂停时不再每 250ms 重复执行 `Pause`/`Hold` 续命 `suppressUntil`。
  - 控制回声抑制按方向隔离为 `suppressPlayUntil` 与 `suppressPauseUntil`，且执行 `Play`/`Resume` 时清空残留的 `suppressPauseUntil`（反之亦然），避免切集 `Hold -> Resume` 后紧接着的真实用户暂停被上一次 `Hold` 窗口误吞。
  - `scheduleLoadAlignment` 仅在 `readyState >= 2` 后才标记 `playbackApplied`，在 `Paused`/`Holding` 对齐及初始加载窗口内持续拦截 Emby 自动起播并阻断误发 `Play`；加载命令有效期与对齐超时均放宽至 20 秒以适配 STRM 慢首帧。
  - `alignVideo` 标记 `programmaticSeekPending`、`programmaticSeekStartedAt`（400ms 初始 `seeking` 窗口）与 2500ms 有效窗，放宽关键帧容差至 2.5s，并在 `seeked` 时精确消费，阻断 Seek 回声。
  - `joinRoom`/`createRoom`/`refreshStatus` 立即按往返时间与 `Room.ServerUnixMs` 采样校时；`applyJoinResult` 在无样本时先写入高 RTT 预估值（`9999`），由真实测得 RTT 样本自动取代且不污染 `getBestRtt()`。
  - HTTP-only 下房主切片进入 `LoadingMembers` 不再触发自身 `playExpectedMedia`；`executeCommand("Seek")` 同步处理目标 `State === "Paused" | "Holding"`；无活跃视频时状态轮询最小间隔降为 900ms。
- **后端时间模型与状态边界修复**：
  - `RoomManager.HandleHeartbeatAsync` 在房间 `Playing` 状态下扣除单程传播延迟 `Math.Max(0, member.RoundTripTimeMs / 2)` 计算 `DriftMs`，与 `EstimateControlPositionTicks` 统一。
  - `RoomManager.AllActiveMembersReady` 要求至少存在 1 名 `IsActive == true` 的成员，防止全员失联后房间自动空跑。
  - `RoomManager.HandleControlAsync` 在 `Holding` 期间接受 `Seek` 时更新位置（不做播放传播补偿）、`Revision` 与 `StateBeforeHold`，仅在活跃成员全部就绪后退出 `Holding`。
  - `SyncPlayService` 新增 `POST /SyncPlay/Rooms/{Code}/Close` 路由并复用 `Delete(CloseRoomRequest)` 校验逻辑，同时保留原 `DELETE /SyncPlay/Rooms/{Code}` 向后兼容；前端关闭房间切换至 `POST`。
- **加载器、配置与邀请码边界**：
  - 脚本启动时立即缓存初始 `#syncplay=xxx` 至 `state.initialInviteCode`，防止 Emby 路由初始化覆盖。
  - `docker/syncplay-loader.js` 根据当前 `/web/` 前缀动态拼接子路径，优先加载 `[Unauthenticated] /SyncPlay/Client.js` 并保留 `/web/configurationpage` 回退；`client.js` 通过 `apiClient.getUrl("SyncPlay/Client.css")` 加载样式。
  - `config.html`/`config.js` 补齐 `ReconnectGraceSeconds` 与 `EmptyRoomTimeoutMinutes`；`scripts/enable-web-loader.sh` 默认指向 `syncplay-loader-1.5.10` 并支持传参。

## Alternatives considered

- **全部改用 `playbackManager.currentTime()` 替代 `video.currentTime`**：Emby 与 Jellyfin 分叉后该方法存在毫秒与 Ticks 单位差异风险，且直连场景不如 `<video>.currentTime` 实时；采用标准 DTO 字段 `PlayState.PositionTicks`（恒为 Ticks）配合 `PlayMethod` 计算转码偏移，兼顾低延迟与单位确定性。
- **在服务端直接拒绝 `Holding` 期间的 `Seek`**：会阻止用户在某分片卡死缓冲时拖动跳过问题片段；允许更新锚点与 `StateBeforeHold` 并维持 `Holding` 更符合观影预期。
- **直接移除 `DELETE /SyncPlay/Rooms/{Code}`**：可能破坏外部脚本或旧调用方；保留原路由并新增 `POST /SyncPlay/Rooms/{Code}/Close`，代价极低且零破坏。

## Verification

- `C:\Users\tendo\.dotnet\dotnet.exe test tests/Emby.SyncPlay.Tests/Emby.SyncPlay.Tests.csproj -c Release --no-restore --nologo`：42/42 通过，0 警告，新增高 RTT 心跳漂移补偿、全员超时防空跑、缓冲中 Seek 保持 Holding 及 `POST`/`DELETE` 关闭房间 4 项定向测试。
- `node --test tests/client-lifecycle.test.js tests/client-observer.test.js tests/client-regression.test.js`：65/65 通过，覆盖真实 Emby `getPlayerInfo()` + HLS `blob:` 识别、转码偏移与 `playbackManager.seek`、暂停态防锁死、暂停房防自动起播、关键帧防 Seek 回声、入房首跳校时、房主不自启重播、方向性回声抑制与 `POST /Close`。
- `node --check` 检查 `src/Emby.SyncPlay/Web/client.js`、`config.js` 与 `docker/syncplay-loader.js` 全部通过；`scripts/enable-web-loader.sh` 规范为无 BOM LF；`tests/build-failure.test.ps1` 通过。
- **真实 `amilys/embyserver:4.9.3.0` 容器双浏览器端到端实机验收**（两个隔离 Chromium 上下文登录真实 `host`/`guest` 账号，使用 4 集真实番剧媒体与真实 `playbackmanager.js`）：
  - **WebSocket + HTTP 套件（11/11 通过）**：空房建房/加入等待、开播自动同步（差 8ms）、同步暂停（差 0ms）、暂停态拖动至 180s（180s vs 180s）、暂停态恢复（差 6ms）、播放中拖动至 360s（+2.5s 稳定无回声）、房主切集 `7 -> 8`（差 4ms）、加入暂停房 120s（+3s 保持双端暂停不被自动起播反杀）、`POST /emby/SyncPlay/Rooms/{Code}/Close` 返回 HTTP 200 并清空双端状态。
  - **HTTP-only 无 WebSocket 套件（11/11 通过，0 控制台错误）**：拦截 `/embywebsocket` 模拟反代降级，全流程 11 项均通过（开播差 19ms、暂停差 0ms、360s 拖动稳定差 2ms、切集差 2ms、暂停房重入双端 120s 保持暂停、`POST /Close` 返回 200）。
  - **强制 ffmpeg 转码 HLS `blob:` 套件（通过）**：房主直连在 180s 建房，观众强制 `PlayMethod=Transcode`（`blob:http://127.0.0.1:18096/...`）加入自动对齐（+3s 差 82ms）、同步暂停、房主拖动至 360s 转码端精确同步至 360s。
  - 实机验收暴露出切集 `Hold -> Resume` 后残留 `suppressPauseUntil` 拦截用户立刻暂停的问题，改为方向性隔离抑制并在反向指令时清空旧窗口后复测通过。

## Consequences

- 真实 Emby Web 常见的 HLS（`blob:`）、转码、直连、无 WebSocket 反代降级及切集/暂停房场景均已通过真实 `amilys/embyserver:4.9.3.0` 双浏览器实机端到端验收；无需新增第三方依赖。
- 仍存在边界：本地实机容器为低延迟回环环境且未操作用户 NAS，实际外网 STRM 302 链路的延迟与 NAS 代理配置仍以线上实际部署表现为准。
- 本篇与[同步成员生命周期与单一状态处理](2026-11-03-sync-lifecycle.md)互为补充演进关系，保留原笔记不归档。
