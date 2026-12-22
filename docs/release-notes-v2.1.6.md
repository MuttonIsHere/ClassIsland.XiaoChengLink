# XiaoChengLink v2.1.6 — 调课联动转发可靠性修复

配合「不想换课表（QqClassSync）v2.2.4」使用：学校电脑上老师发的小橙看班通知没有被识别，排查发现联动链路有几处会漏消息，本次一起修掉。

## 改动

- `read-message.ps1`：
  - 返回新鲜窗口内**全部**消息（`messages` 数组，时间升序，最多 20 条）；顶层 `table/sender/content/time` 仍为最新一条，兼容旧读取方；
  - `ClassNotice` / `HomeWork` 优先用 `Addtime` 取时间，再回退 `BeginTime`。
- `LocalMessageReader`：
  - `Read` 的 `freshnessOverrideSeconds` 会真正传给脚本（以前只影响解析提示，脚本仍用 30 秒）；
  - `MessageReadResult.Messages` 返回全部消息，`Message` 保持最新一条。
- `WindowTextMonitor`：
  - 窗口触发读到多条新鲜消息时逐条转发给调课插件；
  - 兜底轮询改为查全部消息表（不再用 `windows[0]` 选表），并应用 3 倍轮询周期的新鲜度。
- `TiaokeBridgeClient`：
  - 去重改为 10 分钟 key 集合（`时间|发送人|正文`），重复轮询不重复执行，也不会互相覆盖并发的多条通知；
  - 转发日志打印发送人与正文摘要（截断），日志里改叫「不想换课表」。

## 验证

- 构建：0 warning / 0 error；`XiaoChengLink.cipx` 181,375 B，SHA256 `c5bfe634f6c3bd25b973ccde9f5e9448f080456ce358d17d833b578365381600`；DLL SHA256 `c677e40fee4c7e2f98163f3ba745075747f04d4a2fe01ad0d792030e098a4b49`。
- 兜底轮询仅在 `inArt_PC` 进程运行时执行，小橙看班未启动时不再每 30 秒误报「数据库正文读取失败」。
- 多消息脚本实测：临时库副本插入两条 `ClassNotice`，返回两条且升序正确。
- 宿主日志确认加载 `小橙看班联动(xiaocheng.link,2.1.6.0)`。

## 升级

与 QqClassSync v2.2.4 一起更新并重启 ClassIsland。
