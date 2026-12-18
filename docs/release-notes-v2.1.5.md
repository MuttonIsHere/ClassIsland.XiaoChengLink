# v2.1.5 — 消息误报修复 · 语音对讲纯遮罩 · 独立提醒设置

> 对应反馈：
> 1) 点开小橙看班菜单/功能会被识别成新消息并弹 ClassIsland 提醒；
> 2) 语音对讲只需要遮罩文字「老师正在说话」/「对讲已结束」，不要正文；
> 3) 在 ClassIsland 官方「提醒」设置里给消息提醒、语音对讲分别提供独立设置。

## 1. 消息误报修复（三道闸）

旧版默认 `windowClassPatterns = ["^FMTfrm","^TForm","^Tfrm"]`、`windowTitlePatterns = ["消息提醒","班级课表","老师"]`，
`FMTfrmClassCourse`（班级课表）、设置页、老师列表等普通窗体也会命中；一旦出现/画面变化就弹提醒，
即使数据库没有新消息也会带「正文读取失败」照样弹。

新逻辑：

- **只认消息窗体**：`restrictToMessageWindows=true`（默认），只允许
  `FMTfrmMessageCenter`（消息提醒）与 `FMTfrmText2Voice`（全屏播报）；
  菜单、设置、班级课表、老师列表等窗体全部忽略。
- **必须有新鲜数据库消息**：`requireFreshDatabaseMessage=true`（默认），窗口事件只负责触发查库；
  无新鲜消息时只写 `[消息校验] 忽略…` 日志，不创建 `NotificationRequest`。
  考虑到画面刷新可能先于写库，最多重试 2 次（各 700ms）。
- **按消息去重**：`messageDedupeSeconds=120`，同一 `表+时间+发送人+正文` 只提醒一次；
  多条窗口触发合并为一条提醒。窗口级冷却在严格模式下不再拦截紧随其后的第二条真实消息。
- 新默认（新安装）：`windowTitlePatterns=["^消息提醒$","^全屏播报$"]`、
  `windowClassPatterns=["^FMTfrmMessageCenter$","^FMTfrmText2Voice$"]`。
  旧配置即使仍是宽泛的 `^FMTfrm`，也会被代码层 `restrictToMessageWindows` 二次过滤。

## 2. 语音对讲只显示遮罩（无正文）

- 开始：遮罩 `老师正在说话`（红 `#EF4444`）
- 结束：遮罩 `对讲已结束`（绿 `#10B981`）
- `ClassIslandNotifier.SendMaskOnlyAsync` → 提供方 `BuildRequest(overlayText=null)` →
  `NotificationRequest.OverlayContent = null`，宿主 `MainWindowLine` 在遮罩结束后直接收尾，不再显示正文区域。
- 配置项：`voiceIntercomStartNotificationText` / `voiceIntercomEndNotificationText`，均为遮罩文字。

## 3. ClassIsland「提醒」独立设置

拆成 3 个官方 `NotificationProviderBase`（各有独立 GUID、名称、设置卡片）：

| 提供方 | GUID | 说明 |
|---|---|---|
| 小橙看班 · 消息提醒 | `6F1B2C3D-4E5F-4A6B-8C7D-9E0F1A2B3C4D`（沿用） | 新消息提醒 |
| 小橙看班 · 语音对讲 | `7A2B3C4D-5E6F-4A7B-8C9D-0E1F2A3B4C5D` | 开始/结束，仅遮罩 |
| 小橙看班 · 考试提醒 | `8B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E` | 考试四阶段提醒 |

在 ClassIsland `设置 → 提醒` 中可分别为三者开启「对此提醒来源启用特殊高级设置」，独立配置：
提醒语音、强调特效、提醒音效/音效文件、置顶等。原有消息提醒的 GUID 不变，历史设置保留。

## 4. 考试静默注册稳健性

`ExamDndConsumer.StartAsync` 改为在 Avalonia UI 线程注册并最多重试 8 次（间隔 500ms），
规避启动期多插件并发修改 `RegisteredConsumers` 导致的 `Collection was modified` /
`Call from invalid thread`。

## 验证

- `dotnet build -c Release`：0 warning / 0 error。
- LogicProbe（反射调用编译产物）全部通过：
  - 9 个窗体判定：`FMTfrmMessageCenter/消息提醒`、`FMTfrmText2Voice/全屏播报` → 允许；
    `FMTfrmClassCourse/班级课表`、`FMTfrmSettings/设置`、`FMTfrmTeacher/老师`、`TFormMenu/菜单` → 忽略。
  - 消息去重：相同 key 命中、不同 key 不命中。
  - 3 个提供方均带唯一 GUID 与中文名称。
  - `BuildRequest`：`overlayText=null` 时 `OverlayContent == null`；有正文时非 null。
- 真机验证（2026-12-18 23:55 宿主重启加载带新逻辑的构建，日志 `log-2026-12-18-23-55-42-1.log`）：
  - 宿主注册 3 个提供方：`小橙看班 · 消息提醒`（6f1b2c3d…）、`小橙看班 · 语音对讲`（7a2b3c4d…）、`小橙看班 · 考试提醒`（8b3c4d5e…）。
  - `[考试静默] 已注册（优先级 -2147483648…）`，无 `Collection was modified` / `Call from invalid thread`。
  - 模拟菜单窗体 `FMTfrmClassCourse/班级课表` 出现：无提醒、日志无 `提醒已入队`。
  - 模拟 `FMTfrmMessageCenter/消息提醒` 出现且测试库 `ClassNotice` 有新鲜消息：日志
    `数据库正文：table=ClassNotice … sender=「Tester」 content=「Fresh test message」`、
    `提醒已入队（新消息，仅一条）：mask=「小橙看班」正文=「【班级通知】Tester：Fresh test message」`。
  - 无新鲜消息时：`[消息校验] 忽略 1 条窗口触发：未发现新鲜数据库消息`，不弹提醒。
  - 模拟 `FMTfrmSpeaker/ReviewPop` 语音窗口：开始 `语音对讲提醒已入队（仅遮罩，无正文）：开始「老师正在说话」`，
    结束 `语音对讲提醒已入队（仅遮罩，无正文）：结束「对讲已结束」`。
- 本机 ClassIsland 当前以管理员权限运行，当前会话无权结束进程；最终 v2.1.5 DLL 已替换到插件目录，
  **重启一次 ClassIsland 即加载 v2.1.5**（旧 DLL 保留为 `XiaoChengLink.dll.v215test.bak` / `v214.bak`）。

## 产物

- `XiaoChengLink.cipx` 180,986 B，
  SHA256 `9013956007F78BA9D14D2F512CD2EDBE0BA0C625457E74E3F91E9A94179F51CE`
- 配置样例：`settings.sample.json` 已包含新字段
- 升级：覆盖安装 `XiaoChengLink.cipx`，重启 ClassIsland 一次。配置与课表不受影响。
