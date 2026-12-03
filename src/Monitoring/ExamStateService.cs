// ─── ExamStateService —— 考试状态（事件驱动 + 发提醒前强制查库）──────────────
// 为什么重写：
//   旧版 ExamMonitor 每 20 秒读一次库，ExamDndConsumer 只看 ExamModeState 缓存。
//   考试刚开始 / 轮询失败时缓存仍是「未考试」，拦截器直接放行——这就是大屏失控的根因。
//
// 新机制：
//   1) FileSystemWatcher 盯 Data.idb：考试开始/结束写库后 ~1 秒内刷新状态；
//   2) 20 秒兜底轮询（事件丢失/网络盘等异常场景）；
//   3) 任何要发提醒/拦截提醒的代码都可调用 EnsureFresh(maxAge)：
//        - 状态在 maxAge 内 → 直接用；
//        - 过期 → 同步重新读库（跳过缓存，满足“发提醒前必须查库”）；
//   4) 读取失败不改变上一次的 Active 状态，只记 WARN（避免库临时锁住时误放行）。
//
// 注意：Refresh 会启动 32 位 PowerShell（约 0.3–1.5 秒），调用方要接受同步阻塞；
//       事件驱动正常工作时，EnsureFresh 基本都命中缓存，不会频繁阻塞。

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using XiaoChengLink.Logging;

namespace XiaoChengLink.Monitoring;

public sealed class ExamStateService : IHostedService, IDisposable
{
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HeartbeatLogInterval = TimeSpan.FromMinutes(10);

    private readonly ExamClockReader _reader;
    private readonly object _gate = new();

    private ExamSnapshot? _latest;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private Timer? _fallbackTimer;
    private string _watchedDirectory = "";
    private DateTime _lastFailureLogUtc = DateTime.MinValue;
    private DateTime _lastHeartbeatLogUtc = DateTime.MinValue;

    public ExamStateService(ExamClockReader reader)
    {
        _reader = reader;
    }

    /// <summary>最近一次成功/失败快照（可能为 null：尚未读过）。</summary>
    public ExamSnapshot? Latest => Volatile.Read(ref _latest);

    /// <summary>最近一次快照是否处于考试中。</summary>
    public bool IsActive => Latest?.Active == true;

    /// <summary>
    /// 保证拿到不超过 maxAge 的状态；过期则同步查库。
    /// force=true 时无条件查库（用于“发提醒前必须实时校验”）。
    /// </summary>
    public ExamSnapshot EnsureFresh(TimeSpan maxAge, bool force = false)
    {
        var snapshot = Volatile.Read(ref _latest);
        if (!force && snapshot is not null && DateTime.UtcNow - snapshot.CheckedAtUtc <= maxAge)
        {
            return snapshot;
        }

        return Refresh(force ? TimeSpan.Zero : maxAge, force);
    }

    /// <summary>同步查库并更新状态；失败时保留旧状态。</summary>
    public ExamSnapshot Refresh(TimeSpan? recheckAge = null, bool force = false)
    {
        lock (_gate)
        {
            if (!force && recheckAge is { } age)
            {
                var current = Volatile.Read(ref _latest);
                if (current is not null && DateTime.UtcNow - current.CheckedAtUtc <= age)
                {
                    return current;
                }
            }

            var snapshot = _reader.Read(force);
            var previous = Volatile.Read(ref _latest);
            Volatile.Write(ref _latest, snapshot);

            if (snapshot.Success)
            {
                LogSuccess(snapshot, previous);
                EnsureWatcher(snapshot.DatabasePath);
            }
            else
            {
                LogFailure(snapshot, previous);
            }

            return snapshot;
        }
    }

    private void LogSuccess(ExamSnapshot snapshot, ExamSnapshot? previous)
    {
        var rows = snapshot.Rows.Count;
        var path = snapshot.DatabasePath ?? "?";

        if (previous is null || previous.Active != snapshot.Active)
        {
            if (snapshot.Active)
            {
                PluginLog.Info($"[考试状态] 进入考试：{snapshot.Course}（ExamClock {rows} 行，库={path}）→ 除白名单外全部静默");
            }
            else if (previous?.Active == true)
            {
                PluginLog.Info($"[考试状态] 考试结束（ExamClock {rows} 行，库={path}）→ 恢复提醒");
            }
            else
            {
                PluginLog.Info($"[考试状态] 当前无考试（ExamClock {rows} 行，库={path}）");
            }

            _lastHeartbeatLogUtc = DateTime.UtcNow;
            return;
        }

        if (!snapshot.Active && DateTime.UtcNow - _lastHeartbeatLogUtc >= HeartbeatLogInterval)
        {
            _lastHeartbeatLogUtc = DateTime.UtcNow;
            PluginLog.Info($"[考试状态] 无考试（ExamClock {rows} 行，库={path}，最近检查 {snapshot.CheckedAtUtc.ToLocalTime():HH:mm:ss}）");
        }
    }

