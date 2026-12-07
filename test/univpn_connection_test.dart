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
        'onDemand': false,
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

  Future<void> showSite(
    WidgetTester tester,
    Json site,
    StudioCommand command,
  ) async {
    await tester.pumpWidget(
      MaterialApp(
        theme: studioTheme(),
        home: Studio(
          page: 3,
          onNavigate: (_) {},
          snapshot: {
            'uniVpn': {
              'gateways': [site],
              'available': 0,
              'autoImport': false,
            },
          },
          working: false,
          command: command,
        ),
      ),
    );
    await tap(tester, find.byKey(const ValueKey('view-univpn')));
  }

  testWidgets('后台检查期间不能信任，显式确认后提交站点的完整证书指纹', (tester) async {
    const fingerprint =
        '0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF';
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'certificateSha256': List.filled(64, 'A').join(),
      'checkingServer': false,
    };
    final sent = <(String, Json)>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add((name, args));
      switch (name) {
        case 'inspectUniVpn':
          site['checkingServer'] = true;
        case 'trustUniVpnCertificate':
          site['certificateSha256'] = args['sha256'];
        default:
          fail('意外的命令：$name');
      }
      return null;
    });
    final inspect = find.widgetWithText(OutlinedButton, '检查服务器证书');
    final connect = find.widgetWithText(FilledButton, '连接网关');
    final trust = find.widgetWithText(OutlinedButton, '信任此证书…');
    await tap(tester, inspect);
    await tester.pump(const Duration(seconds: 1));
    expect(sent.single.$1, 'inspectUniVpn');
    expect(sent.single.$2, {'index': 0});
    expect(find.text('正在检查服务器证书…'), findsOneWidget);
    expect(tester.widget<OutlinedButton>(inspect).onPressed, isNull);
    expect(trust, findsNothing);

    final identity = <String, dynamic>{
      'certificateSha256': fingerprint,
      'subject': 'CN=vpn.example.com',
      'issuer': 'CN=Fixture CA',
      'validFrom': '2026-01-01T00:00:00Z',
      'validTo': '2028-01-01T00:00:00Z',
      'tlsServerName': 'vpn.example.com',
      'certificateTrusted': false,
      'protocol': 'legacy',
      'error': null,
    };
    site
      ..['checkingServer'] = false
      ..['serverIdentity'] = identity;
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('服务器证书与已固定的指纹不同。'), findsOneWidget);
    expect(find.text('UniVPN 协议：旧版'), findsOneWidget);
    expect(find.text('签发者：CN=Fixture CA'), findsOneWidget);
    expect(find.text('SHA-256 指纹：$fingerprint'), findsOneWidget);
    expect(tester.widget<FilledButton>(connect).onPressed, isNull);
    await tap(tester, trust);
    expect(find.text(fingerprint), findsOneWidget);
    expect(sent, hasLength(1));
    await tap(tester, find.widgetWithText(TextButton, '取消'));
    expect(sent, hasLength(1));

    await tap(tester, trust);
    site['serverIdentity'] = {...identity, 'certificateSha256': 'B' * 64};
    await tester.pump(const Duration(seconds: 1));
    await tap(tester, find.widgetWithText(FilledButton, '确认信任'));
    expect(sent, hasLength(1));
    expect(find.text('证书或连接状态已变化，请重新检查。'), findsOneWidget);

    site['serverIdentity'] = identity;
    await tester.pump(const Duration(seconds: 1));
    await tap(tester, trust);
    await tap(tester, find.widgetWithText(FilledButton, '确认信任'));
    expect(sent.last.$1, 'trustUniVpnCertificate');
    expect(sent.last.$2, {'index': 0, 'sha256': fingerprint});
    expect(sent, hasLength(2));
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('已固定此站点的证书指纹。'), findsOneWidget);
    expect(tester.widget<FilledButton>(connect).onPressed, isNotNull);
    expect(tester.takeException(), isNull);
  });

  testWidgets('按需待命不冒充连接成功，关闭按需不会保留输入或自动重试', (tester) async {
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
    };
    final sent = <(String, Json)>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add((name, args));
      site['connection'] = switch (name) {
        'connectUniVpn' => {'status': 'armed', 'onDemand': true},
        'disconnectUniVpn' => {'status': 'disconnected', 'onDemand': false},
        _ => fail('意外的命令：$name'),
      };
      return null;
    });
    final connect = find.widgetWithText(FilledButton, '连接网关');
    await tap(tester, connect);
    await tap(tester, find.widgetWithText(ChoiceChip, '按需连接'));
    expect(find.textContaining('5 分钟无实际流量'), findsOneWidget);
    final input = find.byKey(const ValueKey('univpn-secret-0'));
    await tester.ensureVisible(input);
    await tester.enterText(input, 'fixture-only');
    final controller = tester.widget<TextField>(input).controller!;
    final enable = find.widgetWithText(FilledButton, '启用按需');
    await tester.ensureVisible(enable);
    await tester.tap(enable);
    expect(controller.text, isEmpty);
    expect(sent.single.$1, 'connectUniVpn');
    expect(sent.single.$2['onDemand'], isTrue);
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('按需待命 · 命中流量后连接'), findsOneWidget);
    expect(find.text('已认证 · 网关隧道已建立'), findsNothing);

    site['connection'] = {
      'status': 'authenticated',
      'authenticated': true,
      'onDemand': true,
    };
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('已认证 · 网关隧道已建立'), findsOneWidget);
    site['connection'] = {'status': 'armed', 'onDemand': true};
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('按需待命 · 命中流量后连接'), findsOneWidget);
    await tap(tester, find.widgetWithText(OutlinedButton, '关闭按需'));
    expect(sent.last.$1, 'disconnectUniVpn');
    expect(sent.last.$2, {'index': 0});
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('网关未连接'), findsOneWidget);

    site['connection'] = {'status': 'failed', 'error': '测试网关认证失败。'};
    await tester.pump(const Duration(seconds: 2));
    expect(find.text('测试网关认证失败。'), findsOneWidget);
    expect(find.textContaining('失败后不会自动重试'), findsOneWidget);
    expect(sent, hasLength(2));
    await tap(tester, connect);
    expect(tester.widget<TextField>(input).controller!.text, isEmpty);
    expect(tester.takeException(), isNull);
  });
}

Future<void> tap(WidgetTester tester, Finder target) async {
  await tester.ensureVisible(target);
  await tester.tap(target);
  await tester.pumpAndSettle();
}
