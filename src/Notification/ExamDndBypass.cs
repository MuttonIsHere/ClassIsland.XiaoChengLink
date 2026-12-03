// ─── ExamDndBypass —— 考试静默的“内部白名单”作用域 ──────────────────────────
// 场景：考试开始/15 分钟/5 分钟/结束提醒必须能穿过 ExamDndConsumer。
// 不能按“来源 GUID=小橙看班联动”整体放行，否则普通消息也会漏出去；
// 也不能只靠发送前 Gate（那只挡发送，不挡消费者）。
//
// 做法：在调用 ShowNotification 的同一个执行上下文里压入一个标记。
// 宿主的分发是同步的（ShowNotification → PushNotificationRequests →
// ReceiveNotifications），消费者能读到这个标记，于是对这几条提醒让位。
// AsyncLocal 而不是 ThreadStatic：NotifyAsync 内部会切到 Avalonia UI 线程，
// 标记在 lambda 内压入，仍然随执行上下文流动。

using System;
using System.Threading;

namespace XiaoChengLink.Notification;

internal static class ExamDndBypass
{
    private static readonly AsyncLocal<int> Depth = new();

    public static bool IsActive => Depth.Value > 0;

    public static IDisposable Enter()
    {
        Depth.Value++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Depth.Value > 0)
            {
                Depth.Value--;
            }
        }
    }
}
