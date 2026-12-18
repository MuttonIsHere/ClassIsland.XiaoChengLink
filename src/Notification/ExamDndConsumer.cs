// ─── ExamDndConsumer —— 考试期间全宿主提醒静默（除白名单）────────────────────
// v2.1.2 修复三件事：
//   1) 优先级提到 int.MinValue，确保排在 MainWindowLine(-1) 和其它插件之前；
//   2) 不再读 ExamModeState 的 20 秒缓存：Accepts 与 Receive 都调用
//      ExamStateService.EnsureFresh(...)，状态过期就同步查 ExamClock；
//   3) 拦截时先取消 CompletedTokenSource（标记已完成、不再派发），再取消 ticket
//      让正在播放的提醒立即停住——只 Cancel 票据会被宿主重新排队（等于没拦）。
//
// 白名单：默认只放行地震预警 B27C0AF3-C917-44DE-A61D-8010C3F3FB92。
// 第三方插件（EntertainingIsland / AIIsland / QQListener 等）只要走
// NotificationHostService.ShowNotification，就一定会经过这里。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Notification;
using ClassIsland.Shared;
using Microsoft.Extensions.Hosting;
using XiaoChengLink.Logging;
using XiaoChengLink.Monitoring;

namespace XiaoChengLink.Notification;

public sealed class ExamDndConsumer : INotificationConsumer, IHostedService
{
    /// <summary>int.MinValue：宿主按 Priority 升序排列，数值最小者最先拿到提醒。</summary>
    private const int ConsumerPriority = int.MinValue;

    private static readonly Guid DefaultWhitelist = new("B27C0AF3-C917-44DE-A61D-8010C3F3FB92");

    // NotificationRequest 的成员是 internal：反射必须带 NonPublic；同时带上 Public 兼容未来版本。
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly PropertyInfo? SourceGuidProperty =
        typeof(NotificationRequest).GetProperty("NotificationSourceGuid", InstanceFlags);

    private static readonly PropertyInfo? SourceProperty =
        typeof(NotificationRequest).GetProperty("NotificationSource", InstanceFlags);

    private static readonly PropertyInfo? CompletedTokenSourceProperty =
        typeof(NotificationRequest).GetProperty("CompletedTokenSource", InstanceFlags);

    private readonly MonitorOptions _options;
    private readonly ExamStateService _examState;

    private INotificationHostService? _host;
    private MethodInfo? _showNotificationMethod;
    private volatile bool _passingThrough;
    private DateTime _lastStateLogUtc = DateTime.MinValue;
    private bool _reflectionWarned;

    public ExamDndConsumer(MonitorOptions options, ExamStateService examState)
    {
        _options = options;
        _examState = examState;
    }

    // ── INotificationConsumer ───────────────────────────────────────────────

    public int QueuedNotificationCount => 0;

    public bool AcceptsNotificationRequests
    {
        get
        {
            try
            {
                if (!_options.ExamDndEnabled || _host is null)
                {
                    return false;
                }

                if (_options.ExamDndForceActive)
                {
                    return !_passingThrough;
                }

                // 关键：最多 2 秒的缓存；过期立即同步查库，绝不靠 20 秒轮询的状态。
                var snapshot = _examState.EnsureFresh(TimeSpan.FromSeconds(2));
                if (!snapshot.Active)
                {
                    return false;
                }

                LogStateThrottled(snapshot);
                return !_passingThrough;
            }
            catch (Exception ex)
            {
                // 读取/判断异常时退回上一次已知状态，避免误放行考试中的提醒。
                PluginLog.Warn("[考试静默] 判断 Accepts 失败：" + ex.GetType().Name);
                return _examState.IsActive && !_passingThrough;
            }
        }
    }

    public void ReceiveNotifications(IReadOnlyList<NotificationPlayingTicket> notificationRequests)
    {
        // 收到票据后再校验一次：Accepts 与 Receive 之间可能已经考试开始/结束。
        var snapshot = _examState.EnsureFresh(TimeSpan.FromSeconds(1));
        var active = _options.ExamDndForceActive || snapshot.Active;

        foreach (var ticket in notificationRequests)
        {
            try
            {
                Handle(ticket, active);
            }
            catch (Exception ex)
            {
                PluginLog.Warn("[考试静默] 处理提醒失败：" + ex.GetType().Name);
            }
        }
    }

