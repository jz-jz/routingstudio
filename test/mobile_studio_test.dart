import 'dart:async';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/mobile_studio.dart';

void main() {
  const previewBoundary = ValueKey('android-preview');
  final previewDirectory =
      Platform.environment['ROUTINGSTUDIO_ANDROID_PREVIEWS'];
  setUpAll(() async {
    final fonts = Platform.environment['ROUTINGSTUDIO_ANDROID_FONTS'];
    if (fonts == null) return;
    for (final (family, name) in [
      ('sans-serif', 'Roboto.ttf'),
      ('Noto Sans CJK SC', 'NotoSansSC.ttf'),
    ]) {
      await (FontLoader(family)..addFont(
            File('$fonts/$name').readAsBytes().then(ByteData.sublistView),
          ))
          .load();
    }
    final flutter = Platform.environment['FLUTTER_ROOT'];
    if (flutter != null) {
      await (FontLoader('MaterialIcons')..addFont(
            File(
              '$flutter/bin/cache/artifacts/material_fonts/MaterialIcons-Regular.otf',
            ).readAsBytes().then(ByteData.sublistView),
          ))
          .load();
    }
  });

  Future<void> preview(WidgetTester tester, String name) async {
    if (previewDirectory == null) return;
    await tester.runAsync(() async {
      final boundary = tester.renderObject<RenderRepaintBoundary>(
        find.byKey(previewBoundary),
      );
      final image = await boundary.toImage();
      try {
        final bytes = (await image.toByteData(format: ui.ImageByteFormat.png))!;
        await Directory(previewDirectory).create(recursive: true);
        await File(
          '$previewDirectory/$name.png',
        ).writeAsBytes(bytes.buffer.asUint8List());
      } finally {
        image.dispose();
      }
    });
  }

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
  var uniVpnStatus = 'tunnel_required';
  final uniVpnCommands = <Map<Object?, Object?>>[];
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
    uniVpnStatus = 'tunnel_required';
    uniVpnCommands.clear();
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
        'chooseProfile' || 'previewSubscription' => switch (importResult) {
          final PlatformException error => throw error,
          _ => importResult,
        },
        'confirmClashImport' ||
        'setIpv6' ||
        'selectPolicy' => switch (ruleFailure) {
          final error? => throw error,
          _ => call.method == 'confirmClashImport' ? true : null,
        },
        'profileSummary' => {
          'ruleCount': 0,
          'defaultOutlet': 'DIRECT',
          'groups': [
            {
              'name': '出口',
              'selected': '旧出口',
              'members': ['旧出口', '新出口'],
            },
          ],
          'ipv6Mode': calls.contains('setIpv6') ? 'disabled' : 'enabled',
          'ipv6': !calls.contains('setIpv6'),
        },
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
        'connectionRecords' => [
          {
            'sequence': 1,
            'time': 1,
            'app': 'net.example.selected',
            'domain': 'api.example.test',
            'host': 'api.example.test',
            'port': 443,
            'outlet': 'REJECT',
            'outcome': 'rejected',
          },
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
        'uniStatus' => {'state': uniVpnStatus},
        'uniStart' => () {
          uniVpnCommands.add(call.arguments as Map<Object?, Object?>);
          return {'state': uniVpnStatus = 'armed'};
        }(),
        'uniDisconnect' => {'state': uniVpnStatus = 'disconnected'},
        'traffic' => {
          'local': ['192.0.2.4'],
          'uploaded': 12,
          'downloaded': 34,
        },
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

  Future<void> openUniVpn(WidgetTester tester) async {
    final row = find.byKey(const ValueKey('mobile-univpn-account'));
    final scroll = find.descendant(
      of: find.byKey(const ValueKey('mobile-home-list')),
      matching: find.byType(Scrollable),
    );
    await tester.scrollUntilVisible(row, 100, scrollable: scroll);
    await tester.pumpAndSettle();
    final tappable = row.hitTestable();
    expect(tappable, findsOneWidget);
    await tester.tap(tappable);
    await tester.pumpAndSettle();
    expect(find.widgetWithText(AppBar, 'UniVPN 账号'), findsOneWidget);
  }

  Future<void> showUniControl(WidgetTester tester, Finder target) async {
    final scroll = find
        .descendant(
          of: find.byKey(const ValueKey('mobile-univpn-list')),
          matching: find.byType(Scrollable),
        )
        .first;
    await tester.scrollUntilVisible(target, 100, scrollable: scroll);
    await tester.pumpAndSettle();
    expect(target, findsOneWidget);
    expect(tester.getRect(scroll).overlaps(tester.getRect(target)), isTrue);
  }

  Future<void> tapUniControl(WidgetTester tester, String text) async {
    final target = find.text(text);
    await showUniControl(tester, target);
    expect(target.hitTestable(), findsOneWidget);
    await tester.tap(target.hitTestable());
    await tester.pumpAndSettle();
  }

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
    await openUniVpn(tester);
    await tester.tap(find.text('选择 INI 文件'));
    await tester.pumpAndSettle();
    expect(find.text('vpn.example.com'), findsOneWidget);
    expect(find.text('端口：443'), findsOneWidget);
    expect(find.text('test-account'), findsOneWidget);
    expect(find.text('已预填用户名，请确认后保存。'), findsOneWidget);
    expect(savedUniVpn, isNull);

    await tapUniControl(tester, '保存到本机');
    expect(savedUniVpn, uniVpnImport);
    await showUniControl(tester, find.text('已保存在本机，未发起连接。'));
    expect(find.text('已保存在本机，未发起连接。'), findsOneWidget);

    await tester.tap(find.byType(BackButton));
    await tester.pumpAndSettle();
    expect(enabled(tester, '断开 VPN'), isTrue);
    await openUniVpn(tester);
    expect(find.text('test-account'), findsOneWidget);
    expect(enabled(tester, '保存到本机'), isFalse);
    expect(calls.where((method) => method.endsWith('UniVpnSite')), [
      'loadUniVpnSite',
      'chooseUniVpnSite',
      'saveUniVpnSite',
      'loadUniVpnSite',
    ]);
    expect(calls, isNot(contains('uniStart')));
  });

  testWidgets(
    'UniVPN accepts a per-session secret, waits for native state and disconnects',
    (tester) async {
      snapshotState = 'connected';
      uniVpnStatus = 'disconnected';
      savedUniVpn = {
        'host': 'vpn.example.com',
        'port': 443,
        'username': 'test-user',
      };
      await tester.pumpWidget(const MobileRoutingStudio());
      await tester.pumpAndSettle();
      await openUniVpn(tester);
      await tapUniControl(tester, '认证选项');
      final tunnelDns = find.widgetWithText(TextField, '隧道 DNS（可选）');
      await showUniControl(tester, tunnelDns);
      await tester.enterText(tunnelDns, '10.0.0.53');
      final secret = find.widgetWithText(TextField, '本次密码');
      await showUniControl(tester, secret);
      expect(tester.widget<TextField>(secret).obscureText, isTrue);
      await tester.enterText(secret, 'temporary-test-only');
      await tapUniControl(tester, '按需连接');
      expect(calls, contains('uniStart'));
      await showUniControl(tester, find.text('按需待命'));
      expect(find.text('temporary-test-only'), findsNothing);
      expect(uniVpnCommands.single, {
        'secret': 'temporary-test-only',
        'onDemand': true,
        'tunnelDns': '10.0.0.53',
      });
      await tapUniControl(tester, '关闭 UniVPN');
      expect(calls, contains('uniDisconnect'));
      await showUniControl(tester, secret);
      expect(tester.widget<TextField>(secret).controller!.text, isEmpty);
    },
  );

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
      await openUniVpn(tester);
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
      final username = find.widgetWithText(TextField, '用户名（可选）');
      await showUniControl(tester, username);
      await tester.enterText(username, 'new-account');
      await tapUniControl(tester, '保存到本机');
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

    await tester.tap(find.byType(BackButton));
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
    expect(find.text('Clash 配置已保存。'), findsOneWidget);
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
    await tester.ensureVisible(find.text('添加分流规则'));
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
    expect(find.text('规则已保存。'), findsOneWidget);
  });

  Future<void> submitQuickRule(WidgetTester tester, String domain) async {
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('添加分流规则'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('添加分流规则'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), domain);
    await tester.tap(find.text('选择出口'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('拒绝 · REJECT').last);
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('保存规则'));
    await tester.tap(find.text('保存规则'));
    await tester.pumpAndSettle();
  }

  testWidgets('saved quick rule with unconfirmed reload is not resubmitted', (
    tester,
  ) async {
    snapshotState = 'connected';
    ruleFailure = PlatformException(code: 'reload_unavailable');
    await submitQuickRule(tester, 'example.com');
    expect(savedRules, hasLength(1));
    expect(find.text('保存规则'), findsNothing);
    expect(find.textContaining('暂时无法确认是否已应用'), findsOneWidget);
    expect(find.textContaining('规则未保存'), findsNothing);
    expect(find.text('已应用到新连接。'), findsNothing);
  });

  Future<void> openProfile(WidgetTester tester) async {
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('规则与策略组'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('规则与策略组'));
    await tester.pumpAndSettle();
  }

  testWidgets(
    'failed policy write restores the saved selection without retry',
    (tester) async {
      ruleFailure = PlatformException(code: 'rule_storage_failed');
      await openProfile(tester);
      for (var attempt = 0; attempt < 2; attempt++) {
        await tester.tap(find.text('旧出口'));
        await tester.pumpAndSettle();
        await tester.tap(find.text('新出口').last);
        await tester.pumpAndSettle();
        final selection = tester.state<FormFieldState<String>>(
          find.byType(DropdownButtonFormField<String>).last,
        );
        expect(selection.value, '旧出口');
      }
      expect(calls, [
        'snapshot',
        'profileSummary',
        'selectPolicy',
        'selectPolicy',
      ]);
      expect(find.text('旧出口').hitTestable(), findsOneWidget);
      expect(find.text('新出口').hitTestable(), findsNothing);
      expect(find.textContaining('暂时无法确认是否已应用'), findsNothing);
      expect(find.text('无法读取或更新分流配置。'), findsOneWidget);
    },
  );

  testWidgets('saved IPv6 setting is reread after unconfirmed reload', (
    tester,
  ) async {
    snapshotState = 'connected';
    ruleFailure = PlatformException(code: 'reload_unavailable');
    await openProfile(tester);
    await tester.tap(find.text('启用'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('禁用').last);
    await tester.pumpAndSettle();
    expect(calls, ['snapshot', 'profileSummary', 'setIpv6', 'profileSummary']);
    expect(find.textContaining('IPv6 已禁用'), findsOneWidget);
    expect(find.textContaining('暂时无法确认是否已应用'), findsOneWidget);
  });

  testWidgets('saved subscription stays refreshable after unconfirmed reload', (
    tester,
  ) async {
    snapshotState = 'connected';
    importResult = {'outlets': 2};
    ruleFailure = PlatformException(code: 'reload_unavailable');
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('Clash 订阅'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Clash 订阅'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('输入 HTTPS 订阅链接'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), 'https://example.test/list');
    await tester.pump();
    await tester.tap(find.text('查看导入摘要'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('确认导入'));
    await tester.pumpAndSettle();
    expect(calls, ['snapshot', 'previewSubscription', 'confirmClashImport']);
    expect(find.text('已保存 · 可刷新'), findsOneWidget);
    expect(find.textContaining('暂时无法确认是否已应用'), findsOneWidget);
    expect(find.text('配置已应用到新连接。'), findsNothing);
  });

  testWidgets('rejected quick rule stays editable and back does not save it', (
    tester,
  ) async {
    ruleFailure = PlatformException(code: 'rule_invalid');
    await submitQuickRule(tester, 'https://example.com');
    expect(find.textContaining('规则未保存'), findsOneWidget);
    expect(find.text('https://example.com'), findsOneWidget);
    await tester.tap(find.byType(BackButton));
    await tester.pumpAndSettle();
    expect(savedRules, hasLength(1));
    expect(find.text('规则已保存。'), findsNothing);
  });

  testWidgets('VPN startup disables the rule editor', (tester) async {
    snapshotState = 'starting';
    await tester.pumpWidget(const MobileRoutingStudio());
    await tester.pumpAndSettle();
    expect(
      tester.widget<ListTile>(find.widgetWithText(ListTile, '添加分流规则')).onTap,
      isNull,
    );
    expect(calls, ['snapshot']);
  });

  testWidgets(
    'detected connection pre-fills a domain rule while VPN stays connected',
    (tester) async {
      snapshotState = 'connected';
      await tester.pumpWidget(const MobileRoutingStudio());
      await tester.pumpAndSettle();
      await tester.ensureVisible(find.text('最近连接'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('最近连接'));
      await tester.pumpAndSettle();
      expect(find.text('api.example.test · 443'), findsOneWidget);
      await tester.tap(find.byTooltip('快捷分流'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('域名：api.example.test'));
      await tester.pumpAndSettle();
      expect(
        tester.widget<TextField>(find.byType(TextField)).controller!.text,
        'api.example.test',
      );
      await tester.tap(find.text('选择出口'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('直连 · DIRECT').last);
      await tester.pumpAndSettle();
      await tester.ensureVisible(find.text('保存规则'));
      await tester.tap(find.text('保存规则'));
      await tester.pumpAndSettle();
      expect(savedRules, [
        {'app': '', 'domain': 'api.example.test', 'outlet': 'DIRECT'},
      ]);
      expect(calls, isNot(contains('disconnect')));
      expect(calls, isNot(contains('connect')));
      expect(find.text('最近连接'), findsOneWidget);
    },
  );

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

  for (final (width, height, scale) in [
    (320.0, 640.0, 1.0),
    (320.0, 640.0, 1.6),
    (320.0, 640.0, 2.0),
    (393.0, 851.0, 1.0),
    (480.0, 900.0, 2.0),
    (640.0, 360.0, 1.6),
  ]) {
    testWidgets('安卓 $width px / $scale 倍字号的首页账号与规则排版', (tester) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = Size(width, height);
      tester.platformDispatcher.textScaleFactorTestValue = scale;
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
      savedUniVpn = {
        'host': 'remote-access.department.enterprise.example.com',
        'port': 8443,
        'username': 'office.user@example.com',
      };
      await tester.pumpWidget(
        const RepaintBoundary(
          key: previewBoundary,
          child: MobileRoutingStudio(),
        ),
      );
      await tester.pumpAndSettle();
      final homeContext = tester.element(find.text('配置与分流'));
      expect(Localizations.localeOf(homeContext), const Locale('zh', 'CN'));
      expect(Theme.of(homeContext).textTheme.bodyMedium!.letterSpacing, 0);
      expect(tester.takeException(), isNull);
      if (width == 393 || scale == 1.6 || (width == 320 && scale == 2)) {
        await preview(tester, '${width.toInt()}-$scale-home');
      }

      await openUniVpn(tester);
      expect(
        find.text('remote-access.department.enterprise.example.com'),
        findsOneWidget,
      );
      expect(find.text('端口：8443'), findsOneWidget);
      expect(tester.takeException(), isNull);
      if (width == 393 || scale == 1.6 || (width == 320 && scale == 2)) {
        await preview(tester, '${width.toInt()}-$scale-account');
      }

      await tester.tap(find.byType(BackButton));
      await tester.pumpAndSettle();
      await tester.ensureVisible(find.text('添加分流规则'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('添加分流规则'));
      await tester.pumpAndSettle();
      await tester.enterText(
        find.byType(TextField),
        'office.department.example.com',
      );
      tester.view.viewInsets = const FakeViewPadding(bottom: 220);
      addTearDown(tester.view.resetViewInsets);
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('包含子域名；按应用分流时可留空。'),
        100,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.pumpAndSettle();
      expect(
        tester
            .renderObject<RenderParagraph>(find.text('包含子域名；按应用分流时可留空。'))
            .didExceedMaxLines,
        isFalse,
        reason: '大字号下完整显示域名填写说明',
      );
      await tester.scrollUntilVisible(
        find.text('保存规则'),
        160,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
      if (width == 393 || scale == 1.6 || (width == 320 && scale == 2)) {
        await preview(tester, '${width.toInt()}-$scale-rule-keyboard');
      }
    });
  }
}
