using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio
{
    internal sealed record UniVpnConnectionState(
        string status, bool authenticated, bool needsOtp, string error, string virtualAddress, bool onDemand = false,
        string certificateIssue = null);

    internal sealed class UniVpnCoordinator : IAsyncDisposable
    {
        private const int LogLimit = 100;
        private static readonly UniVpnConnectionState Disconnected = new("disconnected", false, false, null, null);
        private static readonly UniVpnConnectionState Armed = new("armed", false, false, null, null, true);
        private static readonly UniVpnConnectionState Connecting = new("connecting", false, false, null, null);
        private static readonly UniVpnConnectionState WaitingOtp = new("waitingOtp", false, true, null, null);
        private static readonly UniVpnConnectionState Disconnecting = new("disconnecting", false, false, null, null);
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly object _gate = new();
        private readonly Dictionary<AccountKey, Attempt> _accounts = new();
        private readonly Dictionary<UniVpnSession, Attempt> _sessions = new();
        private readonly Queue<RuntimeLog> _logs = new();
        private readonly TimeSpan _idleTimeout;
        private readonly TimeSpan _authenticationTimeout;
        private readonly OpenSession _openSession;
        private Task _stopping;
        private bool _disposed;

        internal delegate Task<UniVpnSession> OpenSession(UniVpnConnectionOptions options, string password,
            Func<CancellationToken, Task<string>> requestOtp, CancellationToken cancellation);

        internal UniVpnCoordinator(TimeSpan? idleTimeout = null, OpenSession openSession = null,
            TimeSpan? authenticationTimeout = null)
        {
            _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(5);
            _authenticationTimeout = authenticationTimeout ?? TimeSpan.FromSeconds(30);
            _openSession = openSession ?? UniVpnSession.ConnectAsync;
        }

        private readonly record struct AccountKey(string Host, int Port, string Username)
        {
            internal static AccountKey From(UniVpnGateway gateway)
            {
                ArgumentNullException.ThrowIfNull(gateway);
                return new AccountKey(NormalizeGatewayHost(gateway.Host), gateway.Port, gateway.Username ?? "");
            }
        }

        internal static string NormalizeGatewayHost(string host)
        {
            string name = host.Trim().TrimEnd('.');
            if (IPAddress.TryParse(name, out IPAddress address))
                name = address.ToString();
            return name.ToLowerInvariant();
        }

        private sealed class Attempt(UniVpnConnectionOptions options, SecureString secret, bool onDemand)
        {
            internal readonly UniVpnConnectionOptions Options = options;
            internal Func<string> ReadSavedPassword { get; init; }
            internal SecureString Secret = secret;
            internal CancellationTokenSource Cancellation;
            internal UniVpnConnectionState State = onDemand ? Armed : Connecting;
            internal UniVpnSession Session;
            internal TaskCompletionSource<UniVpnSession> Ready;
            internal TaskCompletionSource<string> Otp;
            internal Task Worker;
            internal Task CancelCallbacks;
            internal bool Finishing;
            internal Timer IdleTimer;
            internal long LastTraffic;
            internal int TrafficInFlight;
            internal bool IdleWaitingForTraffic;

            internal void ForgetSecret()
            {
                Secret?.Dispose();
                Secret = null;
            }
        }

        internal bool HasSessions
        {
            get
            {
                lock (_gate)
                {
                    foreach (Attempt attempt in _accounts.Values)
                        if (attempt.Worker != null || attempt.State == Armed)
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

        internal void ClearCertificateFailure(UniVpnGateway gateway)
        {
            lock (_gate)
            {
                var key = AccountKey.From(gateway);
                if (_accounts.TryGetValue(key, out Attempt attempt) && attempt.State.certificateIssue != null)
                    _accounts.Remove(key);
            }
        }

        private static UniVpnConnectionOptions ConnectionOptions(AccountKey key, string certificate,
            string domain, string tlsServerName)
        {
            if (key.Host.Length == 0 || key.Port is < 1 or > 65535)
                throw new ArgumentException("UniVPN 站点网关或端口无效。");
            if (!UniVpnDiscovery.ValidUsername(key.Username))
                throw new ArgumentException("请先为该 UniVPN 站点填写有效用户名。");
            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(tlsServerName))
                throw new ArgumentException("请填写 UniVPN 认证域和 TLS 服务名。");
            return new(key.Host, key.Port, key.Username, domain, tlsServerName, certificate);
        }

        internal void ArmSaved(UniVpnGateway gateway, Func<string> readPassword)
        {
            if (gateway.AutoScope is not { } scope) return;
            AccountKey key = AccountKey.From(gateway);
            var options = ConnectionOptions(key, gateway.CertificateSha256, scope.domain, scope.tlsName);
            lock (_gate)
            {
                // 不覆盖手动连接、验证码等待或本次运行已失败的账号。
                if (_disposed || _stopping != null || _accounts.ContainsKey(key)) return;
                _accounts.Add(key, new Attempt(options, null, true) { ReadSavedPassword = readPassword });
                AppendLog("info", "UniVPN 自动认证已待命。");
            }
        }

        internal void Connect(UniVpnGateway gateway, string secret, string domain, string tlsServerName,
            bool onDemand = false, Action<string> savePassword = null)
        {
            AccountKey key = AccountKey.From(gateway);
            var options = ConnectionOptions(key, gateway.CertificateSha256, domain, tlsServerName);
            if (string.IsNullOrEmpty(secret))
                throw new ArgumentException("请输入 UniVPN 密码。");

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_stopping != null)
                    throw new InvalidOperationException("UniVPN 正在停止，请稍后连接。");
                if (_accounts.TryGetValue(key, out Attempt existing) &&
                    (existing.Worker != null || existing.State == Armed))
                    throw new InvalidOperationException("此 UniVPN 账号已有连接，或正在连接/断开。");

                // 手动认证和按需待命共用确认入口，写入失败时本次连接尚未开始。
                savePassword?.Invoke(secret);
                var attempt = new Attempt(options, ProtectSecret(secret), onDemand);
                _accounts[key] = attempt;
                if (onDemand)
                    AppendLog("info", "UniVPN 按需连接已待命。");
                else
                    StartAttempt(key, attempt);
            }
        }

        internal async Task<UniVpnSession> EnsureConnectedAsync(UniVpnGateway gateway, CancellationToken cancellation)
        {
            AccountKey key = AccountKey.From(gateway);
            while (true)
            {
                Task<UniVpnSession> ready = null;
                Task closing = null;
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!_accounts.TryGetValue(key, out Attempt attempt) || _stopping != null || _disposed)
                        return null;
                    if (attempt.State == Armed)
                        StartAttempt(key, attempt);
                    switch (attempt.State.status)
                    {
                        case "authenticated":
                            return attempt.Session.Completion.IsCompleted ? null : attempt.Session;
                        case "connecting":
                        case "waitingOtp":
                            ready = attempt.Ready.Task;
                            break;
                        case "disconnecting" when attempt.State.onDemand:
                            closing = attempt.Worker;
                            break;
                        default:
                            return null;
                    }
                }

                if (ready != null)
                    return await ready.WaitAsync(cancellation).ConfigureAwait(false);
                // 仅等待空闲关闭；失败不会走回待命，也不会再次认证。
                await closing.WaitAsync(cancellation).ConfigureAwait(false);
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
                attempt.State = Connecting with { onDemand = attempt.State.onDemand };
                otp.SetResult(code);
            }
        }

        internal Task DisconnectAsync(UniVpnGateway gateway, bool automaticOnly = false)
        {
            AccountKey key = AccountKey.From(gateway);
            lock (_gate)
            {
                if (!_accounts.TryGetValue(key, out Attempt attempt) ||
                    (automaticOnly && attempt.ReadSavedPassword == null))
                    return Task.CompletedTask;
                if (attempt.Worker != null)
                    return RequestStop(attempt);
                attempt.ForgetSecret();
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
                {
                    if (attempt.Worker != null)
                        pending.Add(RequestStop(attempt));
                    else
                    {
                        attempt.ForgetSecret();
                        attempt.State = Disconnected;
                    }
                }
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

        internal bool TryBeginTraffic(UniVpnSession session)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(session, out Attempt attempt) || !attempt.State.authenticated ||
                    session.Completion.IsCompleted)
                    return false;
                if (attempt.State.onDemand)
                    attempt.TrafficInFlight++;
                return true;
            }
        }

        internal void EndTraffic(UniVpnSession session, bool transferred)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(session, out Attempt attempt) || !attempt.State.onDemand)
                    return;
                if (transferred)
                    attempt.LastTraffic = Stopwatch.GetTimestamp();
                if (--attempt.TrafficInFlight == 0 && attempt.IdleWaitingForTraffic)
                    CheckIdle(attempt, session);
            }
        }

        private Task<string> RequestOtpAsync(Attempt attempt, CancellationToken cancellation)
        {
            lock (_gate)
            {
                attempt.Cancellation.Token.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                attempt.Otp = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                attempt.State = WaitingOtp with { onDemand = attempt.State.onDemand };
                AppendLog("info", "UniVPN 网关需要验证码。");
                return attempt.Otp.Task;
            }
        }

        private void StartAttempt(AccountKey key, Attempt attempt)
        {
            attempt.Cancellation = new CancellationTokenSource();
            attempt.Ready = new TaskCompletionSource<UniVpnSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            attempt.State = Connecting with { onDemand = attempt.State.onDemand };
            attempt.Finishing = false;
            AppendLog("info", "开始 UniVPN 认证。");
            attempt.Worker = Task.Run(() => RunAsync(key, attempt));
        }

        private async Task RunAsync(AccountKey key, Attempt attempt)
        {
            CancellationToken cancellation = attempt.Cancellation.Token;
            UniVpnSession session = null;
            string failure = null;
            UniVpnCertificateIssue certificateIssue = UniVpnCertificateIssue.None;
            try
            {
                session = await OpenAsync(attempt, cancellation).ConfigureAwait(false);
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    attempt.Session = session;
                    attempt.State = new UniVpnConnectionState("authenticated", true, false, null,
                        session.Lease.Address.ToString(), attempt.State.onDemand);
                    _sessions.Add(session, attempt);
                    if (attempt.State.onDemand)
                    {
                        attempt.LastTraffic = Stopwatch.GetTimestamp();
                        attempt.TrafficInFlight = 0;
                        attempt.IdleWaitingForTraffic = false;
                        attempt.IdleTimer = new Timer(_ =>
                        {
                            lock (_gate) CheckIdle(attempt, session);
                        }, null, _idleTimeout, Timeout.InfiniteTimeSpan);
                    }
                    attempt.Ready.SetResult(session);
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
                if (error is UniVpnCertificateException certificate) certificateIssue = certificate.Issue;
            }
            finally
            {
                await FinishAttemptAsync(key, attempt, session, failure, certificateIssue).ConfigureAwait(false);
            }
        }

        private async Task<UniVpnSession> OpenAsync(Attempt attempt, CancellationToken cancellation)
        {
            string password;
            if (attempt.ReadSavedPassword != null)
            {
                // 仅首条命中流量启动的共享认证任务读取密码，空闲重连时重新核对凭据。
                cancellation.ThrowIfCancellationRequested();
                try { password = attempt.ReadSavedPassword(); }
                catch (InvalidDataException) { throw new SavedPasswordUnavailableException(); }
                if (string.IsNullOrEmpty(password)) throw new SavedPasswordUnavailableException();
                cancellation.ThrowIfCancellationRequested();
            }
            else lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                IntPtr clear = Marshal.SecureStringToGlobalAllocUnicode(attempt.Secret);
                try { password = Marshal.PtrToStringUni(clear, attempt.Secret.Length); }
                finally { Marshal.ZeroFreeGlobalAllocUnicode(clear); }
                if (!attempt.State.onDemand)
                    attempt.ForgetSecret();
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(_authenticationTimeout);
            try
            {
                // 网络阶段使用共享期限；单条流量只取消自己的 Ready 等待。
                Task<UniVpnSession> opening = _openSession(attempt.Options, password, WaitForOtpAsync, deadline.Token);
                password = null;
                return await opening.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException("连接 UniVPN 网关超时。", error);
            }

            async Task<string> WaitForOtpAsync(CancellationToken token)
            {
                // 人工输入验证码期间暂停网络计时，提交后重新给网关一个完整期限。
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                string otp = await RequestOtpAsync(attempt, token).WaitAsync(token).ConfigureAwait(false);
                deadline.CancelAfter(_authenticationTimeout);
                return otp;
            }
        }

        private static SecureString ProtectSecret(string secret)
        {
            var value = new SecureString();
            try
            {
                foreach (char character in secret)
                    value.AppendChar(character);
                value.MakeReadOnly();
                return value;
            }
            catch
            {
                value.Dispose();
                throw;
            }
        }

        // 调用方持有 _gate。认证和协议保活不会刷新空闲时间。
        private void CheckIdle(Attempt attempt, UniVpnSession session)
        {
            if (attempt.Session != session || !attempt.State.authenticated || session.Completion.IsCompleted)
                return;
            TimeSpan remaining = _idleTimeout - Stopwatch.GetElapsedTime(attempt.LastTraffic);
            if (remaining > TimeSpan.Zero)
            {
                attempt.IdleWaitingForTraffic = false;
                attempt.IdleTimer.Change(remaining, Timeout.InfiniteTimeSpan);
            }
            else if (attempt.TrafficInFlight == 0)
                RequestStop(attempt, keepArmed: true);
            else
                attempt.IdleWaitingForTraffic = true;
        }

        // 调用方持有 _gate；异步取消避免在状态锁里执行 TLS 的取消回调。
        private static Task RequestStop(Attempt attempt, bool keepArmed = false)
        {
            attempt.State = Disconnecting with { onDemand = keepArmed };
            if (!keepArmed)
                attempt.ForgetSecret();
            attempt.Ready.TrySetResult(null);
            if (!attempt.Finishing && attempt.CancelCallbacks == null)
            {
                attempt.CancelCallbacks = attempt.Cancellation.CancelAsync();
                attempt.Otp?.TrySetCanceled(attempt.Cancellation.Token);
                attempt.Otp = null;
            }
            return attempt.Worker;
        }

        private async Task FinishAttemptAsync(AccountKey key, Attempt attempt, UniVpnSession session, string failure,
            UniVpnCertificateIssue certificateIssue)
        {
            Task callbacks;
            lock (_gate)
            {
                attempt.Finishing = true;
                attempt.IdleTimer?.Dispose();
                attempt.IdleTimer = null;
                if (session != null)
                    _sessions.Remove(session);
                if (attempt.State.status != "disconnecting")
                    attempt.ForgetSecret();
                attempt.Otp?.TrySetCanceled();
                attempt.Otp = null;
                callbacks = attempt.CancelCallbacks;
            }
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
                bool requested = attempt.State.status == "disconnecting";
                bool keepArmed = requested && attempt.State.onDemand && failure == null;
                attempt.Session = null;
                attempt.Worker = null;
                attempt.Cancellation = null;
                attempt.CancelCallbacks = null;
                attempt.Ready.TrySetResult(null);
                attempt.Ready = null;
                if (keepArmed)
                {
                    attempt.State = Armed;
                    AppendLog("info", "UniVPN 已因空闲断开，按需连接仍待命。");
                }
                else if (requested && !attempt.State.onDemand)
                {
                    _accounts.Remove(key);
                    AppendLog("info", "UniVPN 已断开。");
                }
                else
                {
                    attempt.ForgetSecret();
                    attempt.State = Failed(failure) with
                    {
                        certificateIssue = certificateIssue == UniVpnCertificateIssue.None ? null : certificateIssue.ToString()
                    };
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

        private sealed class SavedPasswordUnavailableException : Exception { }

        // 只识别协议层固定异常标记；不会返回任何异常原文或网关回复。
        private static string Describe(Exception error, bool authenticated) => error switch
        {
            SavedPasswordUnavailableException => "已保存的 UniVPN 密码不存在或无法读取，请重新输入密码。",
            // 此异常的消息只由内部固定分类生成，不包含网关回复或原始 TLS 异常文本。
            UniVpnCertificateException certificate => certificate.Message,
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