    private void Handle(NotificationPlayingTicket ticket, bool active)
    {
        var request = ticket.Request;
        var sourceGuid = ReadSourceGuid(request);
        var sourceName = ReadSourceName(request) ?? "未知提供方";
        var whitelisted = IsWhitelisted(sourceGuid);

        // 考试提醒（开始/15 分/5 分/结束）由本插件自己发出，带内部旁路标记；
        // 只放行这一条，不能按来源 GUID 整体放行，否则普通消息也会漏。
        if (ExamDndBypass.IsActive)
        {
            PluginLog.Info($"[考试静默] 内部白名单放行（考试提醒）：来源={sourceName}（{sourceGuid}）");
            PassThrough(ticket);
            return;
        }

        if (!active)
        {
            // 竞态：Accepts 时还在考试，票据到达时已经结束。让位给下一个消费者。
            PluginLog.Info($"[考试静默] 状态已结束，放行：来源={sourceName}（{sourceGuid}）");
            PassThrough(ticket);
            return;
        }

        if (whitelisted)
        {
            PluginLog.Info($"[考试静默] 白名单放行：来源={sourceName}（{sourceGuid}）");
            PassThrough(ticket);
            return;
        }

        if (_options.ExamDndDryRun)
        {
            PluginLog.Info($"[考试静默] 干跑（仅记录，不拦截）：来源={sourceName}（{sourceGuid}）");
            PassThrough(ticket);
            return;
        }

        // 先标记「已完成」，避免宿主把票据 Cancel 后重新排队。
        var completed = CompletedTokenSourceProperty?.GetValue(request) as CancellationTokenSource;
        if (completed is null)
        {
            if (!_reflectionWarned)
            {
                _reflectionWarned = true;
                PluginLog.Error("[考试静默] 反射不到 NotificationRequest.CompletedTokenSource，拦截可能失效！");
            }

            // 兜底：取消票据（会被重新排队，但至少不显示）。
            try { ticket.Cancel(); } catch { }
            return;
        }

        try
        {
            completed.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经结束。
        }

        // 再取消票据：正在显示的遮罩/正文立即停止；已完成状态保证不会被重新排队。
        try { ticket.Cancel(); } catch { }

        PluginLog.Info($"[考试静默] 已拦截：来源={sourceName}（{sourceGuid}）");
    }

    private void PassThrough(NotificationPlayingTicket ticket)
    {
        // 只覆盖 host 在 ticket.Cancel() 内部「退回 → 重新派发」这一小段同步流程。
        // 不能用时间窗：考试开始与 15 分钟提醒可能相隔 5ms，时间窗会让后一条绕过校验。
        _passingThrough = true;
        try
        {
            ticket.Cancel();
        }
        catch
        {
            // 忽略。
        }
        finally
        {
            _passingThrough = false;
        }
    }

    private void LogStateThrottled(ExamSnapshot snapshot)
    {
        if (DateTime.UtcNow - _lastStateLogUtc < TimeSpan.FromSeconds(60))
        {
            return;
        }

        _lastStateLogUtc = DateTime.UtcNow;
        PluginLog.Info(
            $"[考试静默] 生效中：科目={snapshot.Course}，状态检查={snapshot.CheckedAtUtc.ToLocalTime():HH:mm:ss}，" +
            $"ExamClock {snapshot.Rows.Count} 行");
    }

    private bool IsWhitelisted(Guid guid)
    {
        var whitelist = _options.ExamDndWhitelistProviderGuids;
        if (whitelist is null || whitelist.Length == 0)
        {
            return false;
        }

        return whitelist.Any(item => Guid.TryParse(item, out var parsed) && parsed == guid);
    }

    private static Guid ReadSourceGuid(NotificationRequest request)
    {
        try
        {
            return SourceGuidProperty?.GetValue(request) is Guid guid ? guid : Guid.Empty;
        }
        catch
        {
            return Guid.Empty;
        }
    }

