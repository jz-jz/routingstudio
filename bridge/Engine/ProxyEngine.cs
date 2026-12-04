using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio
{
    internal sealed class ConnectionRecord
    {
        internal readonly DateTime Time = DateTime.Now;
        internal readonly string Target;
        internal readonly string Outlet;
        internal readonly string Problem;
        internal readonly string MatchedRule;

        internal ConnectionRecord(string target, string outlet, string problem, string matchedRule)
        {
            Target = target;
            Outlet = outlet;
            Problem = problem;
            MatchedRule = matchedRule;
        }
    }

    internal sealed class ProxyEngine : IDisposable
    {
        private static readonly Regex Connection = new Regex(
            @"\[(?:TCP|UDP)\] .*? --> (?<target>[^\s""]+) (?:(?:match (?<rule>.*?)|doesn't match any rule) )?using (?<policy>[^""\r\n]+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex FailedConnection = new Regex(
            @"\[(?:TCP|UDP)\] dial (?<policy>.+?)(?: \(match (?<rule>.*)\))? \S+ --> (?<target>[^\s""]+) error: (?<detail>.+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private readonly object gate = new object();
        private readonly Process process;
        private readonly SafeFileHandle lifetime;
        private readonly TcpListener probe;
        private readonly HttpClient controller;
        private readonly int controllerPort;
        private readonly string controllerSecret = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        private string activeConfiguration;
        private readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>();
        private readonly TaskCompletionSource<int> ended = new TaskCompletionSource<int>();
        private readonly HashSet<string> pending;
        private readonly ConcurrentQueue<ConnectionRecord> events = new ConcurrentQueue<ConnectionRecord>();
        private readonly ConcurrentQueue<RuntimeLog> logs = new ConcurrentQueue<RuntimeLog>();
        private int eventCount;
        private int logCount;
        private bool disposed;
        private volatile string failure;
        internal ProxyEndpoints Endpoints { get; private set; }
        internal bool EndpointsKnown { get; private set; } = true;
        internal int ProcessId { get { return process.Id; } }
        internal bool HasExited { get { return ended.Task.IsCompleted || process.HasExited; } }
        internal string Failure { get { return failure; } }

        internal static int[] AvailablePorts(int count, ISet<int> excluded)
        {
            var listeners = new List<TcpListener>();
            var datagrams = new List<UdpClient>();
            try
            {
                for (int attempt = 0; attempt < count + 64 && listeners.Count < count; attempt++)
                {
                    var datagram = OpenDatagram(0);
                    datagrams.Add(datagram);
                    int port = ((IPEndPoint)datagram.Client.LocalEndPoint).Port;
                    if (excluded.Contains(port))
                        continue;
                    var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                    try
                    {
                        listener.Start();
                        listeners.Add(listener);
                    }
                    catch (SocketException error)
                    {
                        listener.Stop();
                        if (error.SocketErrorCode != SocketError.AddressAlreadyInUse && error.SocketErrorCode != SocketError.AccessDenied)
                            throw;
                    }
                }
                if (listeners.Count != count)
                    throw new SocketException((int)SocketError.AddressAlreadyInUse);
                return listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            }
            finally
            {
                foreach (TcpListener listener in listeners)
                    listener.Stop();
                foreach (UdpClient datagram in datagrams)
                    datagram.Close();
            }
        }

        private static UdpClient OpenDatagram(int port)
        {
            var udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
            try
            {
                udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return udp;
            }
            catch (SocketException)
            {
                udp.Dispose();
                throw;
            }
        }

        internal static void CheckPort(int port)
        {
            var tcp = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try
            {
                using (OpenDatagram(port))
                    tcp.Start();
            }
            catch (SocketException error)
            {
                if (error.SocketErrorCode != SocketError.AddressAlreadyInUse && error.SocketErrorCode != SocketError.AccessDenied)
                    throw;
                throw new InvalidDataException("本机端口 " + port + " 已占用或被系统保留。请在「代理地址」中修改该端口。");
            }
            finally { tcp.Stop(); }
        }

        internal ProxyEngine(string executable, ProxyEndpoints endpoints, bool validate)
        {
            if (!File.Exists(executable))
                throw new FileNotFoundException("找不到本机 Mihomo，请先选择已有的核心程序。");

            Endpoints = endpoints;
            controllerPort = AvailablePorts(1, new HashSet<int>(endpoints.Applications.Values)
                { endpoints.DefaultPort, endpoints.ProbePort })[0];
            controller = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri("http://127.0.0.1:" + controllerPort + "/"),
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = 2 * 1024 * 1024
            };
            controller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controllerSecret);
            pending = new HashSet<string>(endpoints.Applications.Values.Select(port =>
                "Mixed(http+socks)[" + ProxyEndpoints.ListenerName(port) + "] proxy listening at: 127.0.0.1:" + port));
            pending.Add("Mixed(http+socks) proxy listening at: 127.0.0.1:" + endpoints.DefaultPort);
            if (!validate)
                probe = new TcpListener(IPAddress.Loopback, endpoints.ProbePort);
            string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "core");
            Directory.CreateDirectory(directory);
            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = (validate ? "-t " : "") + "-d \"" + directory + "\" -f -",
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                },
                EnableRaisingEvents = true
            };
            string[] localOverrides = process.StartInfo.EnvironmentVariables.Keys.Cast<string>().Where(key =>
                key.StartsWith("CLASH_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MIHOMO_", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("SAFE_PATHS", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("SKIP_SAFE_PATH_CHECK", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (string key in localOverrides)
                process.StartInfo.EnvironmentVariables.Remove(key);
            lifetime = CreateJobObject(IntPtr.Zero, null);
            uint limitsLength = 144;
            if (IntPtr.Size == 4)
                limitsLength = 112;
            IntPtr limits = Marshal.AllocHGlobal((int)limitsLength);
            try
            {
                Marshal.Copy(new byte[limitsLength], 0, limits, (int)limitsLength);
                Marshal.WriteInt32(limits, 16, 0x2000);
                if (lifetime.IsInvalid || !SetInformationJobObject(lifetime, 9, limits, limitsLength))
                    throw new IOException("无法为独立代理创建进程隔离。");
                process.OutputDataReceived += ReadOutput;
                process.ErrorDataReceived += ReadOutput;
                process.Exited += ProcessExited;
                if (probe != null)
                    probe.Start(1);
                process.Start();
                if (!AssignProcessToJobObject(lifetime, process.Handle))
                {
                    process.Kill();
                    throw new IOException("无法将 Mihomo 加入独立进程隔离。");
                }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch
            {
                Dispose();
                throw;
            }
            finally { Marshal.FreeHGlobal(limits); }
        }

        internal async Task<bool> SubmitAsync(string configuration, bool validate, CancellationToken cancellation)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (deadline.Token.Register(delegate { lifetime.Dispose(); }))
            {
                deadline.CancelAfter(validate ? 15000 : 30000);
                try
                {
                    await WriteConfiguration(ControlledConfiguration(configuration)).ConfigureAwait(false);
                    if (validate)
                        return await ended.Task.ConfigureAwait(false) == 0;
                    if (!await ready.Task.ConfigureAwait(false))
                        return false;
                    bool connected = await ConfirmTunnel(deadline.Token).ConfigureAwait(false);
                    if (connected)
                        activeConfiguration = configuration;
                    return connected;
                }
                catch (IOException)
                {
                    if (!deadline.IsCancellationRequested)
                        throw;
                    return false;
                }
                finally
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested)
                        failure = validate ? "校验超过 15 秒。请检查配置引用的规则集和网络。" :
                            "启动超过 30 秒。请检查规则集是否可访问，或校验核心版本。";
                }
            }
        }

        private string ControlledConfiguration(string configuration) =>
            "external-controller: 127.0.0.1:" + controllerPort + "\nsecret: " + controllerSecret + "\n" + configuration;

        private async Task PutConfiguration(string configuration, CancellationToken cancellation)
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { payload = ControlledConfiguration(configuration) }),
                Encoding.UTF8, "application/json");
            using var reply = await controller.PutAsync("configs?force=true", content, cancellation).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
                throw new InvalidDataException("核心未接受热更新，当前代理继续使用原配置。请检查配置和规则。");
        }

        internal async Task ReloadAsync(string configuration, ProxyEndpoints endpoints, CancellationToken cancellation,
            CancellationToken shutdown)
        {
            try
            {
                await PutConfiguration(configuration, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                // 请求中断时结果可能已经应用；退出时会关闭核心，无需回滚。
                shutdown.ThrowIfCancellationRequested();
                try { await PutConfiguration(activeConfiguration, shutdown).ConfigureAwait(false); }
                catch (Exception restoreError) when (restoreError is HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    shutdown.ThrowIfCancellationRequested();
                    EndpointsKnown = false;
                    throw new InvalidDataException("热更新结果未能确认，请停止代理后重新启动。", restoreError);
                }
                throw new InvalidDataException("热更新未完成，已恢复原运行配置。可以修正后重新应用。", error);
            }
            Endpoints = endpoints;
            activeConfiguration = configuration;
        }

        internal async Task<ActiveConnection[]> ReadConnectionsAsync(CancellationToken cancellation)
        {
            using var reply = await controller.GetAsync("connections", cancellation).ConfigureAwait(false);
            reply.EnsureSuccessStatusCode();
            using var data = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false));
            var connections = data.RootElement.GetProperty("connections");
            if (connections.ValueKind == JsonValueKind.Null)
                return [];
            return connections.EnumerateArray().Take(200).Select(item =>
            {
                var metadata = item.GetProperty("metadata");
                string host = metadata.GetProperty("host").GetString();
                if (string.IsNullOrEmpty(host))
                    host = metadata.GetProperty("destinationIP").GetString() ?? "尚未解析";
                string target = (host.Contains(':') ? "[" + host + "]" : host) + ":" +
                    metadata.GetProperty("destinationPort").GetString();
                string rule = item.GetProperty("rule").GetString();
                string payload = item.GetProperty("rulePayload").GetString();
                return new ActiveConnection(item.GetProperty("id").GetString(),
                    metadata.TryGetProperty("process", out var application) ? application.GetString() : null,
                    metadata.GetProperty("network").GetString(), target,
                    string.Join(" → ", item.GetProperty("chains").EnumerateArray().Select(chain => chain.GetString()).Reverse()),
                    string.IsNullOrEmpty(payload) ? rule : rule + "(" + payload + ")",
                    item.GetProperty("upload").GetInt64(), item.GetProperty("download").GetInt64(),
                    item.GetProperty("start").GetDateTimeOffset().ToLocalTime().ToString("HH:mm:ss"));
            }).Where(item => item.target != "127.0.0.1:" + Endpoints.ProbePort).ToArray();
        }

        private void AddLog(string level, string message)
        {
            logs.Enqueue(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss"), level, "代理核心", message));
            if (Interlocked.Increment(ref logCount) > 256 && logs.TryDequeue(out _))
                Interlocked.Decrement(ref logCount);
        }

        internal bool TryReadLog(out RuntimeLog entry)
        {
            if (!logs.TryDequeue(out entry))
                return false;
            Interlocked.Decrement(ref logCount);
            return true;
        }

        private async Task WriteConfiguration(string configuration)
        {
            byte[] data = Encoding.UTF8.GetBytes(configuration);
            Stream input = process.StandardInput.BaseStream;
            try { await input.WriteAsync(data, 0, data.Length).ConfigureAwait(false); }
            finally
            {
                Array.Clear(data, 0, data.Length);
                input.Dispose();
            }
        }

        private async Task<bool> ConfirmTunnel(CancellationToken cancellation)
        {
            string target = "127.0.0.1:" + Endpoints.ProbePort;
            byte[] connect = Encoding.ASCII.GetBytes("CONNECT " + target + " HTTP/1.1\r\nHost: " + target + "\r\n\r\n");
            Task<TcpClient> accepted = probe.AcceptTcpClientAsync();
            while (!cancellation.IsCancellationRequested && !HasExited)
            {
                using (var client = new TcpClient())
                {
                    try
                    {
                        await client.ConnectAsync(IPAddress.Loopback, Endpoints.DefaultPort).ConfigureAwait(false);
                        await client.GetStream().WriteAsync(connect, 0, connect.Length).ConfigureAwait(false);
                    }
                    catch (SocketException) { return false; }
                    catch (IOException) { return false; }
                    if (await Task.WhenAny(accepted, ended.Task, Task.Delay(150, cancellation)).ConfigureAwait(false) != accepted)
                        continue;
                    using (TcpClient confirmation = await accepted.ConfigureAwait(false))
                        return true;
                }
            }
            return false;
        }

        private void ProcessExited(object sender, EventArgs args)
        {
            lock (gate)
            {
                if (disposed)
                    return;
                ended.TrySetResult(process.ExitCode);
                ready.TrySetResult(false);
            }
        }

        private void ReadOutput(object sender, DataReceivedEventArgs args)
        {
            if (args.Data == null)
                return;
            int listener = args.Data.IndexOf("Mixed(http+socks)", StringComparison.Ordinal);
            if (listener >= 0)
            {
                string message = args.Data.Substring(listener).TrimEnd('"');
                lock (gate)
                {
                    if (!disposed && pending.Remove(message) && pending.Count == 0)
                        ready.TrySetResult(true);
                }
            }
            if (args.Data.IndexOf("address already in use", StringComparison.OrdinalIgnoreCase) >= 0 ||
                args.Data.IndexOf("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase) >= 0 ||
                args.Data.IndexOf("a way forbidden by its access permissions", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                failure = "代理监听端口已被占用或保留。请在「代理地址」核对并更改端口。";
                ready.TrySetResult(false);
            }
            else if (args.Data.IndexOf("Parse config error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                args.Data.IndexOf("configuration test failed", StringComparison.OrdinalIgnoreCase) >= 0)
                failure = "Mihomo 拒绝了配置，请检查原配置、规则及出口名称。";
            if (args.Data.IndexOf(" --> ", StringComparison.Ordinal) >= 0)
            {
                ConnectionRecord entry = ParseConnection(args.Data, Endpoints.ProbePort);
                if (entry != null)
                {
                    AddLog(entry.Problem == null ? "info" : "warning", entry.Target + " → " + entry.Outlet + " · " +
                        (entry.Problem ?? "连接已交给出口") + " · " + entry.MatchedRule);
                    events.Enqueue(entry);
                    if (Interlocked.Increment(ref eventCount) > 256)
                    {
                        ConnectionRecord discarded;
                        if (events.TryDequeue(out discarded))
                            Interlocked.Decrement(ref eventCount);
                    }
                }
            }
            else if (listener >= 0)
            {
                var address = Regex.Match(args.Data, @"127\.0\.0\.1:\d{1,5}");
                if (address.Success)
                    AddLog("info", "本地入口已监听 " + address.Value);
            }
            else if (args.Data.Contains("RESTful API listening"))
                AddLog("info", "本机核心管理接口已就绪。");
            else if (args.Data.Contains("Initial configuration complete"))
                AddLog("info", "代理配置加载完成。");
            else if (args.Data.Contains("Start initial configuration"))
                AddLog("info", "开始加载代理配置。");
            else if (Regex.IsMatch(args.Data, @"level=(?:warning|warn|error|fatal)|""level""\s*:\s*""(?:warning|warn|error|fatal)"""))
            {
                // 核心原文可能含订阅 URL、认证或本机路径，只保留已分类的诊断摘要。
                string lower = args.Data.ToLowerInvariant();
                string message = failure ?? (lower.Contains("provider") || lower.Contains("download") || lower.Contains("geosite") || lower.Contains("geoip")
                    ? "节点或规则资源加载异常，请检查源配置和网络。" : lower.Contains("cache")
                    ? "核心缓存读取异常，请查看工作区和资源目录。" : DescribeFailure(args.Data));
                AddLog("warning", message);
            }
        }

        internal bool TryReadConnection(out ConnectionRecord entry)
        {
            if (!events.TryDequeue(out entry))
                return false;
            Interlocked.Decrement(ref eventCount);
            return true;
        }

        internal static ConnectionRecord ParseConnection(string line, int probePort)
        {
            Match match = FailedConnection.Match(line);
            bool failed = match.Success;
            string problem = match.Success ? (match.Groups["policy"].Value == "REJECT" ?
                "规则拒绝连接" : DescribeFailure(match.Groups["detail"].Value)) : null;
            if (!match.Success)
                match = Connection.Match(line);
            string destination = match.Groups["target"].Value;
            if (!match.Success || destination == "127.0.0.1:" + probePort)
                return null;
            string matchedRule = match.Groups["rule"].Value;
            int separator = matchedRule.IndexOf('/');
            if (failed && separator >= 0)
                matchedRule = matchedRule.Substring(0, separator) + "(" + matchedRule.Substring(separator + 1) + ")";
            string policy = match.Groups["policy"].Value;
            if (policy == "REJECT" || policy == "REJECT-DROP" ||
                policy.EndsWith("[REJECT]", StringComparison.Ordinal) || policy.EndsWith("[REJECT-DROP]", StringComparison.Ordinal))
                problem = "规则拒绝连接";
            return new ConnectionRecord(destination, policy, problem, matchedRule);
        }

        private static string DescribeFailure(string detail)
        {
            string text = detail.ToLowerInvariant();
            if (text.Contains("timeout") || text.Contains("deadline exceeded") || text.Contains("timed out"))
                return "连接超时";
            if (text.Contains("dns") || text.Contains("no such host") || text.Contains("resolve"))
                return "域名解析失败";
            if (text.Contains("tls") || text.Contains("certificate") || text.Contains("x509"))
                return "TLS 或证书校验失败";
            if (text.Contains("authentication") || text.Contains("need auth") ||
                text.Contains("unauthorized") || text.Contains("407"))
                return "出口认证失败";
            if (text.Contains("refused") || text.Contains("actively refused"))
                return "目标拒绝连接";
            if (text.Contains("unreachable"))
                return "目标网络不可达";
            return "出口连接失败";
        }

#if NET10_0_OR_GREATER
        internal Task StopProcessAsync()
        {
            lifetime.Dispose();
            return process.WaitForExitAsync();
        }
#endif

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
            }
            lifetime.Dispose();
            controller.Dispose();
            activeConfiguration = null;
            process.Dispose();
            if (probe != null)
                probe.Stop();
            ended.TrySetResult(-1);
            ready.TrySetResult(false);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, IntPtr information, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    }
}
