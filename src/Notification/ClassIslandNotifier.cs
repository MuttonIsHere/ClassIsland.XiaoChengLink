// ─── ClassIslandNotifier —— 提醒发送的薄封装 ────────────────────────────────
// 实际发提醒的是 XiaoChengNotificationProvider（通过 DI 注入；provider 由
// services.AddNotificationProvider<T>() 注册，并在 Plugin.Initialize 里改造成可注入的单例，
// 详见 Plugin.cs 的 AddSharedNotificationProvider 注释）。
//
// 本类职责：
//   · 组装/发送提醒（Mask=标题，Overlay=正文），时长来自 MonitorOptions；
//   · 统一 try/catch：发送失败只记 Error 日志并返回 false，绝不把异常抛给监控循环/宿主；
//   · 异步发送带超时（宿主若未及时响应，不阻塞监控轮询）。
//
// 【需实测】
//   · 从 BackgroundService 后台线程调用 ShowNotification/ShowNotificationAsync 是否安全；
//   · 真机上提醒是否按预期显示（Mask 3s + Overlay 8s）。

using System;
using System.Threading;
using System.Threading.Tasks;
using XiaoChengLink.Logging;
using XiaoChengLink.Monitoring;

namespace XiaoChengLink.Notification;

/// <summary>ClassIsland 提醒发送封装。</summary>
public sealed class ClassIslandNotifier
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    private readonly XiaoChengNotificationProvider _provider;
    private readonly MonitorOptions _options;
    private readonly ExamStateService _examState;

    public ClassIslandNotifier(
        XiaoChengNotificationProvider provider,
        MonitorOptions options,
        ExamStateService examState)
    {
        _provider = provider;
        _options = options;
        _examState = examState;
    }

    /// <summary>同步发送：正文 overlayText，遮罩（标题）maskText 为空时用默认标题。</summary>
    public bool Send(string overlayText, string? maskText = null, string? colorHex = null, bool bypassExamDnd = false)
    {
        if (ShouldSuppressByExam(overlayText, maskText, bypassExamDnd))
        {
            return false;
        }

        try
        {
            _provider.Notify(
                ResolveMaskText(maskText),
                overlayText,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送 ClassIsland 提醒失败（同步）", ex);
            return false;
        }
    }

    /// <summary>异步发送，带超时与异常兜底；失败/超时返回 false。</summary>
    public async Task<bool> SendAsync(
        string overlayText,
        string? maskText = null,
        CancellationToken cancellationToken = default,
        string? colorHex = null,
        bool bypassExamDnd = false)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ShouldSuppressByExam(overlayText, maskText, bypassExamDnd))
        {
            return false;
        }

        try
        {
            var sendTask = _provider.NotifyAsync(
                ResolveMaskText(maskText),
                overlayText,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd);

            var completed = await Task.WhenAny(sendTask, Task.Delay(SendTimeout, cancellationToken)).ConfigureAwait(false);
            if (completed != sendTask)
            {
                PluginLog.Error("发送 ClassIsland 提醒超时（5s 内宿主未完成入队）");
                return false;
            }

            await sendTask.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送 ClassIsland 提醒失败（异步）", ex);
            return false;
        }
    }

    private bool ShouldSuppressByExam(string overlayText, string? maskText, bool bypassExamDnd)
    {
        if (bypassExamDnd)
        {
            return false;
        }

        try
        {
            // 强制查库（跳过缓存）：考试中直接 return，连 NotificationRequest 都不创建。
            var snapshot = _examState.EnsureFresh(TimeSpan.Zero, force: true);
            if (!snapshot.Active)
            {
                return false;
            }

            PluginLog.Info(
                $"[考试静默] 本插件提醒已抑制（考试中，科目={snapshot.Course}）：" +
                $"{(string.IsNullOrWhiteSpace(maskText) ? DefaultMaskText : maskText)} / {Shorten(overlayText)}");
            return true;
        }
        catch (Exception ex)
        {
            // 查库异常时沿用最后一次已知状态，宁可静默也不在考试中弹窗。
            var active = _examState.IsActive;
            PluginLog.Warn(
                "[考试静默] 发送前查库失败（" + ex.GetType().Name + "），" +
                (active ? "沿用「考试中」并抑制" : "沿用「未考试」并放行"));
            return active;
        }
    }

    private static string Shorten(string text)
    {
        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 80 ? oneLine : oneLine.Substring(0, 80) + "…";
    }

    private static string ResolveMaskText(string? maskText)
    {
        return string.IsNullOrWhiteSpace(maskText) ? DefaultMaskText : maskText.Trim();
    }

    private const string DefaultMaskText = "小橙看班联动";
}