    private void LogFailure(ExamSnapshot snapshot, ExamSnapshot? previous)
    {
        if (DateTime.UtcNow - _lastFailureLogUtc < FailureLogInterval)
        {
            return;
        }

        _lastFailureLogUtc = DateTime.UtcNow;
        var kept = previous is null ? "无历史状态" : previous.Active ? "沿用「考试中」" : "沿用「未考试」";
        PluginLog.Warn($"[考试状态] 读取失败：{snapshot.Error}（{kept}，将用通知到达时的强制查库兜底）");
    }

    private void EnsureWatcher(string? databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            return;
        }

        string directory;
        try
        {
            directory = Path.GetDirectoryName(databasePath) ?? "";
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(directory) ||
            (_watcher is not null && string.Equals(directory, _watchedDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        DisposeWatcher();

        try
        {
            var watcher = new FileSystemWatcher(directory, "Data.idb")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            watcher.Changed += OnDatabaseChanged;
            watcher.Created += OnDatabaseChanged;
            watcher.Renamed += OnDatabaseChanged;
            watcher.Deleted += OnDatabaseChanged;
            watcher.Error += (_, args) => PluginLog.Warn("[考试状态] 数据库监视异常：" + args.GetException().GetType().Name);

            _watcher = watcher;
            _watchedDirectory = directory;
            PluginLog.Info($"[考试状态] 已监视考试数据库变化：{databasePath}（写入后自动刷新，另有 20s 兜底）");
        }
        catch (Exception ex)
        {
            PluginLog.Warn("[考试状态] 启动数据库监视失败（改用 20s 兜底轮询）：" + ex.GetType().Name);
        }
    }

    private void OnDatabaseChanged(object sender, FileSystemEventArgs args)
    {
        try
        {
            _debounceTimer?.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // 插件正在停止。
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        try
        {
            // 文件变化：必须强制重读，不能只看文件指纹缓存。
            Refresh(force: true);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("[考试状态] 事件刷新失败：" + ex.GetType().Name);
        }
    }

    private void OnFallbackElapsed(object? state)
    {
        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            PluginLog.Warn("[考试状态] 兜底刷新失败：" + ex.GetType().Name);
        }
    }

    // ── IHostedService ──────────────────────────────────────────────────────

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _fallbackTimer = new Timer(OnFallbackElapsed, null, FallbackPollInterval, FallbackPollInterval);

        // 首次读取放到后台，避免拖慢宿主启动（状态未就绪时，EnsureFresh 会强制查库）。
        _ = Task.Run(() =>
        {
            try
            {
                Refresh();
            }
            catch (Exception ex)
            {
                PluginLog.Warn("[考试状态] 首次读取失败：" + ex.GetType().Name);
            }
        }, CancellationToken.None);

        PluginLog.Info("[考试状态] 服务已启动（事件驱动 + 20s 兜底 + 通知到达强制查库）");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeWatcher();
        try { _debounceTimer?.Dispose(); } catch { }
        try { _fallbackTimer?.Dispose(); } catch { }
        _debounceTimer = null;
        _fallbackTimer = null;
        return Task.CompletedTask;
    }

    private void DisposeWatcher()
    {
        if (_watcher is null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnDatabaseChanged;
            _watcher.Created -= OnDatabaseChanged;
            _watcher.Renamed -= OnDatabaseChanged;
            _watcher.Deleted -= OnDatabaseChanged;
            _watcher.Dispose();
        }
        catch
        {
            // 忽略。
        }

        _watcher = null;
        _watchedDirectory = "";
    }

    public void Dispose()
    {
        DisposeWatcher();
        try { _debounceTimer?.Dispose(); } catch { }
        try { _fallbackTimer?.Dispose(); } catch { }
    }
}
