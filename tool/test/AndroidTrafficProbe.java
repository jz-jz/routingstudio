package com.routingstudio.testprobe;

import android.app.Activity;
import android.os.Bundle;
import android.util.Log;

import java.io.EOFException;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;

public final class AndroidTrafficProbe extends Activity {
    private static final String TAG = "RoutingTrafficProbe";
    private static final String EMULATOR_HOST = "10.0.2.2";
    private static final String IPV6_TEST_HOST = "2001:db8::42";
    // Slirp 的 IPv6 宿主地址对应宿主机的 ::1。
    private static final String EMULATOR_HOST_IPV6 = "fec0::2";
    private static final String TEST_DOMAIN = "routingstudio-probe.test";
    private static final int TIMEOUT_MS = 3500;

    @Override
    protected void onCreate(Bundle savedState) {
        super.onCreate(savedState);
        String mode = getIntent().getStringExtra("mode");
        String nonce = getIntent().getStringExtra("nonce");
        int port = getIntent().getIntExtra("port", 0);
        if (!"ranchu".equals(android.os.Build.HARDWARE) ||
                nonce == null || !nonce.matches("[A-Za-z0-9_-]{1,32}") ||
                (!"tcp".equals(mode) && !"domain".equals(mode) && !"udp".equals(mode) &&
                        !"ipv6".equals(mode) && !"ipv6-direct".equals(mode) && !"ipv6-udp".equals(mode)) ||
                port < 1024 || port > 65535) {
            finish();
            return;
        }
        new Thread(() -> probe(mode, nonce, port), "routing-traffic-probe").start();
    }

    private void probe(String mode, String nonce, int port) {
        byte[] challenge = nonce.getBytes(StandardCharsets.US_ASCII);
        try {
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
