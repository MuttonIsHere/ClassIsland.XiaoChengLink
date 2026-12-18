# v2.1.4 — 图标重绘：Apple 风格玻璃屏幕 × 发光信号

> 仅图标与版本号变更；考试静默、调课、语音对讲代码与 v2.1.2 完全一致。

## 新图标

- 256×256 透明 PNG（`icon.png`，56,569 B）
- 矢量源：`icon.svg`（5,002 B，所有曲线/圆角均为 SVG Path/Arc）
- 设计方向：现代拟物 / 渐变风（Apple 风格）
  - 橙色渐变圆角底（`#FFC078 → #FB923C → #F97316 → #C2410C`），带柔和高光、底部阴影与外侧投影
  - 深色玻璃质感屏幕（`#3B414B → #1B1F26 → #090B0E`），带顶部高光、斜向玻璃反射、内描边
  - 发光青色眼睛（`#FFFFFF → #A5F3FC`，外加 `#67E8F9` 光晕）
  - 右侧两道奶油白信号弧线，表示班级大屏与老师指令的连接
  - 无电缆尾巴、无卡通耳朵、无拟人嘴部
- 小尺寸检查：48×48 主体清晰；24×24 仍可辨认“深色屏幕 + 发光眼睛”。

## 考试静默确认

本次未改动考试静默代码，v2.1.2 的修复全部保留：

- `ExamDndConsumer` 优先级 `int.MinValue`，`Accepts`/`Receive` 双重实时校验
- `ExamStateService`：`FileSystemWatcher` + 20s 兜底 + 通知到达强制查库
- 本插件发送前强制查库，考试中直接 return
- 考试提醒走 `ExamDndBypass` 瞬时旁路；普通消息仍按来源 GUID 拦截
- 白名单仅地震预警 `B27C0AF3-C917-44DE-A61D-8010C3F3FB92`

回归验证（2026-12-04）：

- `ExamProbe` 读取测试库：`success=True active=True`，两行考试时间解析正确
- `dotnet build -c Release`：0 warning / 0 error
- 宿主重启日志：`小橙看班联动(xiaocheng.link,2.1.4.0)`，考试状态服务正常，无 ERROR

## 产物

- GitHub Release（CI 构建，不含 PDB）：`XiaoChengLink.cipx` 162,981 B，
  SHA256 `2BABCBEFC9B4833A9F865852BABF1403C222AA946C493D772830F1309E51143F`
- 本地开发包（含 PDB，E 盘交付）：175,574 B，
  SHA256 `7CE364D9FB4ED09B039681787BF8B8129BAC8E74B0BAF81005CDA4A450C4E3F1`
- 包内 `icon.png` SHA256：`9DA4CF53A4A624B0C7ADFF93B74BC01FEEDCA84A6577B12C37FA0793965B1EA1`
- 包内 `manifest.yml`：`version: 2.1.4.0`

## 升级

覆盖安装 `XiaoChengLink.cipx`，重启 ClassIsland 一次。配置、课表、调课日志均不受影响。
