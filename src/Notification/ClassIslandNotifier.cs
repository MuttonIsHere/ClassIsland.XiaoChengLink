// ─── ClassIslandNotifier —— 提醒发送的薄封装 ────────────────────────────────
// 实际发提醒的是三个 XiaoCheng*NotificationProvider（通过 DI 注入；provider 由
// services.AddNotificationProvider<T>() 注册，并在 Plugin.Initialize 里改造成可注入的单例，
// 详见 Plugin.cs 的 AddSharedNotificationProvider 注释）。
//
// v2.1.5：
//   · 按类别选择官方提醒提供方：消息提醒 / 语音对讲 / 考试提醒，三者在 ClassIsland「提醒」设置里
//     各自拥有独立选项卡（可分别设置语音、音效、强调特效、置顶等）；
//   · 支持 SendMaskOnly：只创建遮罩（Mask）不创建正文（Overlay），语音对讲使用；
//   · 统一 try/catch + 异步超时，发送失败只记 Error，不把异常抛给监控循环/宿主。

using System;
using System.Threading;
using System.Threading.Tasks;
using XiaoChengLink.Logging;
using XiaoChengLink.Monitoring;

namespace XiaoChengLink.Notification;

/// <summary>提醒类别：对应三个独立的 ClassIsland 提醒提供方。</summary>
public enum NotificationCategory
{
    /// <summary>消息提醒（消息窗口 / 数据库新消息）。</summary>
    Message = 0,

    /// <summary>语音对讲（开始/结束，仅遮罩无正文）。</summary>
    Voice = 1,

    /// <summary>考试提醒（开始/15 分/5 分/结束）。</summary>
    Exam = 2,
}

/// <summary>ClassIsland 提醒发送封装。</summary>
public sealed class ClassIslandNotifier
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    private readonly XiaoChengMessageNotificationProvider _messageProvider;
    private readonly XiaoChengVoiceNotificationProvider _voiceProvider;
    private readonly XiaoChengExamNotificationProvider _examProvider;
    private readonly MonitorOptions _options;
    private readonly ExamStateService _examState;

    public ClassIslandNotifier(
        XiaoChengMessageNotificationProvider messageProvider,
        XiaoChengVoiceNotificationProvider voiceProvider,
        XiaoChengExamNotificationProvider examProvider,
        MonitorOptions options,
        ExamStateService examState)
    {
        _messageProvider = messageProvider;
        _voiceProvider = voiceProvider;
        _examProvider = examProvider;
        _options = options;
        _examState = examState;
    }

    /// <summary>同步发送：正文 overlayText，遮罩（标题）maskText 为空时用默认标题。</summary>
    public bool Send(
        string overlayText,
        string? maskText = null,
        string? colorHex = null,
        bool bypassExamDnd = false,
        NotificationCategory category = NotificationCategory.Message)
    {
        if (ShouldSuppressByExam(overlayText, maskText, bypassExamDnd, category))
        {
            return false;
        }

        try
        {
            var provider = GetProvider(category);
            provider.Notify(
                ResolveMaskText(maskText),
                overlayText,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd || category == NotificationCategory.Exam);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送 ClassIsland 提醒失败（同步）", ex);
            return false;
        }
    }

    /// <summary>同步发送“仅遮罩、无正文”的提醒（语音对讲使用）。</summary>
    public bool SendMaskOnly(
        string maskText,
        string? colorHex = null,
        NotificationCategory category = NotificationCategory.Voice,
        bool bypassExamDnd = false)
    {
        if (ShouldSuppressByExam(null, maskText, bypassExamDnd, category))
        {
            return false;
        }

        try
        {
            var provider = GetProvider(category);
            provider.Notify(
                ResolveMaskText(maskText),
                null,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd || category == NotificationCategory.Exam);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送 ClassIsland 遮罩提醒失败（同步）", ex);
            return false;
        }
    }

    /// <summary>异步发送，带超时与异常兜底；失败/超时返回 false。</summary>
    public async Task<bool> SendAsync(
        string overlayText,
        string? maskText = null,
        CancellationToken cancellationToken = default,
        string? colorHex = null,
        bool bypassExamDnd = false,
        NotificationCategory category = NotificationCategory.Message)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ShouldSuppressByExam(overlayText, maskText, bypassExamDnd, category))
        {
            return false;
        }

        try
        {
            var provider = GetProvider(category);
            var sendTask = provider.NotifyAsync(
                ResolveMaskText(maskText),
                overlayText,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd || category == NotificationCategory.Exam);

            return await AwaitWithTimeoutAsync(sendTask, cancellationToken).ConfigureAwait(false);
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

    /// <summary>异步发送“仅遮罩、无正文”的提醒（语音对讲使用），带超时与异常兜底。</summary>
    public async Task<bool> SendMaskOnlyAsync(
        string maskText,
        string? colorHex = null,
        CancellationToken cancellationToken = default,
        NotificationCategory category = NotificationCategory.Voice,
        bool bypassExamDnd = false)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ShouldSuppressByExam(null, maskText, bypassExamDnd, category))
        {
            return false;
        }

        try
        {
            var provider = GetProvider(category);
            var sendTask = provider.NotifyAsync(
                ResolveMaskText(maskText),
                null,
                _options.MaskDurationSeconds,
                _options.NotificationDurationSeconds,
                colorHex,
                bypassExamDnd || category == NotificationCategory.Exam);

            return await AwaitWithTimeoutAsync(sendTask, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送 ClassIsland 遮罩提醒失败（异步）", ex);
            return false;
        }
    }

    private static async Task<bool> AwaitWithTimeoutAsync(Task sendTask, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(sendTask, Task.Delay(SendTimeout, cancellationToken)).ConfigureAwait(false);
        if (completed != sendTask)
        {
            PluginLog.Error("发送 ClassIsland 提醒超时（5s 内宿主未完成入队）");
            return false;
        }

        await sendTask.ConfigureAwait(false);
        return true;
    }

    private XiaoChengNotificationProviderBase GetProvider(NotificationCategory category)
    {
        return category switch
        {
            NotificationCategory.Voice => _voiceProvider,
            NotificationCategory.Exam => _examProvider,
            _ => _messageProvider,
        };
    }

    private bool ShouldSuppressByExam(
        string? overlayText,
        string? maskText,
        bool bypassExamDnd,
        NotificationCategory category)
    {
        // 考试提醒自身永远不受考试静默影响；其它类别在考试中一律拦截。
        if (bypassExamDnd || category == NotificationCategory.Exam)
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

            var mask = string.IsNullOrWhiteSpace(maskText) ? DefaultMaskText : maskText;
            var body = string.IsNullOrWhiteSpace(overlayText) ? "（仅遮罩）" : Shorten(overlayText);
            PluginLog.Info(
                $"[考试静默] 本插件提醒已抑制（考试中，科目={snapshot.Course}，类别={category}）：{mask} / {body}");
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
