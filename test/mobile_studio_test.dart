import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/mobile_studio.dart';

void main() {
  const channel = MethodChannel('routingstudio/android_vpn');
  final messenger =
      TestWidgetsFlutterBinding.ensureInitialized().defaultBinaryMessenger;
  final calls = <String>[];
  var snapshotState = 'stopped';
  var hasProfile = true;
  Object? importResult;
  Object? connectionResult;
  Object? noticesResult;
  Object? uniVpnImport;
  Map<Object?, Object?>? savedUniVpn;
  PlatformException? ruleFailure;
  final savedRules = <Object?>[];

  setUp(() {
    calls.clear();
    snapshotState = 'stopped';
    hasProfile = true;
    importResult = null;
    connectionResult = false;
    noticesResult = null;
    uniVpnImport = null;
    savedUniVpn = null;
    ruleFailure = null;
    savedRules.clear();
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call.method);
      return switch (call.method) {
        'snapshot' => {
          'state': snapshotState,
          'hasProfile': hasProfile,
          'selected': ['net.example.selected'],
        },
        'chooseProfile' => switch (importResult) {
          final PlatformException error => throw error,
          _ => importResult,
        },
        'confirmClashImport' => true,
        'discardClashImport' => null,
        'connect' => switch (connectionResult) {
          final PlatformException error => throw error,
          _ => connectionResult,
        },
        'disconnect' => null,
        'applications' => [
          {'id': 'net.example.selected', 'label': 'Probe selected'},
          {'id': 'net.example.excluded', 'label': 'Probe excluded'},
        ],
        'quickRuleOutlets' => ['DIRECT', 'REJECT', 'Office'],
        'prependQuickRule' => () {
          savedRules.add(call.arguments);
          if (ruleFailure case final error?) throw error;
          return null;
        }(),
        'readBundledNotices' => switch (noticesResult) {
          final PlatformException error => throw error,
          _ => noticesResult,
        },
        'loadUniVpnSite' => savedUniVpn,
        'chooseUniVpnSite' => switch (uniVpnImport) {
          final PlatformException error => throw error,
          _ => uniVpnImport,
        },
        'saveUniVpnSite' =>
          savedUniVpn = call.arguments as Map<Object?, Object?>,
        _ => throw MissingPluginException(call.method),
      };
    });
  });

  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  Future<void> reportState(WidgetTester tester, String state) async {
    await messenger.handlePlatformMessage(
      channel.name,
      channel.codec.encodeMethodCall(MethodCall('vpnState', state)),
      null,
    );
    await tester.pump();
  }

  bool enabled(WidgetTester tester, String label) => tester
      .widget<FilledButton>(find.widgetWithText(FilledButton, label))
      .enabled;

  testWidgets('UniVPN username is previewed and saved only on confirmation', (
    tester,
  ) async {
    snapshotState = 'connected';
    uniVpnImport = {
      'host': 'vpn.example.com',
      'port': 443,
      'username': 'test-account',
    };
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('UniVPN 账号'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('选择 INI 文件'));
    await tester.pumpAndSettle();
    expect(find.text('网关：vpn.example.com · 端口：443'), findsOneWidget);
    expect(find.text('test-account'), findsOneWidget);
    expect(find.text('已预填用户名，请确认后保存。'), findsOneWidget);
    expect(savedUniVpn, isNull);

    await tester.tap(find.text('保存到本机'));
    await tester.pumpAndSettle();
    expect(savedUniVpn, uniVpnImport);
    expect(find.text('已保存在本机，未发起连接。'), findsOneWidget);

    await tester.pageBack();
    await tester.pumpAndSettle();
    expect(find.text('VPN 已连接'), findsOneWidget);
    await tester.tap(find.text('UniVPN 账号'));
    await tester.pumpAndSettle();
    expect(find.text('test-account'), findsOneWidget);
    expect(enabled(tester, '保存到本机'), isFalse);
    expect(calls, [
      'snapshot',
      'loadUniVpnSite',
      'chooseUniVpnSite',
      'saveUniVpnSite',
      'loadUniVpnSite',
    ]);
  });

  testWidgets(
    'UniVPN cancellation preserves the site and a blank import can be filled',
    (tester) async {
      savedUniVpn = {
        'host': 'old.example.com',
        'port': 8443,
        'username': 'old-account',
      };
      await tester.pumpWidget(const MobileRoutingStudio());
      await tester.pumpAndSettle();
      await tester.tap(find.text('UniVPN 账号'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('选择 INI 文件'));
      await tester.pumpAndSettle();
      expect(find.text('old-account'), findsOneWidget);

      uniVpnImport = PlatformException(code: 'univpn_invalid');
      await tester.tap(find.text('选择 INI 文件'));
      await tester.pumpAndSettle();
      expect(find.text('old-account'), findsOneWidget);
      expect(savedUniVpn?['username'], 'old-account');

      uniVpnImport = {'host': 'new.example.com', 'port': 443, 'username': null};
      await tester.tap(find.text('选择 INI 文件'));
      await tester.pumpAndSettle();
      expect(find.text('old-account'), findsNothing);
      expect(find.textContaining('配置未包含可用的用户名'), findsOneWidget);
      await tester.enterText(find.byType(TextField), 'new-account');
      await tester.tap(find.text('保存到本机'));
      await tester.pumpAndSettle();
      expect(savedUniVpn?['username'], 'new-account');
      expect(savedUniVpn?['host'], 'new.example.com');
    },
  );

  testWidgets('offline notices load without interrupting a VPN', (
    tester,
  ) async {
    snapshotState = 'connected';
    final pending = Completer<String>();
    noticesResult = pending.future;
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.byTooltip('开源许可'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 350));
    expect(find.bySemanticsLabel('加载许可声明'), findsOneWidget);
    expect(calls, ['snapshot', 'readBundledNotices']);

    pending.complete('Dependency notice\r\n\r\nAnother license paragraph');
    await tester.pumpAndSettle();
    expect(find.text('Dependency notice'), findsOneWidget);
    expect(find.text('Another license paragraph'), findsOneWidget);
    expect(find.text('Flutter 依赖许可'), findsOneWidget);

    await tester.pageBack();
    await tester.pumpAndSettle();
    expect(find.text('VPN 已连接'), findsOneWidget);
    expect(calls, ['snapshot', 'readBundledNotices']);
  });

  testWidgets('missing native notices explain the development package state', (
    tester,
  ) async {
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.byTooltip('开源许可'));
    await tester.pumpAndSettle();
    expect(find.text('当前安装包未附带原生依赖声明。'), findsOneWidget);
    expect(find.text('Flutter 依赖许可'), findsOneWidget);
  });

  testWidgets('native notices read errors are not shown as missing files', (
    tester,
  ) async {
    noticesResult = PlatformException(code: 'notices_unavailable');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.byTooltip('开源许可'));
    await tester.pumpAndSettle();
    expect(find.text('无法读取随包提供的第三方声明。'), findsOneWidget);
  });

  testWidgets('unknown service status prevents edits and duplicate starts', (
    tester,
  ) async {
    snapshotState = 'checking';
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pump();
    expect(find.text('正在检查连接'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isFalse);
    expect(
      tester.widget<ListTile>(find.widgetWithText(ListTile, 'Clash 配置')).onTap,
      isNull,
    );

    await reportState(tester, 'status_unavailable');
    expect(find.text('连接状态未知'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isFalse);
    snapshotState = 'connected';
    await tester.tap(find.text('重新检查'));
    await tester.pumpAndSettle();
    expect(find.text('VPN 已连接'), findsOneWidget);
    expect(enabled(tester, '断开 VPN'), isTrue);
    expect(calls, ['snapshot', 'snapshot']);
  });

  testWidgets('connection requires explicit consent and handles cancellation', (
    tester,
  ) async {
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('启动 VPN'));
    await tester.pumpAndSettle();
    expect(calls, ['snapshot']);

    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(calls, ['snapshot']);

    await tester.tap(find.text('启动 VPN'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('继续授权'));
    await tester.pumpAndSettle();
    expect(calls, ['snapshot', 'connect']);
    expect(find.text('授权已取消，未启动 VPN。'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isTrue);
  });

  testWidgets('rejected replacement leaves the saved profile available', (
    tester,
  ) async {
    importResult = PlatformException(code: 'profile_unsupported');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('Clash 配置'));
    await tester.pumpAndSettle();
    expect(find.textContaining('原配置未更改'), findsOneWidget);
    expect(find.text('已保存在本机 · 点此更换'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isTrue);
    expect(calls, ['snapshot', 'chooseProfile']);
  });

  testWidgets('Clash import previews before writing and never starts VPN', (
    tester,
  ) async {
    hasProfile = false;
    importResult = {'outlets': 2};
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('Clash 配置'));
    await tester.pumpAndSettle();
    expect(find.text('2 个代理出口'), findsOneWidget);
    expect(calls, ['snapshot', 'chooseProfile']);

    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(enabled(tester, '启动 VPN'), isFalse);
    expect(calls.last, 'discardClashImport');

    await tester.tap(find.text('Clash 配置'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('确认导入'));
    await tester.pumpAndSettle();
    expect(find.text('Clash 配置已保存，未启动 VPN。'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isTrue);
    expect(calls, [
      'snapshot',
      'chooseProfile',
      'discardClashImport',
      'chooseProfile',
      'confirmClashImport',
    ]);
  });

  testWidgets('invalid first import cannot enable a VPN connection', (
    tester,
  ) async {
    hasProfile = false;
    importResult = PlatformException(code: 'profile_unsupported');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('Clash 配置'));
    await tester.pumpAndSettle();
    expect(find.textContaining('未导入'), findsOneWidget);
    expect(enabled(tester, '启动 VPN'), isFalse);
    expect(calls, ['snapshot', 'chooseProfile']);
  });

  testWidgets('Clash review remains usable on a small phone with larger text', (
    tester,
  ) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = const Size(320, 540);
    tester.platformDispatcher.textScaleFactorTestValue = 1.5;
    addTearDown(tester.view.resetDevicePixelRatio);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    importResult = {'outlets': 2};
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('Clash 配置'));
    await tester.tap(find.text('Clash 配置'));
    await tester.pumpAndSettle();
    expect(find.text('导入摘要'), findsOneWidget);
    expect(find.text('确认导入'), findsOneWidget);
    expect(tester.takeException(), isNull);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(calls.last, 'discardClashImport');
  });

  testWidgets('quick rule saves an app and domain to an explicit outlet', (
    tester,
  ) async {
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('添加分流规则'));
    await tester.pumpAndSettle();
    expect(enabled(tester, '保存规则'), isFalse);

    await tester.tap(find.text('所有选定应用'));
    await tester.pumpAndSettle();
    expect(find.textContaining('Probe excluded'), findsNothing);
    await tester.tap(find.textContaining('Probe selected').last);
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), 'example.com');
    await tester.tap(find.text('选择出口'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Office').last);
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('保存规则'));
    await tester.tap(find.text('保存规则'));
    await tester.pumpAndSettle();

    expect(savedRules, [
      {
        'app': 'net.example.selected',
        'domain': 'example.com',
        'outlet': 'Office',
      },
    ]);
    expect(calls, [
      'snapshot',
      'applications',
      'quickRuleOutlets',
      'prependQuickRule',
    ]);
    expect(find.text('规则已保存，下次连接时生效。'), findsOneWidget);
  });

  testWidgets('rejected quick rule stays editable and back does not save it', (
    tester,
  ) async {
    ruleFailure = PlatformException(code: 'rule_invalid');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('添加分流规则'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), 'https://example.com');
    await tester.tap(find.text('选择出口'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('拒绝 · REJECT').last);
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('保存规则'));
    await tester.tap(find.text('保存规则'));
    await tester.pumpAndSettle();
    expect(find.textContaining('规则未保存'), findsOneWidget);
    expect(find.text('https://example.com'), findsOneWidget);
    await tester.pageBack();
    await tester.pumpAndSettle();
    expect(savedRules, hasLength(1));
    expect(find.text('规则已保存，下次连接时生效。'), findsNothing);
  });

  testWidgets('VPN activity disables the rule editor', (tester) async {
    snapshotState = 'connected';
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    expect(
      tester.widget<ListTile>(find.widgetWithText(ListTile, '添加分流规则')).onTap,
      isNull,
    );
    expect(calls, ['snapshot']);
  });

  testWidgets('competing VPN is reported and stopping cannot be repeated', (
    tester,
  ) async {
    connectionResult = PlatformException(code: 'another_vpn');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.tap(find.text('启动 VPN'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('继续授权'));
    await tester.pumpAndSettle();
    expect(find.text('检测到另一个系统 VPN，RoutingStudio 未启动。'), findsOneWidget);

    await reportState(tester, 'connected');
    await tester.tap(find.text('断开 VPN'));
    await tester.pumpAndSettle();
    await reportState(tester, 'stopping');
    expect(enabled(tester, '断开 VPN'), isFalse);
    expect(calls, ['snapshot', 'connect', 'disconnect']);
    await reportState(tester, 'permission_revoked');
    expect(find.text('Android 已撤销 VPN 授权，连接已停止。'), findsOneWidget);
  });
}
