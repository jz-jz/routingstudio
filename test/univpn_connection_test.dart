import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/routing_design.dart';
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

  for (final previousPin in <String?>[null, 'A' * 64]) {
    testWidgets('证书失败先检查身份，${previousPin == null ? '首次信任' : '更新指纹'}后才能重新连接', (
      tester,
    ) async {
      final fingerprint = 'B' * 64;
      final site = <String, dynamic>{
        'host': 'vpn.example.com',
        'port': 443,
        'username': 'fixture-user',
        'certificateSha256': previousPin,
        'connection': {
          'status': 'failed',
          'certificateIssue': previousPin == null
              ? 'UntrustedRoot, NameMismatch'
              : 'PinMismatch',
          'error': '测试网关证书校验失败。',
        },
      };
      final sent = <(String, Json)>[];
      await showSite(tester, site, (name, [args = const {}]) async {
        sent.add((name, args));
        switch (name) {
          case 'inspectUniVpn':
            site['checkingServer'] = true;
          case 'trustUniVpnCertificate':
            site
              ..['certificateSha256'] = args['sha256']
              ..['connection'] = {'status': 'disconnected'};
          default:
            fail('意外的命令：$name');
        }
        return null;
      });
      final inspect = find.widgetWithText(FilledButton, '检查并核对证书');
      final connect = find.widgetWithText(FilledButton, '连接网关');
      expect(inspect, findsOneWidget);
      expect(connect, findsNothing);
      expect(find.text('修改 TLS 服务名'), findsNothing);
      expect(find.byType(TextField), findsNothing);
      expect(find.textContaining('请先检查并核对网关证书'), findsOneWidget);
      await tap(tester, inspect);
      await tester.pump(const Duration(seconds: 1));
      expect(sent.single.$1, 'inspectUniVpn');
      expect(sent.single.$2, {'index': 0});
      expect(find.text('正在检查服务器证书…'), findsOneWidget);

      site
        ..['checkingServer'] = false
        ..['serverIdentity'] = {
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
      await tester.pump(const Duration(seconds: 1));
      expect(find.text('SHA-256 指纹：$fingerprint'), findsOneWidget);
      expect(find.byType(TextField), findsNothing);
      await tap(tester, find.widgetWithText(OutlinedButton, '信任此证书…'));
      expect(find.textContaining('请先通过可信渠道核对'), findsOneWidget);
      await tap(tester, find.widgetWithText(FilledButton, '确认信任'));
      await tester.pump(const Duration(seconds: 1));
      expect(sent.map((call) => call.$1), [
        'inspectUniVpn',
        'trustUniVpnCertificate',
      ]);
      expect(sent.last.$2, {'index': 0, 'sha256': fingerprint});
      expect(inspect, findsNothing);
      expect(tester.widget<FilledButton>(connect).onPressed, isNotNull);
      await tap(tester, connect);
      expect(find.widgetWithText(TextField, '网关登录密码'), findsOneWidget);
      expect(sent, hasLength(2));
      expect(tester.takeException(), isNull);
    });
  }

  testWidgets('已固定的证书过期仍进入检查，不能确认信任或提交密码', (tester) async {
    final fingerprint = 'A' * 64;
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'certificateSha256': fingerprint,
      'connection': {
        'status': 'failed',
        'certificateIssue': 'TimeInvalid',
        'error': 'UniVPN 网关证书已过期或尚未生效。',
      },
    };
    final sent = <String>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add(name);
      expect(name, 'inspectUniVpn');
      site['serverIdentity'] = {
        'certificateSha256': fingerprint,
        'subject': 'CN=vpn.example.com',
        'validFrom': '2024-01-01T00:00:00Z',
        'validTo': '2025-01-01T00:00:00Z',
        'certificateTrusted': false,
        'protocol': 'legacy',
        'error': '网关证书已过期或尚未生效，不能确认信任。',
      };
      return null;
    });
    final inspect = find.widgetWithText(FilledButton, '检查并核对证书');
    await tap(tester, inspect);
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('网关证书已过期或尚未生效，不能确认信任。'), findsOneWidget);
    expect(find.widgetWithText(OutlinedButton, '信任此证书…'), findsNothing);
    expect(find.widgetWithText(FilledButton, '连接网关'), findsNothing);
    expect(find.byType(TextField), findsNothing);
    expect(inspect, findsOneWidget);
    expect(sent, ['inspectUniVpn']);
    expect(tester.takeException(), isNull);
  });

  testWidgets('仅 TLS 名称不匹配时可以修改名称，正式连接仍交由后台校验', (tester) async {
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'connection': {
        'status': 'failed',
        'certificateIssue': 'NameMismatch',
        'error': 'UniVPN TLS 服务名与网关证书不匹配。',
      },
      'serverIdentity': {
        'certificateSha256': 'A' * 64,
        'certificateTrusted': false,
        'protocol': 'legacy',
      },
    };
    final sent = <(String, Json)>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add((name, args));
      return '测试正式握手仍拒绝不受信任的证书';
    });
    await tap(tester, find.widgetWithText(OutlinedButton, '修改 TLS 服务名'));
    final tlsName = find.widgetWithText(TextField, 'TLS 服务名');
    expect(tlsName, findsOneWidget);
    await tester.ensureVisible(tlsName);
    await tester.enterText(tlsName, 'tls.example.com');
    final secret = find.widgetWithText(TextField, '网关登录密码');
    await tester.ensureVisible(secret);
    await tester.enterText(secret, 'fixture-only');
    final controller = tester.widget<TextField>(secret).controller!;
    await tap(tester, find.widgetWithText(FilledButton, '开始认证'));
    expect(sent.single.$1, 'connectUniVpn');
    expect(sent.single.$2['tlsName'], 'tls.example.com');
    expect(sent.single.$2.containsKey('certificateSha256'), isFalse);
    expect(find.text('测试正式握手仍拒绝不受信任的证书'), findsOneWidget);
    expect(controller.text, isEmpty);
    expect(tester.takeException(), isNull);
  });

  testWidgets('检查确认原身份恢复后可重新连接，不自动认证或要求重复信任', (tester) async {
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'connection': {
        'status': 'failed',
        'certificateIssue': 'ChainInvalid',
        'error': 'UniVPN 网关证书链或吊销状态校验失败。',
      },
    };
    final sent = <String>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add(name);
      expect(name, 'inspectUniVpn');
      site
        ..['connection'] = {'status': 'disconnected'}
        ..['serverIdentity'] = {
          'certificateSha256': 'A' * 64,
          'certificateTrusted': true,
          'protocol': 'legacy',
          'error': null,
        };
      return null;
    });
    await tap(tester, find.widgetWithText(FilledButton, '检查并核对证书'));
    await tester.pump(const Duration(seconds: 1));
    expect(find.widgetWithText(FilledButton, '检查并核对证书'), findsNothing);
    expect(
      tester
          .widget<FilledButton>(find.widgetWithText(FilledButton, '连接网关'))
          .onPressed,
      isNotNull,
    );
    expect(find.text('信任此证书…'), findsNothing);
    expect(sent, ['inspectUniVpn']);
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

  testWidgets('启用按需时默认保存密码，重开后复用并可忘记', (tester) async {
    const host = 'vpn.example.com';
    const gatewayId = 'fixture-gateway';
    final site = <String, dynamic>{
      'host': host,
      'port': 443,
      'username': 'fixture-user',
      'credential': {'gatewayId': gatewayId, 'saved': <Json>[]},
    };
    final sent = <(String, Json)>[];

    Future<String?> command(String name, [Json args = const {}]) async {
      sent.add((name, args));
      switch (name) {
        case 'connectUniVpn':
          if (args['remember'] == true) {
            site['credential'] = {
              'gatewayId': gatewayId,
              'saved': [
                {'domain': host, 'tlsName': host},
              ],
            };
          }
          if (args['onDemand'] == true) {
            site['connection'] = {'status': 'armed', 'onDemand': true};
          }
        case 'forgetUniVpnPassword':
          site['credential'] = {'gatewayId': gatewayId, 'saved': <Json>[]};
        default:
          fail('意外的命令：$name');
      }
      return null;
    }

    await showSite(tester, site, command);
    expect(find.text('网关密码未保存'), findsOneWidget);
    final connect = find.widgetWithText(FilledButton, '连接网关');
    await tap(tester, connect);
    await tap(tester, find.widgetWithText(ChoiceChip, '按需连接'));
    final remember = find.byKey(const ValueKey('remember-univpn-password'));
    expect(tester.widget<CheckboxListTile>(remember).value, isTrue);
    expect(sent, isEmpty);

    final input = find.widgetWithText(TextField, '网关登录密码');
    await tester.ensureVisible(input);
    await tester.enterText(input, ' fixture-only password ');
    final controller = tester.widget<TextField>(input).controller!;
    await tap(tester, find.widgetWithText(FilledButton, '启用按需'));
    expect(controller.text, isEmpty);
    expect(sent.single.$1, 'connectUniVpn');
    expect(sent.single.$2, {
      'expectedGateway': gatewayId,
      'domain': host,
      'tlsName': host,
      'onDemand': true,
      'remember': true,
      'useSaved': false,
      'secret': ' fixture-only password ',
    });
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('网关密码已保存'), findsOneWidget);
    expect(find.text('按需待命 · 命中流量后连接'), findsOneWidget);
    expect(find.text('已认证 · 网关隧道已建立'), findsNothing);

    await tester.pumpWidget(const SizedBox.shrink());
    site.remove('connection');
    await showSite(tester, site, command);
    await tap(tester, connect);
    expect(input, findsNothing);
    expect(find.text('将使用已保存的网关密码。'), findsOneWidget);
    await tap(tester, find.widgetWithText(FilledButton, '开始认证'));
    expect(sent.last.$1, 'connectUniVpn');
    expect(sent.last.$2, {
      'expectedGateway': gatewayId,
      'domain': host,
      'tlsName': host,
      'onDemand': false,
      'remember': false,
      'useSaved': true,
    });
    await tester.pump(const Duration(seconds: 1));
    await tap(tester, find.widgetWithText(TextButton, '忘记密码'));
    expect(sent.last.$1, 'forgetUniVpnPassword');
    expect(sent.last.$2, {
      'expectedGateway': gatewayId,
      'domain': host,
      'tlsName': host,
    });
    await tester.pump(const Duration(seconds: 1));
    expect(find.text('网关密码未保存'), findsOneWidget);
    await tap(tester, connect);
    expect(tester.widget<TextField>(input).controller!.text, isEmpty);
    expect(tester.takeException(), isNull);
  });

  final autoConnect = find.byKey(const ValueKey('univpn-auto-connect-0'));

  testWidgets('自动认证仅对新宿主和已保存配置开放，认证域和 TLS 必须同时匹配', (tester) async {
    const host = 'vpn.example.com';
    final credentials = <String, dynamic>{
      'gatewayId': 'fixture',
      'saved': <Json>[],
    };
    final site = <String, dynamic>{
      'host': host,
      'port': 443,
      'username': 'fixture-user',
      'credential': credentials,
    };
    await showSite(
      tester,
      site,
      (name, [args = const {}]) async => fail('意外提交：$name'),
    );
    expect(autoConnect, findsNothing);
    credentials['autoConnectSupported'] = true;
    await tester.pump(const Duration(seconds: 1));
    RoutingSwitchTile tile() => tester.widget<RoutingSwitchTile>(autoConnect);
    expect(tile().onChanged, isNull);
    credentials['saved'] = [
      {'domain': 'Office', 'tlsName': host},
    ];
    await tester.pump(const Duration(seconds: 1));
    expect(tile().value, isFalse);
    expect(tile().onChanged, isNotNull);
    site['connection'] = {'status': 'disconnecting'};
    await tester.pump(const Duration(seconds: 1));
    expect(tile().onChanged, isNull);
    expect(find.text('正在断开网关…'), findsOneWidget);
    site['connection'] = {'status': 'disconnected'};
    await tester.pump(const Duration(seconds: 1));
    expect(tile().onChanged, isNotNull);
    await tap(tester, find.widgetWithText(FilledButton, '连接网关'));
    await tap(tester, find.text('高级设置'));
    final domain = find.widgetWithText(TextField, '认证域');
    final tls = find.widgetWithText(TextField, 'TLS 服务名');
    await tester.enterText(domain, 'office');
    await tester.pump();
    expect(tile().onChanged, isNull);
    await tester.enterText(domain, 'Office');
    await tester.enterText(tls, 'other.example.com');
    await tester.pump();
    expect(tile().onChanged, isNull);
    await tester.enterText(tls, ' VPN.EXAMPLE.COM ');
    await tester.pump();
    expect(tile().onChanged, isNotNull);
    await tap(tester, find.widgetWithText(TextButton, '更新密码'));
    expect(tile().onChanged, isNull);
    expect(tester.takeException(), isNull);
  });

  testWidgets('多配置需明确选择，授权等候快照，编辑其他配置时也只撤销原授权', (tester) async {
    const first = {'domain': 'Office', 'tlsName': 'one.example.com'};
    const second = {'domain': 'Lab', 'tlsName': 'two.example.com'};
    final credentials = <String, dynamic>{
      'gatewayId': 'fixture',
      'autoConnectSupported': true,
      'saved': [first, second],
    };
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'credential': credentials,
    };
    final sent = <Json>[];
    final reply = Completer<String?>();
    await showSite(tester, site, (name, [args = const {}]) async {
      expect(name, 'setUniVpnAutoConnect');
      sent.add(args);
      return args['enabled'] == true ? reply.future : '未能撤销该授权。';
    });
    RoutingSwitchTile tile() => tester.widget<RoutingSwitchTile>(autoConnect);
    expect(tile().onChanged, isNull);
    await tap(tester, find.text('选择已保存的认证配置'));
    await tap(tester, find.text('Lab · two.example.com'));
    await tester.ensureVisible(autoConnect);
    await tester.tap(autoConnect);
    await tester.pump();
    expect(sent.single, {
      'expectedGateway': 'fixture',
      ...second,
      'enabled': true,
    });
    expect(tile().onChanged, isNull);
    expect(tile().value, isFalse);
    reply.complete(null);
    await tester.pump();
    expect(tile().onChanged, isNull);
    expect(tile().value, isFalse);
    credentials['autoScope'] = second;
    await tester.pump(const Duration(seconds: 1));
    expect(tile().value, isTrue);
    expect(find.text('已认证 · 网关隧道已建立'), findsNothing);
    await tap(tester, find.widgetWithText(FilledButton, '连接网关'));
    await tap(tester, find.text('选择已保存的认证配置'));
    await tap(tester, find.text('Office · one.example.com'));
    await tap(tester, autoConnect);
    expect(sent, hasLength(2));
    expect(sent.last, {
      'expectedGateway': 'fixture',
      ...second,
      'enabled': false,
    });
    expect(find.text('未能撤销该授权。'), findsOneWidget);
    expect(tile().value, isTrue);
    expect(tester.takeException(), isNull);
  });

  testWidgets('自动认证不绕过验证码，证书失败仍能撤销原授权但不能重新开启', (tester) async {
    const scope = {'domain': 'Office', 'tlsName': 'one.example.com'};
    final credentials = <String, dynamic>{
      'gatewayId': 'fixture',
      'autoConnectSupported': true,
      'autoScope': scope,
      'saved': [scope],
    };
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'fixture-user',
      'credential': credentials,
      'connection': {
        'status': 'waitingOtp',
        'needsOtp': true,
        'onDemand': true,
      },
    };
    final sent = <Json>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      expect(name, 'setUniVpnAutoConnect');
      sent.add(args);
      credentials.remove('autoScope');
      return null;
    });
    expect(find.text('网关需要验证码'), findsOneWidget);
    expect(find.widgetWithText(TextField, '验证码'), findsOneWidget);
    expect(sent, isEmpty);
    site['connection'] = {'status': 'failed', 'certificateIssue': 'Untrusted'};
    await tester.pump(const Duration(seconds: 1));
    await tap(tester, autoConnect);
    expect(sent.single, {
      'expectedGateway': 'fixture',
      ...scope,
      'enabled': false,
    });
    await tester.pump(const Duration(seconds: 1));
    final tile = tester.widget<RoutingSwitchTile>(autoConnect);
    expect(tile.value, isFalse);
    expect(tile.onChanged, isNull);
    expect(find.text('检查并核对证书'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('用新密码更新保存的认证配置，取消记住时仅提交本次登录', (tester) async {
    const domain = 'OfficeRealm';
    const tlsName = 'tls.example.com';
    final site = <String, dynamic>{
      'host': 'vpn.example.com',
      'port': 16443,
      'username': 'fixture-user',
      'credential': {
        'gatewayId': 'fixture-gateway',
        'saved': [
          {'domain': domain, 'tlsName': tlsName},
        ],
      },
    };
    final sent = <(String, Json)>[];
    await showSite(tester, site, (name, [args = const {}]) async {
      sent.add((name, args));
      return '测试拒绝本次连接';
    });
    await tap(tester, find.widgetWithText(FilledButton, '连接网关'));
    expect(find.text('认证域 $domain · TLS $tlsName'), findsOneWidget);
    await tap(tester, find.widgetWithText(TextButton, '更新密码'));
    final input = find.widgetWithText(TextField, '网关登录密码');
    expect(tester.widget<TextField>(input).controller!.text, isEmpty);
    await tester.ensureVisible(input);
    await tester.enterText(input, 'fixture-replacement');
    await tap(tester, find.byKey(const ValueKey('remember-univpn-password')));
    await tap(tester, find.widgetWithText(FilledButton, '开始认证'));
    expect(sent.single.$1, 'connectUniVpn');
    expect(sent.single.$2, {
      'expectedGateway': 'fixture-gateway',
      'domain': domain,
      'tlsName': tlsName,
      'onDemand': false,
      'remember': false,
      'useSaved': false,
      'secret': 'fixture-replacement',
    });
    expect(find.text('测试拒绝本次连接'), findsOneWidget);
    expect(find.text('网关密码已保存'), findsOneWidget);
  });
}

Future<void> tap(WidgetTester tester, Finder target) async {
  await tester.ensureVisible(target);
  await tester.tap(target);
  await tester.pumpAndSettle();
}
