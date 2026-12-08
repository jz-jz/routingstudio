package com.routingstudio.testprobe;

import android.app.Activity;
import android.net.DnsResolver;
import android.os.Bundle;
import android.os.CancellationSignal;
import android.util.Log;

import java.io.EOFException;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet6Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.List;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;

public final class AndroidTrafficProbe extends Activity {
    private static final String TAG = "RoutingTrafficProbe";
    private static final String EMULATOR_HOST = "10.0.2.2";
    private static final String IPV6_TEST_HOST = "2001:db8::42";
    // Slirp 的 IPv6 宿主地址对应宿主机的 ::1。
    private static final String EMULATOR_HOST_IPV6 = "fec0::2";
    private static final String TEST_DOMAIN = "routingstudio-probe.test";
    private static final String AAAA_TEST_DOMAIN = "routingstudio-ipv6.test";
    private static final byte[] SYNTHETIC_IPV6_PREFIX = {
            (byte) 0xfd, 0x59, (byte) 0xfa, 0x73, 0x46, (byte) 0xfb, 0, 0, 0, 0, 0, 0, 0, 0
    };
    private static final int TIMEOUT_MS = 3500;

    private record DnsAnswer(List<InetAddress> addresses, int rcode) {}

    @Override
    protected void onCreate(Bundle savedState) {
        super.onCreate(savedState);
        String mode = getIntent().getStringExtra("mode");
        String nonce = getIntent().getStringExtra("nonce");
        int port = getIntent().getIntExtra("port", 0);
        if (!"ranchu".equals(android.os.Build.HARDWARE) ||
                nonce == null || !nonce.matches("[A-Za-z0-9_-]{1,32}") ||
                (!"tcp".equals(mode) && !"domain".equals(mode) && !"udp".equals(mode) &&
                        !"ipv6".equals(mode) && !"ipv6-direct".equals(mode) && !"ipv6-udp".equals(mode) &&
                        !"aaaa".equals(mode) && !"aaaa-nodata".equals(mode)) ||
                port < 1024 || port > 65535) {
            finish();
            return;
        }
        new Thread(() -> probe(mode, nonce, port), "routing-traffic-probe").start();
    }

    private void probe(String mode, String nonce, int port) {
        byte[] challenge = nonce.getBytes(StandardCharsets.US_ASCII);
        try {
            if ("aaaa".equals(mode) || "aaaa-nodata".equals(mode)) {
                Log.i(TAG, nonce + " " + probeAaaa(port, challenge, "aaaa-nodata".equals(mode)));
                return;
            }
            InetAddress address = InetAddress.getByName(switch (mode) {
                case "domain" -> TEST_DOMAIN;
                case "ipv6" -> IPV6_TEST_HOST;
                case "ipv6-direct", "ipv6-udp" -> EMULATOR_HOST_IPV6;
                default -> EMULATOR_HOST;
            });
            if ("domain".equals(mode) && !address.getHostAddress().startsWith("198.18.")) {
                Log.i(TAG, nonce + " NOT_FAKE_IP");
                return;
            }
            boolean matched = "udp".equals(mode) || "ipv6-udp".equals(mode)
                    ? echoUdp(address, port, challenge)
                    : Arrays.equals(challenge, echoTcp(address, port, challenge));
            Log.i(TAG, nonce + " " + (matched ? "ECHO" : "MISMATCH"));
        } catch (IOException failure) {
            Log.i(TAG, nonce + " IO_" + failure.getClass().getSimpleName());
        } finally {
            runOnUiThread(this::finish);
        }
    }

    private static String probeAaaa(int port, byte[] challenge, boolean expectNoData) throws IOException {
        var cancellation = new CancellationSignal();
        var result = new CompletableFuture<DnsAnswer>();
        // 指定 AAAA 并绕过 DNS 缓存，以便在热更新后核验这一次实际查询。
        DnsResolver.getInstance().query(null, AAAA_TEST_DOMAIN, DnsResolver.TYPE_AAAA,
                DnsResolver.FLAG_NO_CACHE_LOOKUP | DnsResolver.FLAG_NO_CACHE_STORE, Runnable::run,
                cancellation, new DnsResolver.Callback<List<InetAddress>>() {
                    @Override
                    public void onAnswer(List<InetAddress> answer, int rcode) {
                        result.complete(new DnsAnswer(answer, rcode));
                    }

                    @Override
                    public void onError(DnsResolver.DnsException error) {
                        result.completeExceptionally(error);
                    }
                });
        DnsAnswer answer;
        try {
            answer = result.get(TIMEOUT_MS, TimeUnit.MILLISECONDS);
        } catch (ExecutionException failure) {
            return "AAAA_RESOLVER_ERROR_" + failure.getCause().getClass().getSimpleName();
        } catch (TimeoutException failure) {
            return "AAAA_TIMEOUT";
        } catch (InterruptedException failure) {
            Thread.currentThread().interrupt();
            return "AAAA_INTERRUPTED";
        } finally {
            cancellation.cancel();
        }
        if (answer.rcode() != 0) return "AAAA_RCODE_" + answer.rcode();
        if (answer.addresses().isEmpty()) return "AAAA_NODATA";
        if (expectNoData) return "AAAA_UNEXPECTED_ADDRESS";
        if (answer.addresses().size() != 1 || !(answer.addresses().get(0) instanceof Inet6Address address)) {
            return "AAAA_INVALID_ADDRESS";
        }
        int prefixLength = SYNTHETIC_IPV6_PREFIX.length;
        if (!Arrays.equals(SYNTHETIC_IPV6_PREFIX, 0, prefixLength, address.getAddress(), 0, prefixLength)) {
            return "AAAA_NOT_SYNTHETIC";
        }
        return Arrays.equals(challenge, echoTcp(address, port, challenge)) ? "ECHO" : "MISMATCH";
    }

    private static byte[] echoTcp(InetAddress address, int port, byte[] challenge) throws IOException {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(address, port), TIMEOUT_MS);
            socket.setSoTimeout(TIMEOUT_MS);
            socket.getOutputStream().write(challenge);
            byte[] answer = new byte[challenge.length];
            int offset = 0;
            while (offset < answer.length) {
                int count = socket.getInputStream().read(answer, offset, answer.length - offset);
                if (count == -1) throw new EOFException();
                offset += count;
            }
            return answer;
        }
    }

    private static boolean echoUdp(InetAddress address, int port, byte[] challenge) throws IOException {
        try (DatagramSocket socket = new DatagramSocket()) {
            socket.connect(address, port);
            socket.setSoTimeout(TIMEOUT_MS);
            socket.send(new DatagramPacket(challenge, challenge.length));
            // 同一个 UDP 套接字需要收齐服务端的两个响应，允许乱序。
            byte[][] expected = {Arrays.copyOf(challenge, challenge.length + 1),
                    Arrays.copyOf(challenge, challenge.length + 1)};
            expected[0][challenge.length] = 1;
            expected[1][challenge.length] = 2;
            int replies = 0;
            for (int i = 0; i < expected.length; ++i) {
                byte[] answer = new byte[64];
                DatagramPacket response = new DatagramPacket(answer, answer.length);
                socket.receive(response);
                byte[] payload = Arrays.copyOf(answer, response.getLength());
                if (Arrays.equals(payload, expected[0])) replies |= 1;
                else if (Arrays.equals(payload, expected[1])) replies |= 2;
                else return false;
            }
            return replies == 3;
        }
    }
}
