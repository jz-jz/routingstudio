using System;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio;

internal static class UniVpnCoordinatorTest
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken cancellation = deadline.Token;
        var first = new UniVpnGateway("127.0.0.1", 443, "first");
        var alias = first with { Host = "127.0.0.1." };
        var second = first with { Username = "second" };
        const string secret = "local-credential-to-redact";
        await using var coordinator = new UniVpnCoordinator();

        Check(coordinator.GetState(first).status == "disconnected" && !coordinator.HasSessions,
            "未连接时没有会话");
        Reject<InvalidOperationException>(() => coordinator.SubmitOtp(first, "1234"), "未请求验证码不能提交");

        // 生产认证只走物理出口，不把回环探针当成网关，也不降级到普通拨号。
        coordinator.Connect(first, secret, "test", "gateway.test");
        coordinator.Connect(second, secret, "test", "gateway.test");
        while (coordinator.GetState(alias).status != "failed" || coordinator.GetState(second).status != "failed")
            await Task.Delay(10, cancellation);
        Check(coordinator.GetState(first) == coordinator.GetState(alias), "同一账号地址归一化");
        Check(!coordinator.TryGetAuthenticatedSession(first, out _), "未认证时不可取得数据通道");

        await coordinator.DisconnectAsync(alias).WaitAsync(cancellation);
        Check(coordinator.GetState(first).status == "disconnected", "断开移除第一账号状态");
        Check(coordinator.GetState(second).status == "failed", "断开不影响另一账号");
        coordinator.Connect(first, secret, "test", "gateway.test");
        await coordinator.StopAsync().WaitAsync(cancellation);
        Check(coordinator.GetState(first).status == "disconnected" &&
            coordinator.GetState(second).status == "disconnected" && !coordinator.HasSessions, "停止回收其余会话");

        int entries = 0;
        while (coordinator.TryReadLog(out RuntimeLog log))
        {
            Check(!log.message.Contains(secret, StringComparison.Ordinal), "状态日志不泄漏密码");
            entries++;
        }
        Check(entries >= 4, "两个账号均产生发起和失败事件");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }

    private static void Reject<T>(Action action, string scenario) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(scenario);
    }
}