    private static string? ReadSourceName(NotificationRequest request)
    {
        try
        {
            var source = SourceProperty?.GetValue(request);
            return source?.GetType().GetProperty("Name", InstanceFlags)?.GetValue(source)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    // ── IHostedService：注册 / 反注册 ───────────────────────────────────────

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // 宿主启动时多个插件会并发操作 RegisteredConsumers；此前在后台线程直接注册出现过
        // "Collection was modified" / "Call from invalid thread"。改到 UI 线程并带重试。
        _ = Task.Run(() => RegisterWithRetryAsync(cancellationToken), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RegisterWithRetryAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 8 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await Dispatcher.UIThread.InvokeAsync(RegisterCore);
                if (_options.ExamDndSelfTest)
                {
                    _ = Task.Run(RunSelfTestAsync);
                }

                return;
            }
            catch (Exception ex)
            {
                PluginLog.Warn($"[考试静默] 注册消费者失败（第 {attempt}/8 次）：{ex.GetType().Name}：{ex.Message}");
                try
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void RegisterCore()
    {
        _host ??= IAppHost.GetService<INotificationHostService>();
        if (_host is null)
        {
            throw new InvalidOperationException("INotificationHostService 不可用");
        }

        // 上一次尝试可能已经插入但随后派发异常：先移除同实例，避免重复注册。
        for (var i = 0; i < 3; i++)
        {
            try { _host.UnregisterNotificationConsumer(this); } catch { }
        }

        _host.RegisterNotificationConsumer(this, ConsumerPriority);

        _showNotificationMethod = _host.GetType().GetMethod(
            "ShowNotification",
            BindingFlags.Public | BindingFlags.Instance,
            null,
            new[] { typeof(NotificationRequest), typeof(Guid), typeof(Guid), typeof(bool), typeof(bool) },
            null);

        if (CompletedTokenSourceProperty is null)
        {
            PluginLog.Error("[考试静默] 反射初始化失败：找不到 CompletedTokenSource，拦截将退化为「只挡不消」");
        }

        var whitelist = string.Join(", ", _options.ExamDndWhitelistProviderGuids ?? Array.Empty<string>());
        PluginLog.Info(
            $"[考试静默] 已注册（优先级 {ConsumerPriority}，开关={_options.ExamDndEnabled}，" +
            $"干跑={_options.ExamDndDryRun}，白名单=[{whitelist}]）");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _host?.UnregisterNotificationConsumer(this);
            PluginLog.Info("[考试静默] 已注销");
        }
        catch
        {
            // 忽略。
        }

        return Task.CompletedTask;
    }

    // ── 开机自检（验证能否拿到来源、能否拦截/放行）─────────────────────────

    private async Task RunSelfTestAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(8)); // 等宿主把消费者都注册好

        PluginLog.Info("[考试静默] 自检开始：投递「普通来源」与「地震预警」两条测试提醒");

        await ShowSelfTestNotificationAsync("自检·普通来源", Guid.Parse("11111111-2222-3333-4444-555555555555"));
        await Task.Delay(TimeSpan.FromSeconds(3));
        await ShowSelfTestNotificationAsync("自检·地震预警", DefaultWhitelist);
        await Task.Delay(TimeSpan.FromSeconds(3));

        PluginLog.Info("[考试静默] 自检结束（对照上面的「已拦截 / 白名单放行」日志）");
    }

    private Task ShowSelfTestNotificationAsync(string title, Guid providerGuid)
    {
        try
        {
            if (_host is null)
            {
                return Task.CompletedTask;
            }

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var request = new NotificationRequest
                    {
                        MaskContent = NotificationContent.CreateSimpleTextContent(title, content =>
                        {
                            content.Duration = TimeSpan.FromSeconds(2);
                            content.SpeechContent = title;
                        }),
                    };
                    _showNotificationMethod?.Invoke(_host, new object?[] { request, providerGuid, Guid.Empty, true, false });
                }
                catch (Exception ex)
                {
                    PluginLog.Warn("[考试静默] 自检投递失败：" + ex.GetType().Name);
                }
            });
        }
        catch (Exception ex)
        {
            PluginLog.Warn("[考试静默] 自检异常：" + ex.GetType().Name);
        }

        return Task.CompletedTask;
    }
}
