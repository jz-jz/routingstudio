using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio
{
    internal sealed record UniVpnConnectionState(
        string status, bool authenticated, bool needsOtp, string error, string virtualAddress);

    internal sealed class UniVpnCoordinator : IAsyncDisposable
    {
        private const int LogLimit = 100;
        private static readonly UniVpnConnectionState Disconnected = new("disconnected", false, false, null, null);
        private static readonly UniVpnConnectionState Connecting = new("connecting", false, false, null, null);
        private static readonly UniVpnConnectionState WaitingOtp = new("waitingOtp", false, true, null, null);
        private static readonly UniVpnConnectionState Disconnecting = new("disconnecting", false, false, null, null);
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly object _gate = new();
        private readonly Dictionary<AccountKey, Attempt> _accounts = new();
        private readonly Queue<RuntimeLog> _logs = new();
        private Task _stopping;
        private bool _disposed;

        private readonly record struct AccountKey(string Host, int Port, string Username)
        {
            internal static AccountKey From(UniVpnGateway gateway)
            {
                ArgumentNullException.ThrowIfNull(gateway);
                string name = gateway.Host.Trim().TrimEnd('.');
                if (IPAddress.TryParse(name, out IPAddress address))
                    name = address.ToString();
                return new AccountKey(name.ToLowerInvariant(), gateway.Port, gateway.Username ?? "");
            }
        }

        private sealed class Attempt
        {
            internal readonly CancellationTokenSource Cancellation = new();
            internal UniVpnConnectionState State = Connecting;
            internal UniVpnSession Session;
            internal TaskCompletionSource<string> Otp;
            internal Task Worker;
            internal Task CancelCallbacks;
            internal bool Finishing;
        }

        internal bool HasSessions
        {
            get
            {
                lock (_gate)
                {
                    foreach (Attempt attempt in _accounts.Values)
                        if (attempt.Worker != null)
                            return true;
                    return false;
                }
            }
        }

        internal UniVpnConnectionState GetState(UniVpnGateway gateway)
        {
            AccountKey key = AccountKey.From(gateway);
            lock (_gate)
            {
                if (!_accounts.TryGetValue(key, out Attempt attempt))
                    return Disconnected;
                if (attempt.State.authenticated &&
                    attempt.Session.Completion is { IsCompleted: true } ended)
                    return Failed(Describe(ended.IsCompletedSuccessfully ? ended.Result : null, true));
                return attempt.State;
            }
        }

        internal void Connect(UniVpnGateway gateway, string secret, string domain, string tlsServerName)
        {
            AccountKey key = AccountKey.From(gateway);
            if (key.Host.Length == 0 || key.Port is < 1 or > 65535)
                throw new ArgumentException("UniVPN 站点网关或端口无效。");
            if (!UniVpnDiscovery.ValidUsername(gateway.Username))
                throw new ArgumentException("请先为该 UniVPN 站点填写有效用户名。");
            if (string.IsNullOrEmpty(secret))
                throw new ArgumentException("请输入 UniVPN 密码。");
            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(tlsServerName))
                throw new ArgumentException("请填写 UniVPN 认证域和 TLS 服务名。");
            var options = new UniVpnConnectionOptions(key.Host, key.Port, key.Username, domain, tlsServerName);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_stopping != null)
                    throw new InvalidOperationException("UniVPN 正在停止，请稍后连接。");
                if (_accounts.TryGetValue(key, out Attempt existing) && existing.Worker != null)
                    throw new InvalidOperationException("此 UniVPN 账号已有连接，或正在连接/断开。");

                var attempt = new Attempt();
                _accounts[key] = attempt;
                AppendLog("info", "开始 UniVPN 认证。");
                attempt.Worker = Task.Run(() =>
                {
                    Task work = RunAsync(key, attempt, options, secret);
                    secret = null;
                    return work;
                });
            }
        }

        internal void SubmitOtp(UniVpnGateway gateway, string code)
        {
            AccountKey key = AccountKey.From(gateway);
            if (string.IsNullOrWhiteSpace(code) || code.Length > 32 || code.Contains('\0'))
                throw new ArgumentException("请输入有效的 UniVPN 验证码。");
            try
            {
                if (Utf8.GetByteCount(code) > 32)
                    throw new ArgumentException("UniVPN 验证码超过 32 个 UTF-8 字节。");
            }
            catch (EncoderFallbackException)
            {
                throw new ArgumentException("UniVPN 验证码不能编码为 UTF-8。");
            }

            lock (_gate)
            {
                if (!_accounts.TryGetValue(key, out Attempt attempt) || attempt.Otp == null)
                    throw new InvalidOperationException("此 UniVPN 账号当前没有待处理的验证码请求。");
                TaskCompletionSource<string> otp = attempt.Otp;
                attempt.Otp = null;
                attempt.State = Connecting;
                otp.SetResult(code);
            }
        }

        internal Task DisconnectAsync(UniVpnGateway gateway)
        {
            AccountKey key = AccountKey.From(gateway);
            lock (_gate)
            {
                if (!_accounts.TryGetValue(key, out Attempt attempt))
                    return Task.CompletedTask;
                if (attempt.Worker != null)
                    return RequestStop(attempt);
                _accounts.Remove(key);
                return Task.CompletedTask;
            }
        }

        internal Task StopAsync()
        {
            lock (_gate)
            {
                if (_stopping != null)
                    return _stopping;
                var pending = new List<Task>();
                foreach (Attempt attempt in _accounts.Values)
                    if (attempt.Worker != null)
                        pending.Add(RequestStop(attempt));
                if (pending.Count == 0)
                {
                    _accounts.Clear();
                    return Task.CompletedTask;
                }
                _stopping = FinishStopAsync(pending);
                return _stopping;
            }
        }

        internal bool TryGetAuthenticatedSession(UniVpnGateway gateway, out UniVpnSession session)
        {
            AccountKey key = AccountKey.From(gateway);
            lock (_gate)
            {
                if (_accounts.TryGetValue(key, out Attempt attempt) && attempt.State.authenticated &&
                    !attempt.Session.Completion.IsCompleted)
                {
                    session = attempt.Session;
                    return true;
                }
                session = null;
                return false;
            }
        }

        internal bool TryReadLog(out RuntimeLog log)
        {
            lock (_gate)
                return _logs.TryDequeue(out log);
        }

        public async ValueTask DisposeAsync()
        {
            lock (_gate)
                _disposed = true;
            await StopAsync().ConfigureAwait(false);
        }

        private Task<string> RequestOtpAsync(Attempt attempt, CancellationToken cancellation)
        {
            lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                attempt.Otp = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                attempt.State = WaitingOtp;
                AppendLog("info", "UniVPN 网关需要验证码。");
                return attempt.Otp.Task;
            }
        }

        private async Task RunAsync(AccountKey key, Attempt attempt, UniVpnConnectionOptions options, string secret)
        {
            CancellationToken cancellation = attempt.Cancellation.Token;
            UniVpnSession session = null;
            string failure = null;
            try
            {
                Task<UniVpnSession> opening = UniVpnSession.ConnectAsync(
                    options, secret, token => RequestOtpAsync(attempt, token), cancellation);
                secret = null;
                session = await opening.ConfigureAwait(false);
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    attempt.Session = session;
                    attempt.State = new UniVpnConnectionState("authenticated", true, false, null,
                        session.Lease.Address.ToString());
                    AppendLog("info", "UniVPN 已认证，隧道已建立。");
                }

                Exception ended = await session.Completion.WaitAsync(cancellation).ConfigureAwait(false);
                failure = Describe(ended, true);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // 主动断开或退出不属于连接故障。
            }
            catch (Exception error)
            {
                failure = Describe(error, session != null);
            }
            finally
            {
                await FinishAttemptAsync(key, attempt, session, failure).ConfigureAwait(false);
            }
        }

        // 调用方持有 _gate；异步取消避免在状态锁里执行 TLS 的取消回调。
        private static Task RequestStop(Attempt attempt)
        {
            attempt.State = Disconnecting;
            if (!attempt.Finishing && attempt.CancelCallbacks == null)
            {
                attempt.CancelCallbacks = attempt.Cancellation.CancelAsync();
                attempt.Otp?.TrySetCanceled(attempt.Cancellation.Token);
                attempt.Otp = null;
            }
            return attempt.Worker;
        }

        private async Task FinishAttemptAsync(AccountKey key, Attempt attempt, UniVpnSession session, string failure)
        {
            if (session != null)
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure ??= Describe(error, true);
                }
            }

            Task callbacks;
            lock (_gate)
            {
                attempt.Finishing = true;
                attempt.Otp?.TrySetCanceled();
                attempt.Otp = null;
                callbacks = attempt.CancelCallbacks;
            }
            if (callbacks != null)
            {
                try
                {
                    await callbacks.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure ??= Describe(error, session != null);
                }
            }

            lock (_gate)
            {
                attempt.Cancellation.Dispose();
                bool requested = attempt.State == Disconnecting;
                attempt.Session = null;
                attempt.Worker = null;
                attempt.CancelCallbacks = null;
                if (requested || failure == null)
                {
                    _accounts.Remove(key);
                    AppendLog("info", "UniVPN 已断开。");
                }
                else
                {
                    attempt.State = Failed(failure);
                    AppendLog("warn", failure);
                }
            }
        }

        private async Task FinishStopAsync(List<Task> pending)
        {
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _accounts.Clear();
                    _stopping = null;
                }
            }
        }

        private void AppendLog(string level, string message)
        {
            if (_logs.Count == LogLimit)
                _logs.Dequeue();
            _logs.Enqueue(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss"), level, "UniVPN", message));
        }

        private static UniVpnConnectionState Failed(string error) => new("failed", false, false, error, null);

        // 只识别协议层固定异常标记；不会返回任何异常原文或网关回复。
        private static string Describe(Exception error, bool authenticated) => error switch
        {
            AuthenticationException { Message: "UniVPN 网关已撤销会话。" } =>
                "UniVPN 网关已撤销会话，请手动重新连接。",
            AuthenticationException { Message: "UniVPN 网关要求重新认证，旧会话已关闭。" } =>
                "UniVPN 网关要求重新认证，请手动重新连接。",
            AuthenticationException { Message: "UniVPN 网关拒绝绑定数据通道。" } =>
                "UniVPN 网关拒绝绑定数据通道。",
            AuthenticationException { Message: "UniVPN 两条 TLS 通道的网关身份不一致。" } =>
                "UniVPN 控制与数据通道的 TLS 网关身份不一致。",
            AuthenticationException { Message: "UniVPN 网关拒绝认证，或需要额外的认证步骤。" } =>
                "UniVPN 网关拒绝密码或验证码，或要求额外认证。",
            AuthenticationException { Message: "UniVPN 网关未返回受支持的认证结果。" or
                "UniVPN 网关未返回有效令牌或受支持的验证码挑战。" } =>
                "UniVPN 网关未返回受支持的认证结果。",
            AuthenticationException or IOException { InnerException: AuthenticationException } =>
                "UniVPN TLS 握手或网关身份校验失败。",
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } =>
                "无法解析 UniVPN 网关地址。",
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                "UniVPN 网关拒绝建立 TCP 连接。",
            TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } =>
                "连接 UniVPN 网关超时。",
            SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable } =>
                "当前网络无法到达 UniVPN 网关。",
            InvalidDataException => "UniVPN 网关返回无效的报文、IPv4 地址或路由。",
            SocketException or IOException => authenticated
                ? "UniVPN 通道已中断，请手动重新连接。"
                : "UniVPN 网关在完成建连前关闭了通道，或网络连接中断。",
            NotSupportedException => "UniVPN 网关使用未支持的协议、认证或终端合规要求。",
            ArgumentException => "UniVPN 站点、认证域或认证输入格式无效。",
            _ => "UniVPN 会话异常结束，请手动重新连接。"
        };
    }
}
