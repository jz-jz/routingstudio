import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/studio.dart';

void main() {
  for (final (size, scale) in [
    (const Size(320, 568), 2.0),
    (const Size(1120, 760), 1.0),
  ]) {
    testWidgets('UniVPN 账号操作和状态在 ${size.width} px / ${scale}x 可用', (
      tester,
    ) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = size;
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);

      final snapshot =
          jsonDecode(
                File('test/fixtures/preview-empty.json').readAsStringSync(),
              )
              as Json;
      const host = 'vpn.example.com';
      const policy = 'UniVPN · vpn.example.com:443 · B2ECE9374412';
      final site = <String, dynamic>{
        'host': host,
        'port': 443,
        'username': 'fixture-user',
        'policy': policy,
      };
      final uniVpn = <String, dynamic>{
        'gateways': [site],
        'available': 0,
        'autoImport': false,
      };
      snapshot['uniVpn'] = uniVpn;
      final sent = <(String, Json)>[];
      final pending = {
        'connectUniVpn': Completer<String?>(),
        'submitUniVpnOtp': Completer<String?>(),
        'disconnectUniVpn': Completer<String?>(),
      };

      Future<void> tapTwiceBeforeRebuild(Finder button) async {
        await tester.ensureVisible(button);
        await tester.pump();
        final position = tester.getCenter(button);
        await tester.tapAt(position);
        await tester.tapAt(position);
      }

      void publish(
        String status, {
        bool authenticated = false,
        bool needsOtp = false,
        String? error,
        String? virtualAddress,
      }) {
        uniVpn['gateways'] = <Json>[
          {
            ...site,
            'connection': {
              'status': status,
              'authenticated': authenticated,
              'needsOtp': needsOtp,
              'error': error,
              'virtualAddress': virtualAddress,
            },
          },
        ];
      }

      await tester.pumpWidget(
        MaterialApp(
          theme: studioTheme(),
          builder: (context, child) => MediaQuery.withClampedTextScaling(
            minScaleFactor: scale,
            maxScaleFactor: scale,
            child: child!,
          ),
          home: Studio(
            page: 3,
            onNavigate: (_) {},
            snapshot: snapshot,
            working: false,
            command: (name, [args = const {}]) {
              final reply = pending[name];
              if (reply == null) fail('意外的 UniVPN 命令：$name');
              sent.add((name, Map<String, dynamic>.of(args)));
              return reply.future;
            },
          ),
        ),
      );
      final view = find.byKey(const ValueKey('view-univpn'));
      await tester.ensureVisible(view);
      await tester.tap(view);
      await tester.pumpAndSettle();
      expect(sent, isEmpty);
      expect(find.text('网关未连接'), findsOneWidget);
      final outletLabel = find.text('规则出口：$policy');
      expect(outletLabel, findsOneWidget);

      final openCredentials = find.widgetWithText(FilledButton, '连接网关');
      await tester.ensureVisible(openCredentials);
      await tester.tap(openCredentials);
      await tester.pumpAndSettle();
      final secretField = find.byKey(const ValueKey('univpn-secret-0'));
      await tester.ensureVisible(secretField);
      final secretInput = tester.widget<TextField>(secretField);
      expect(secretInput.obscureText, isTrue);
      const localSecret = ' fixture-only passphrase ';
      await tester.enterText(secretField, localSecret);
      await tapTwiceBeforeRebuild(find.widgetWithText(FilledButton, '开始认证'));
      expect(sent.map((call) => call.$1), ['connectUniVpn']);
      expect(sent.single.$2, {
        'index': 0,
        'secret': localSecret,
        'domain': host,
        'tlsName': host,
      });
      expect(secretInput.controller!.text, isEmpty);
      expect(pending['connectUniVpn']!.isCompleted, isFalse);
      await tester.pump();
      expect(secretField, findsNothing);
      expect(find.text('正在认证网关…'), findsOneWidget);

      pending['connectUniVpn']!.complete(null);
      await tester.pump();
      publish('waitingOtp', needsOtp: true);
      await tester.pump(const Duration(seconds: 1));
      expect(find.text('网关需要验证码'), findsOneWidget);
      expect(outletLabel, findsOneWidget);
      final otpField = find.byKey(const ValueKey('univpn-otp-0'));
      await tester.ensureVisible(otpField);
      final otpInput = tester.widget<TextField>(otpField);
      expect(otpInput.obscureText, isTrue);
      await tester.enterText(otpField, ' 721604 ');
      await tapTwiceBeforeRebuild(find.widgetWithText(FilledButton, '提交验证码'));
      expect(sent.map((call) => call.$1), ['connectUniVpn', 'submitUniVpnOtp']);
      expect(sent.last.$2, {'index': 0, 'code': '721604'});
      expect(otpInput.controller!.text, isEmpty);
      expect(pending['submitUniVpnOtp']!.isCompleted, isFalse);
      await tester.pump();
      expect(otpField, findsNothing);
      expect(find.text('正在认证网关…'), findsOneWidget);

      pending['submitUniVpnOtp']!.complete(null);
      await tester.pump();
      publish('authenticated', authenticated: true, virtualAddress: '10.0.0.8');
      await tester.pump(const Duration(seconds: 1));
      expect(find.text('已认证 · 网关隧道已建立'), findsOneWidget);
      expect(find.text('隧道虚拟地址：10.0.0.8'), findsOneWidget);
      expect(find.textContaining('系统流量接入：未启用'), findsOneWidget);
      expect(outletLabel, findsOneWidget);

      final disconnect = find.widgetWithText(OutlinedButton, '断开网关');
      await tester.ensureVisible(disconnect);
      await tester.tap(disconnect);
      await tester.pump();
      expect(sent.map((call) => call.$1), [
        'connectUniVpn',
        'submitUniVpnOtp',
        'disconnectUniVpn',
      ]);
      expect(sent.last.$2, {'index': 0});
      expect(find.text('正在断开网关…'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(disconnect).onPressed, isNull);
      final close = find.widgetWithText(TextButton, '关闭');
      await tester.ensureVisible(close);
      await tester.tap(close);
      await tester.pumpAndSettle();
      expect(find.byType(AlertDialog), findsNothing);
      expect(pending['disconnectUniVpn']!.isCompleted, isFalse);

      pending['disconnectUniVpn']!.complete(null);
      await tester.pump();
      const error = 'UniVPN TLS 握手或网关身份校验失败。';
      publish('failed', error: error);
      await tester.ensureVisible(view);
      await tester.tap(view);
      await tester.pumpAndSettle();
      expect(find.text('网关连接失败'), findsOneWidget);
      expect(find.text(error), findsOneWidget);
      expect(find.text('隧道虚拟地址：10.0.0.8'), findsNothing);
      expect(outletLabel, findsOneWidget);
      expect(sent, hasLength(3));

      await tester.tap(close);
      await tester.pumpAndSettle();
      expect(find.byType(AlertDialog), findsNothing);
      expect(tester.takeException(), isNull);
    });
  }
}
