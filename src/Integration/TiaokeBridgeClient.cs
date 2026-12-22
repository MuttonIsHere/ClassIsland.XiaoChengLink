using System;
using System.Reflection;
using XiaoChengLink.Logging;

namespace XiaoChengLink.Integration;

/// <summary>
/// 把「小橙看班」里读到的消息正文转发给「QQ 调课同步」插件（QqClassSync），
/// 让老师在小橙看班发「下午第三节语文改数学」也能触发大屏改课表。
///
/// 为什么用反射而不是直接引用对方 DLL：
///   - 两个插件独立发布，直接引用会让任意一方改名/升级都导致另一方加载失败；
///   - 按约定的类型名在已加载程序集里查找，找不到就静默跳过（只偶尔记一条日志），
///     完全不影响本插件原有功能。
///
/// 约定（由 QqClassSync 提供）：
///   类型：QqClassSync.Bridge.TiaokeBridge
///   方法：public static bool Submit(string text, string source)
/// </summary>
public sealed class TiaokeBridgeClient
{
    private const string BridgeTypeName = "QqClassSync.Bridge.TiaokeBridge";
    private const string SourceLabel = "小橙看班";

    private static readonly TimeSpan MissLogInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(10);

    private readonly object _dedupeLock = new();
    private readonly Dictionary<string, DateTime> _recentKeys = new(StringComparer.Ordinal);
    private MethodInfo? _submit;
    private DateTime _lastMissLogUtc = DateTime.MinValue;

    /// <summary>
    /// 提交一条消息正文。返回是否成功交给调课插件。
    /// </summary>
    /// <param name="content">消息正文。</param>
    /// <param name="sender">发送人（用于去重，可空）。</param>
    /// <param name="time">消息时间（用于去重，可空）。</param>
    public bool TrySubmit(string? content, string? sender = null, string? time = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        // 同一条数据库记录可能被多次读到（窗口触发 + 30 秒兜底轮询会反复读到同一条）：
        // 用「时间 + 发送人 + 正文」做去重键，按集合记录 10 分钟，既不会重复执行，
        // 也不会因为只记最后一条而把并发的多条通知互相覆盖。
        var key = $"{time}|{sender}|{content.Trim()}";
        var now = DateTime.UtcNow;
        lock (_dedupeLock)
        {
            PruneRecentKeys(now);
            if (_recentKeys.TryGetValue(key, out var sentAt) && now - sentAt < DedupeWindow)
            {
                return false;
            }
        }

        if (_submit is null && !TryResolveBridge())
        {
            if (DateTime.UtcNow - _lastMissLogUtc > MissLogInterval)
            {
                _lastMissLogUtc = DateTime.UtcNow;
                PluginLog.Info("[调课中枢] 未检测到「不想换课表」插件（QqClassSync），小橙看班调课联动暂不生效。");
            }

            return false;
        }

        try
        {
            var result = _submit!.Invoke(null, new object?[] { content, SourceLabel });
            if (result is true)
            {
                lock (_dedupeLock)
                {
                    _recentKeys[key] = DateTime.UtcNow;
                }

                PluginLog.Info(
                    $"[调课中枢] 已把消息正文转发给「不想换课表」：sender=「{Truncate(sender, 30)}」" +
                    $" content=「{Truncate(content, 100)}」（来源：小橙看班）。");
                return true;
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("[调课中枢] 转发给「不想换课表」失败：" + ex.GetType().Name);
        }

        return false;
    }

    private void PruneRecentKeys(DateTime now)
    {
        if (_recentKeys.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var pair in _recentKeys)
        {
            if (now - pair.Value >= DedupeWindow)
            {
                (expired ??= new List<string>()).Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _recentKeys.Remove(key);
            }
        }
    }

    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= maxChars ? oneLine : oneLine[..maxChars] + "...";
    }

    /// <summary>在已加载程序集里查找桥接类型（找到后缓存 MethodInfo）。</summary>
    private bool TryResolveBridge()
    {
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? type;
                try
                {
                    type = assembly.GetType(BridgeTypeName, throwOnError: false);
                }
                catch
                {
                    continue;
                }

                if (type is null)
                {
                    continue;
                }

                var method = type.GetMethod(
                    "Submit",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(string), typeof(string) },
                    null);

                if (method is not null && method.ReturnType == typeof(bool))
                {
                    _submit = method;

                    var version = type
                        .GetProperty("ContractVersion", BindingFlags.Public | BindingFlags.Static)?
                        .GetValue(null)?.ToString();

                    if (string.IsNullOrWhiteSpace(version))
                    {
                        PluginLog.Info("[调课中枢] 已连接「不想换课表」，但对方未声明契约版本（可能是旧版），仍尝试转发。");
                    }
                    else
                    {
                        PluginLog.Info($"[调课中枢] 调课联动已连接「不想换课表」插件（契约版本 {version}）。");
                    }

                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("查找「不想换课表」插件失败：" + ex.GetType().Name);
        }

        return false;
    }
}
