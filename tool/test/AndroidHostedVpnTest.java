package com.routingstudio.testprobe;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.Message;
import android.os.Messenger;
import android.os.Parcel;
import android.os.ParcelFileDescriptor;
import android.os.ResultReceiver;
import android.os.SystemClock;

import java.io.File;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;

public final class AndroidHostedVpnTest extends Instrumentation {
    private static final String APP = "com.routingstudio.routing_studio";
    private static final String SELECTED = "com.routingstudio.testprobe.selected";
    private static final String ALTERNATE = "com.routingstudio.testprobe.alternate";
    private static final String EXCLUDED = "com.routingstudio.testprobe.excluded";
    private static final int AAAA_PROBE_PORT = 18291;
    private static final int VPN_COMMAND = 3;
    private final LinkedBlockingQueue<String> status = new LinkedBlockingQueue<>();

    @Override
    public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        start();
    }

    @Override
    public void onStart() {
        Bundle result = new Bundle();
        try {
            Context context = getTargetContext();
            Intent launcher = context.getPackageManager().getLaunchIntentForPackage(APP);
            if (launcher == null) throw new AssertionError("No production launcher");
            launcher.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            startActivitySync(launcher);
            try (FileOutputStream profile = new FileOutputStream(new File(
                    context.getNoBackupFilesDir(), "routing-vpn-profile.yml"))) {
                profile.write(PROFILE.getBytes(StandardCharsets.UTF_8));
            }

            verifyAtomicProfileRecovery(context);
            verifyConcurrentProfileAccess(context);
            probe("baseline", SELECTED, "tcp", 17280, true);
            boolean directIpv6Available = checkDirectIpv6Baseline();
            if (directIpv6Available) probe("ipv6-udp-baseline", ALTERNATE, "ipv6-udp", 17288, true);
            ResultReceiver receiver = new ResultReceiver(new Handler(Looper.getMainLooper())) {
                @Override
                protected void onReceiveResult(int resultCode, Bundle data) {
                    status.add(data.getString("state"));
                }
            };
            // 独立 VPN 进程没有 instrumentation 的类加载器，只传系统 ResultReceiver 的 Binder 代理。
            Parcel parcel = Parcel.obtain();
            ResultReceiver remoteReceiver;
            try {
                receiver.writeToParcel(parcel, 0);
                parcel.setDataPosition(0);
                remoteReceiver = ResultReceiver.CREATOR.createFromParcel(parcel);
            } finally {
                parcel.recycle();
            }
            context.startForegroundService(service("START")
                    .putStringArrayListExtra("packages", new ArrayList<>(List.of(SELECTED, ALTERNATE)))
                    .putExtra("status", remoteReceiver));
            expectState("connected");
            probe("direct", SELECTED, "tcp", 17280, true);
            probe("http", SELECTED, "domain", 18281, true);
            probe("alternate-owner", ALTERNATE, "domain", 18281, true);
            probe("socks5", SELECTED, "domain", 18282, true);
            probe("https", SELECTED, "domain", 18283, true);
            probe("untrusted-https", SELECTED, "domain", 18284, false);
            probe("wrong-https-host", SELECTED, "domain", 18287, false);
            probe("ipv6-proxy", SELECTED, "ipv6", 18289, true);
            probe("ipv6-aaaa-proxy", SELECTED, "aaaa", AAAA_PROBE_PORT, true);
            if (directIpv6Available) {
                probe("ipv6-direct", SELECTED, "ipv6-direct", 18290, true);
                probe("ipv6-direct-rejected", ALTERNATE, "ipv6-direct", 18290, false);
                probe("ipv6-direct-udp", ALTERNATE, "ipv6-udp", 17288, true);
                probe("ipv6-blocked-udp", SELECTED, "ipv6-udp", 17288, false);
            }
            probe("proxy-rejected", SELECTED, "tcp", 17286, false);
            probe("blocked", SELECTED, "tcp", 17285, false);
            probe("unselected", EXCLUDED, "tcp", 17285, true);
            probe("direct-udp", ALTERNATE, "udp", 17288, true);
            probe("blocked-udp", SELECTED, "udp", 17288, false);
            probe("unselected-udp", EXCLUDED, "udp", 17288, true);
            verifyIpv6Reload(context);
            ConnectivityManager connectivity = context.getSystemService(ConnectivityManager.class);
            Network vpn = connectivity.getActiveNetwork();
            NetworkCapabilities vpnCaps = vpn == null ? null : connectivity.getNetworkCapabilities(vpn);
            if (vpnCaps == null || !vpnCaps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) {
                throw new AssertionError("停止前未看到受管应用的默认 VPN 网络");
            }
            context.startService(service("STOP"));
            expectState("stopped");
            awaitVpnTeardown(connectivity, vpn);
            probe("disconnected", SELECTED, "tcp", 17285, true);
            result.putString("routingstudio_hosted_vpn", "passed");
            finish(Activity.RESULT_OK, result);
        } catch (Exception | AssertionError failure) {
            result.putString("routingstudio_hosted_vpn", failure.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void verifyIpv6Reload(Context context) throws Exception {
        Class<?> type = context.getClassLoader().loadClass(APP + ".VpnProfileStore");
        Object store = type.getDeclaredConstructor(Context.class).newInstance(context);
        java.lang.reflect.Method setIpv6 = type.getDeclaredMethod("setIpv6", String.class);
        var bindings = new LinkedBlockingQueue<IBinder>();
        var replies = new LinkedBlockingQueue<Bundle>();
        var observer = new Messenger(new Handler(Looper.getMainLooper(), message -> {
            if (message.what != VPN_COMMAND) return false;
            replies.add(message.getData());
            return true;
        }));
        var connection = new ServiceConnection() {
            @Override
            public void onServiceConnected(ComponentName name, IBinder service) {
                bindings.add(service);
            }

            @Override
            public void onServiceDisconnected(ComponentName name) {
            }
        };
        if (!context.bindService(service("OBSERVE"), connection, 0)) {
            throw new AssertionError("Cannot observe running VPN for IPv6 profile reload");
        }
        try {
            IBinder binder = bindings.poll(5, TimeUnit.SECONDS);
            if (binder == null) throw new AssertionError("No VPN binder for IPv6 profile reload");
            var remote = new Messenger(binder);
            setIpv6.invoke(store, "disabled");
            reloadProfile(remote, observer, replies, 1);
            String challenge = UUID.randomUUID().toString().replace("-", "");
            String outcome = runProbe("ipv6-aaaa-disabled", SELECTED, "aaaa-nodata", AAAA_PROBE_PORT, challenge);
            if (!"AAAA_NODATA".equals(outcome)) throw new AssertionError("ipv6-aaaa-disabled: " + outcome);
            sendStatus(0, message("vpn_case", "ipv6-aaaa-disabled " + challenge));

            setIpv6.invoke(store, "source");
            reloadProfile(remote, observer, replies, 2);
            probe("ipv6-aaaa-reenabled", SELECTED, "aaaa", AAAA_PROBE_PORT, true);
        } finally {
            context.unbindService(connection);
        }
    }

    private static void reloadProfile(Messenger service, Messenger observer, LinkedBlockingQueue<Bundle> replies,
                                      int requestId) throws Exception {
        Message request = Message.obtain(null, VPN_COMMAND);
        request.replyTo = observer;
        Bundle args = message("command", "reloadProfile");
        args.putInt("requestId", requestId);
        request.setData(args);
        service.send(request);
        Bundle response = replies.poll(5, TimeUnit.SECONDS);
        if (response == null || response.getInt("requestId") != requestId || response.containsKey("error")) {
            throw new AssertionError("VPN profile reload was not acknowledged: " + response);
        }
    }

    private void verifyAtomicProfileRecovery(Context context) throws Exception {
        File base = new File(context.getNoBackupFilesDir(), "routing-vpn-profile.yml");
        File backup = new File(base.getPath() + ".bak");
        Class<?> type = context.getClassLoader().loadClass(APP + ".VpnProfileStore");
        Object store = type.getDeclaredConstructor(Context.class).newInstance(context);
        byte[] expected = PROFILE.getBytes(StandardCharsets.UTF_8);
        // 真实 AtomicFile 的旧版恢复布局：仅剩备份，或备份旁存在未提交的新正文。
        for (boolean partialBase : new boolean[] {false, true}) {
            runOnMainSync(() -> {
                // 与启动页的主线程读取分开，原子地布置一次已经中断的持久状态。
                if (!base.renameTo(backup)) throw new AssertionError("Cannot stage interrupted profile write");
                if (partialBase) {
                    try (FileOutputStream partial = new FileOutputStream(base)) {
                        partial.write("rules: [incomplete".getBytes(StandardCharsets.UTF_8));
                    } catch (java.io.IOException error) {
                        throw new AssertionError("Cannot stage partial profile write", error);
                    }
                }
            });
            if (!Boolean.TRUE.equals(type.getDeclaredMethod("exists").invoke(store))) {
                throw new AssertionError("Interrupted atomic profile write was reported missing");
            }
            byte[] restored = (byte[]) type.getDeclaredMethod("read").invoke(store);
            if (!java.util.Arrays.equals(expected, restored) || backup.exists()) {
                throw new AssertionError("Atomic profile recovery did not preserve committed data");
            }
        }
        sendStatus(0, message("profile_recovery", "passed"));
    }

    private void verifyConcurrentProfileAccess(Context context) throws Exception {
        Class<?> type = context.getClassLoader().loadClass(APP + ".VpnProfileStore");
        Object writer = type.getDeclaredConstructor(Context.class).newInstance(context);
        Object reader = type.getDeclaredConstructor(Context.class).newInstance(context);
        byte[] expected = PROFILE.getBytes(StandardCharsets.UTF_8);
        Object preview = type.getDeclaredMethod("previewImport", java.io.InputStream.class)
                .invoke(writer, new java.io.ByteArrayInputStream(expected));
        java.lang.reflect.Method confirm = type.getDeclaredMethod("confirmImport", preview.getClass());
        java.lang.reflect.Method exists = type.getDeclaredMethod("exists");
        java.lang.reflect.Method read = type.getDeclaredMethod("read");
        java.util.concurrent.atomic.AtomicReference<Exception> failure = new java.util.concurrent.atomic.AtomicReference<>();
        java.util.concurrent.CountDownLatch start = new java.util.concurrent.CountDownLatch(1);
        Thread writing = new Thread(() -> {
            try {
                start.await();
                for (int i = 0; i < 40; i++) confirm.invoke(writer, preview);
            } catch (Exception error) { failure.set(error); }
        });
        Thread reading = new Thread(() -> {
            try {
                start.await();
                for (int i = 0; i < 80; i++) {
                    if (!Boolean.TRUE.equals(exists.invoke(reader)) ||
                            !java.util.Arrays.equals(expected, (byte[]) read.invoke(reader)))
                        throw new java.io.IOException("并发读取恢复了仍在写入的 AtomicFile");
                }
            } catch (Exception error) { failure.set(error); }
        });
        writing.start();
        reading.start();
        start.countDown();
        writing.join(15_000);
        reading.join(15_000);
        if (writing.isAlive() || reading.isAlive() || failure.get() != null)
            throw new AssertionError("配置原子写入与多实例读取未串行完成", failure.get());
        sendStatus(0, message("profile_concurrency", "passed"));
    }

    private void expectState(String expected) throws InterruptedException {
        for (int i = 0; i < 4; ++i) {
            String actual = status.poll(12, TimeUnit.SECONDS);
            if (expected.equals(actual)) return;
            if (!"starting".equals(actual) && !"stopping".equals(actual)) {
                throw new AssertionError("Expected " + expected + " but got " + actual);
            }
        }
        throw new AssertionError("No " + expected + " status");
    }

    private void awaitVpnTeardown(ConnectivityManager connectivity, Network vpn) {
        // 服务关闭 TUN 句柄后，Android 还需要撤销 VPN 网络并恢复默认路由。
        long stoppedAt = SystemClock.elapsedRealtime();
        while (true) {
            boolean vpnPresent = connectivity.getNetworkCapabilities(vpn) != null;
            Network active = connectivity.getActiveNetwork();
            NetworkCapabilities caps = active == null ? null : connectivity.getNetworkCapabilities(active);
            long elapsed = SystemClock.elapsedRealtime() - stoppedAt;
            if (!vpnPresent && caps != null && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) {
                sendStatus(0, message("vpn_teardown_ms", Long.toString(elapsed)));
                return;
            }
            if (elapsed >= 5_000) {
                throw new AssertionError("等待 VPN 撤网超时，旧网络存在=" + vpnPresent + "，默认网络=" + active);
            }
            SystemClock.sleep(50);
        }
    }

    private Intent service(String action) {
        return new Intent(APP + ".vpn." + action).setClassName(APP, APP + ".RoutingVpnService");
    }

    private boolean checkDirectIpv6Baseline() {
        String challenge = UUID.randomUUID().toString().replace("-", "");
        String outcome = runProbe("ipv6-direct-baseline", SELECTED, "ipv6-direct", 18290, challenge);
        if ("ECHO".equals(outcome)) {
            sendStatus(0, message("vpn_case", "ipv6-direct-baseline " + challenge));
            return true;
        }
        if (!outcome.startsWith("IO_")) throw new AssertionError("ipv6-direct-baseline: " + outcome);
        // 在 VPN 启动前确认该模拟器是否能通过 IPv6 访问宿主回环。
        sendStatus(0, message("ipv6_direct_unavailable", outcome));
        return false;
    }

    private void probe(String name, String app, String mode, int port, boolean success) {
        String challenge = UUID.randomUUID().toString().replace("-", "");
        String outcome = runProbe(name, app, mode, port, challenge);
        if (!(success ? "ECHO".equals(outcome) : outcome.startsWith("IO_"))) {
            throw new AssertionError(name + ": " + outcome);
        }
        sendStatus(0, message("vpn_case", name + " " + challenge));
    }

    private String runProbe(String name, String app, String mode, int port, String challenge) {
        String start = shell("am start -W -n " + app + "/com.routingstudio.testprobe.AndroidTrafficProbe"
                + " --es mode " + mode + " --ei port " + port + " --es nonce " + challenge);
        if (start.contains("Error") || start.contains("Exception")) throw new AssertionError(start);
        long until = SystemClock.elapsedRealtime() + (mode.startsWith("aaaa") ? 12_000 : 8_000);
        while (SystemClock.elapsedRealtime() < until) {
            String logs = shell("logcat -d -s RoutingTrafficProbe:I '*:S'");
            for (String line : logs.split("\n")) {
                int index = line.indexOf(challenge);
                if (index < 0) continue;
                return line.substring(index + challenge.length()).trim();
            }
            SystemClock.sleep(100);
        }
        throw new AssertionError(name + ": no result from separate app UID");
    }

    private String shell(String command) {
        try (ParcelFileDescriptor.AutoCloseInputStream input = new ParcelFileDescriptor.AutoCloseInputStream(
                getUiAutomation().executeShellCommand(command))) {
            return new String(input.readAllBytes(), StandardCharsets.UTF_8);
        } catch (java.io.IOException failure) {
            throw new AssertionError(failure);
        }
    }

    private static Bundle message(String key, String value) {
        Bundle result = new Bundle();
        result.putString(key, value);
        return result;
    }

    private static final String PROFILE = """
            ipv6: true
            proxies:
              - name: HostedHttp
                type: http
                server: 10.0.2.2
                port: 17281
                username: fixture
                password: fixture-token
              - name: HostedSocks
                type: socks5
                server: 10.0.2.2
                port: 17282
                username: fixture
                password: fixture-token
              - name: HostedHttps
                type: https
                server: 10.0.2.2
                port: 17283
              - name: UntrustedHttps
                type: https
                server: 10.0.2.2
                port: 17284
              - name: WrongHostHttps
                type: https
                server: 10.0.2.2
                port: 17287
            rules:
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.selected),(IP-CIDR,10.0.2.2/32,no-resolve),(DST-PORT,17280)),DIRECT'
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.selected),(DOMAIN,routingstudio-probe.test),(DST-PORT,18281)),HostedHttp'
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.alternate),(DOMAIN,routingstudio-probe.test),(DST-PORT,18281)),HostedSocks'
              - 'AND,((DOMAIN,routingstudio-probe.test),(DST-PORT,18282)),HostedSocks'
              - 'AND,((DOMAIN,routingstudio-probe.test),(DST-PORT,18283)),HostedHttps'
              - 'AND,((DOMAIN,routingstudio-probe.test),(DST-PORT,18284)),UntrustedHttps'
              - 'AND,((DOMAIN,routingstudio-probe.test),(DST-PORT,18287)),WrongHostHttps'
              - 'AND,((IP-CIDR6,2001:db8::42/128,no-resolve),(DST-PORT,18289)),HostedHttp'
              - 'AND,((DOMAIN,routingstudio-ipv6.test),(DST-PORT,18291)),HostedHttp'
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.selected),(IP-CIDR6,fec0::2/128,no-resolve),(DST-PORT,18290)),DIRECT'
              - 'AND,((IP-CIDR,10.0.2.2/32,no-resolve),(DST-PORT,17286)),HostedHttp'
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.alternate),(NETWORK,udp),(DST-PORT,17288)),DIRECT'
              - 'AND,((PROCESS-NAME,com.routingstudio.testprobe.selected),(NETWORK,udp),(DST-PORT,17288)),REJECT'
              - MATCH,REJECT
            """;
}
