// ─── ExamMonitor —— 考试模式提醒（开始 / 15 分钟 / 5 分钟 / 结束）────────────
// v2.1.2 重构：
//   · 不再自己每 20 秒读库；状态由 ExamStateService 统一维护（事件驱动 + 兜底）；
//   · 本服务每 5 秒用「最新快照」评估阶段提醒，避免重复读库；
//   · 考试结束后 ExamClock 行可能被立即删除：保留活跃考试的结束时间，
//     行消失后仍能在 10 分钟窗口内补发「考试结束」；
//   · 所有提醒都带 bypassExamDnd=true —— 考试静默不能把自己插的考试提醒也吞掉。

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using XiaoChengLink.Logging;
using XiaoChengLink.Notification;

namespace XiaoChengLink.Monitoring;

public sealed class ExamMonitor : BackgroundService
{
    private static readonly TimeSpan EvaluateInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SnapshotMaxAge = TimeSpan.FromSeconds(15);

    private readonly ExamStateService _state;
    private readonly ClassIslandNotifier _notifier;
    private readonly MonitorOptions _options;
    private readonly HashSet<string> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime End, string Course)> _activeRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _gateSelfTestDone;

    public ExamMonitor(ExamStateService state, ClassIslandNotifier notifier, MonitorOptions options)
    {
        _state = state;
        _notifier = notifier;
        _options = options;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PluginLog.Info("考试监控启动：状态源=ExamClock 事件驱动，阶段评估=5s");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = _state.EnsureFresh(SnapshotMaxAge);
                if (snapshot.Success)
                {
                    Evaluate(snapshot, GetNow());
                }

                // 自检：验证「本插件普通消息」在发送前就被考试静默拦住（不是靠消费者兜底）。
                if (_options.ExamDndSelfTest && !_gateSelfTestDone)
                {
                    _gateSelfTestDone = true;
                    _ = RunGateSelfTestAsync();
                }
            }
            catch (Exception ex)
            {
                PluginLog.Debug("考试监控评估失败（已忽略）：" + ex.Message);
            }

            try
            {
                await Task.Delay(EvaluateInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Evaluate(ExamSnapshot snapshot, DateTime now)
    {
        var seenActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in snapshot.Rows)
        {
            var id = string.IsNullOrWhiteSpace(row.ExamGuid) ? row.Id : row.ExamGuid;
            if (string.IsNullOrWhiteSpace(id) || !row.TimesValid)
            {
                continue;
            }

            var course = string.IsNullOrWhiteSpace(row.Course) ? "未知科目" : row.Course.Trim();

            if (now >= row.BeginTime && now < row.EndTime)
            {
                seenActive.Add(id);
                lock (_gate)
                {
                    _activeRows[id] = (row.EndTime, course);
                }

                if (SendOnce(id + ":start"))
                {
                    Notify($"考试已开始，科目：{course}", "#EF4444");
                }
            }

            // 剩余 15 分：窗口 [end-15, end-5)，错过就不补，避免启动时连弹。
            if (now >= row.EndTime - TimeSpan.FromMinutes(15) &&
                now < row.EndTime - TimeSpan.FromMinutes(5) &&
                SendOnce(id + ":15"))
            {
                Notify("离考试结束还有15分钟，请注意掌控时间。", "#F59E0B");
            }

            if (now >= row.EndTime - TimeSpan.FromMinutes(5) &&
                now < row.EndTime &&
                SendOnce(id + ":5"))
            {
                Notify($"距离 {course} 科目结束还有 5 分钟，请检查答题卡", "#F59E0B");
            }

            // 行还在时，正常按结束时间发送。
            if (now >= row.EndTime &&
                now - row.EndTime <= TimeSpan.FromMinutes(10) &&
                SendOnce(id + ":end"))
            {
                Notify("考试结束，请立即停笔！", "#10B981");
            }
        }

        // 行已被删除（小橙看班考试结束后清表）：按最后一次活跃快照补发结束提醒。
        List<string>? disappeared = null;
        lock (_gate)
        {
            foreach (var pair in _activeRows)
            {
                if (seenActive.Contains(pair.Key))
                {
                    continue;
                }

                if (now >= pair.Value.End && now - pair.Value.End <= TimeSpan.FromMinutes(10))
                {
                    (disappeared ??= new List<string>()).Add(pair.Key);
                }
                else if (now - pair.Value.End > TimeSpan.FromMinutes(10))
                {
                    (disappeared ??= new List<string>()).Add(pair.Key);
                }
            }
        }

        if (disappeared is not null)
        {
            foreach (var id in disappeared)
            {
                (DateTime End, string Course) info;
                lock (_gate)
                {
                    if (!_activeRows.TryGetValue(id, out info))
                    {
                        continue;
                    }

                    _activeRows.Remove(id);
                }

                if (now >= info.End && now - info.End <= TimeSpan.FromMinutes(10) && SendOnce(id + ":end"))
                {
                    PluginLog.Info("考试结束（ExamClock 行已清理，按最后快照补发提醒）");
                    Notify("考试结束，请立即停笔！", "#10B981");
                }
            }
        }
    }

    private bool SendOnce(string key)
    {
        lock (_gate)
        {
            return _sent.Add(key);
        }
    }

    private void Notify(string text, string color)
    {
        PluginLog.Info("考试提醒：" + text);
        // bypassExamDnd=true：考试提醒本身必须能穿过考试静默；category=Exam 使用独立提供方/设置。
        _ = _notifier.SendAsync(text, "考试模式", CancellationToken.None, color, bypassExamDnd: true, category: NotificationCategory.Exam);
    }

    private async Task RunGateSelfTestAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(12));
        var sent = await _notifier
            .SendAsync("自检·普通消息（应被抑制）", "考试模式", CancellationToken.None)
            .ConfigureAwait(false);
        PluginLog.Info($"[考试自检] 普通消息发送结果={sent}（False=已在发送前被考试静默抑制）");
    }

    private static DateTime GetNow()    {
        // 测试钩子：XIAOCHENG_EXAM_NOW=yyyy-MM-dd HH:mm:ss
        var value = Environment.GetEnvironmentVariable("XIAOCHENG_EXAM_NOW");
        return DateTime.TryParse(value, out var parsed) ? parsed : DateTime.Now;
    }
}
