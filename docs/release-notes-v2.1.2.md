# v2.1.2 — 考试静默漏洞紧急修复

> 2026-12-03 真机事故：考试模式开启后，XiaoChengLink 自己的消息、ClassIsland 下课铃、
> EntertainingIsland 等第三方提醒仍然弹出。根因不是“没注册消费者”，而是**状态缓存与读库方式**。

## 根因

1. **20 秒缓存窗口**：`ExamDndConsumer.Accepts` 只读 `ExamModeState`，而状态由 `ExamMonitor`
   每 20 秒轮询一次。考试刚开始（或轮询失败）时缓存仍是「未考试」，拦截器直接放行。
2. **读库失败不可见**：`ExamMonitor` 的异常只写 Debug 日志，库路径/权限/脚本问题时状态
   永远停在「未考试」。
3. **日期区域性陷阱**：`read-examclock.ps1` 直接 `[string]$value` 输出 `ExamDate`，
   32 位 PowerShell 可能是 en-US，输出 `12/03/2026`；64 位插件按 zh-CN 解析时可能
   月/日颠倒，ExamClock 明明有行却判定“未考试”。
4. **考试提醒被自己拦截**：消费者只按来源 GUID 判断，分不清“普通消息”和“考试提醒”。

## 修复

### 1. 源头闭嘴（本插件自己的提醒）

`ClassIslandNotifier.Send/SendAsync` 在创建 `NotificationRequest` 之前调用
`ExamStateService.EnsureFresh(TimeSpan.Zero, force: true)`：**跳过缓存、直接查库**。
考试中直接返回 `false`，请求不进入提醒主机。

考试提醒（开始 / 15 分 / 5 分 / 结束）走 `bypassExamDnd: true`，不会被自己误杀。

### 2. 底层无差别拦截（所有插件）

- 消费者优先级从 `-100000` 提到 **`int.MinValue`**（`-2147483648`），排在宿主
  MainWindowLine(-1) 和其它插件之前。
- `Accepts` 不再读 20 秒缓存：状态超过 2 秒就同步查库。
- `ReceiveNotifications` 收到票据后再校验一次（防“判断完就考试”的竞态）。
- 拦截动作：先 `Cancel(CompletedTokenSource)` 标记已完成，再 `Cancel(ticket)` 立即停住；
  只取消票据会被宿主重新排队（旧版“看起来拦了、其实又弹了”的隐患）。
- 白名单仍然只放行地震预警 GUID；其余来源（包括未知 GUID）一律拦截。

### 3. 状态零延迟

- `ExamStateService` 用 `FileSystemWatcher` 盯 `Data.idb`：考试开始/结束写库后 ~1 秒刷新。
- 20 秒兜底轮询，防止事件丢失。
- 通知到达时若状态过期（>2 秒）同步查库，不让缓存里的「未考试」放跑任何一条。
- 读库失败保留上一次状态并 WARN（60 秒节流），不再静默。

### 4. 日期格式修复

`read-examclock.ps1` 对 `DateTime` 字段统一输出 ISO `yyyy-MM-dd HH:mm:ss`；
C# 解析按 Invariant → 当前区域 → en-US 依次兜底。

## 真机验证（2026-12-03 20:52–20:55，ClassIsland 2.1.0.1）

测试方式：复制一份 `Data.idb`，插入一场“当前进行中”的考试（ ExamGuid=TEST-EXAM-DND，
语文 20:45–21:15 ），把 `messageDatabasePath` 指向副本，开启 `examDndSelfTest`。

```
[考试状态] 进入考试：语文（ExamClock 1 行）→ 除白名单外全部静默
[考试静默] 已注册（优先级 -2147483648，开关=True，干跑=False，白名单=[B27C0AF3-…]）
[考试静默] 内部白名单放行（考试提醒）：来源=小橙看班联动（6f1b2c3d-…）
[考试静默] 已拦截：来源=未知提供方（11111111-2222-3333-4444-555555555555）
[考试静默] 白名单放行：来源=地震预警（b27c0af3-c917-44de-a61d-8010c3f3fb92）
[考试静默] 本插件提醒已抑制（考试中，科目=语文）：考试模式 / 自检·普通消息（应被抑制）
[考试自检] 普通消息发送结果=False（False=已在发送前被考试静默抑制）
```

- 考试提醒本身：放行 ✅
- 第三方普通来源：拦截 ✅（未显示）
- 地震预警：放行 ✅
- 本插件普通消息：发送前 `False`，请求都没创建 ✅

构建：`dotnet build -c Release`，0 warning / 0 error。

## 配置

无需新增配置。保持：

```json
{
  "examDndEnabled": true,
  "examDndWhitelistProviderGuids": ["B27C0AF3-C917-44DE-A61D-8010C3F3FB92"],
  "examDndDryRun": false,
  "examDndForceActive": false,
  "examDndSelfTest": false
}
```

- `examDndSelfTest=true` 仅联调用：开机 8 秒后投递两条测试提醒，并验证本插件普通消息被抑制。
- `messageDatabasePath` 留空时自动找 `inArt_PC` 进程目录与 `D:\inArtBoard\Data.idb` 等固定路径。

## 升级

覆盖安装 `XiaoChengLink.cipx`，重启 ClassIsland 一次。配置与课表不受影响。

> 版本说明：原计划的「v2.1.1」已被 2026-11-15 的清单修复占用，故本次功能补丁为 **v2.1.2**。
