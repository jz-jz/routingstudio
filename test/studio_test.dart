import 'dart:convert';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/studio.dart';

final snapshots = Platform.environment['ROUTINGSTUDIO_TEST_SNAPSHOTS'];
final previews = Platform.environment['ROUTINGSTUDIO_PREVIEWS'];
const boundary = ValueKey('studio-preview');

Json sample(String name) {
  final directory = snapshots;
  if (directory == null) {
    throw StateError(
      'Set ROUTINGSTUDIO_TEST_SNAPSHOTS to the bridge smoke output directory.',
    );
  }
  return jsonDecode(File('$directory/preview-$name.json').readAsStringSync())
      as Json;
}

Future<void> preview(WidgetTester tester, String path) async {
  if (previews == null) return;
  await tester.runAsync(() async {
    final target = tester.renderObject<RenderRepaintBoundary>(
      find.byKey(boundary),
    );
    final image = await target.toImage();
    try {
      final bytes = await image.toByteData(format: ui.ImageByteFormat.png);
      await File(
        '$previews/$path.png',
      ).writeAsBytes(bytes!.buffer.asUint8List());
    } finally {
      image.dispose();
    }
  });
}

void main() {
  setUpAll(() async {
    final windows = Platform.environment['WINDIR'];
    if (windows == null || previews == null) return;
    for (final (family, path) in [
      ('Segoe UI', 'segoeui.ttf'),
      ('Microsoft YaHei UI', 'msyh.ttc'),
    ]) {
      final font = FontLoader(family)
        ..addFont(
          File('$windows/Fonts/$path').readAsBytes().then(ByteData.sublistView),
        );
      await font.load();
    }
    final flutter = Platform.environment['FLUTTER_ROOT'];
    if (flutter != null) {
      final icons = FontLoader('MaterialIcons')
        ..addFont(
          File(
            '$flutter/bin/cache/artifacts/material_fonts/MaterialIcons-Regular.otf',
          ).readAsBytes().then(ByteData.sublistView),
        );
      await icons.load();
    }
    await Directory(previews!).create(recursive: true);
  });

  Future<void> show(
    WidgetTester tester,
    Json state, {
    int page = 0,
    Size size = const Size(1120, 760),
    StudioCommand? command,
  }) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = size;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(
      RepaintBoundary(
        key: boundary,
        child: MaterialApp(
          debugShowCheckedModeBanner: false,
          theme: studioTheme(),
          home: StatefulBuilder(
            builder: (context, setState) => Studio(
              page: page,
              onNavigate: (next) => setState(() => page = next),
              snapshot: state,
              working: false,
              command: command ?? (name, [parameters = const {}]) async => null,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('desktop rules, inspector, dialog validation and configuration', (
    tester,
  ) async {
    await show(tester, sample('ready'));
    expect(find.text('规则详情'), findsOneWidget);
    expect(find.text('优先级 1'), findsOneWidget);
    await preview(tester, '01-desktop-rules');
    await tester.tap(find.byKey(const ValueKey('rule-1')));
    await tester.pumpAndSettle();
    expect(find.text('优先级 2'), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('new-rule')));
    await tester.pumpAndSettle();
    await tester.tap(find.text('应用规则'));
    await tester.pumpAndSettle();
    expect(find.text('请选择出口。'), findsOneWidget);
    await preview(tester, '02-rule-editor');
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('nav-3')));
    await tester.pumpAndSettle();
    expect(find.text('工作区配置'), findsOneWidget);
    await preview(tester, '03-configuration');
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'running state dispatches stop and filters live failure records',
    (tester) async {
      final actions = <String>[];
      await show(
        tester,
        sample('running'),
        page: 2,
        command: (command, [args = const {}]) async {
          actions.add(command);
          return null;
        },
      );
      expect(find.text('example.com:443'), findsOneWidget);
      expect(find.text('出口认证失败'), findsWidgets);
      await tester.tap(find.text('仅失败'));
      await tester.pumpAndSettle();
      expect(find.text('example.com:443'), findsNothing);
      await preview(tester, '04-failure-filter');
      await tester.tap(find.text('代理地址').last);
      await tester.pumpAndSettle();
      expect(find.text('复制地址'), findsWidgets);
      await preview(tester, '07-running-addresses');
      await tester.tap(find.byKey(const ValueKey('runtime')));
      expect(actions, ['stop']);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets(
    'phone-width navigation and desktop empty state do not overflow',
    (tester) async {
      await show(tester, sample('empty'));
      expect(find.text('还没有配置'), findsOneWidget);
      await preview(tester, '08-empty-workspace');
      await tester.tap(find.text('打开配置'));
      await tester.pumpAndSettle();
      expect(find.text('工作区配置'), findsOneWidget);
      await show(tester, sample('ready'), size: const Size(390, 844));
      expect(find.byType(NavigationBar), findsOneWidget);
      expect(find.byKey(const ValueKey('nav-3')), findsNothing);
      await preview(tester, '05-phone-width');
      await tester.tap(find.byKey(const ValueKey('rule-1')));
      await tester.pumpAndSettle();
      expect(find.text('优先级 2'), findsOneWidget);
      await preview(tester, '06-phone-rule-details');
      await tester.tap(find.byTooltip('关闭详情'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('代理地址'));
      await tester.pumpAndSettle();
      expect(find.text('默认入口'), findsOneWidget);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets('compact editor survives keyboard and long rule text', (
    tester,
  ) async {
    final state = sample('ready');
    final rules = (state['rules'] as List).cast<Json>();
    const longPolicy = '研发网络 / CorporateEngineeringNetworkWithLongName';
    state['policies'] = [...(state['policies'] as List), longPolicy];
    rules[2] = {...rules[2], 'policy': longPolicy};
    final submitted = <Json>[];
    await show(
      tester,
      state,
      size: const Size(320, 568),
      command: (name, [args = const {}]) async {
        submitted.add(args);
        return null;
      },
    );
    await tester.tap(find.byKey(const ValueKey('rule-2')));
    await tester.pumpAndSettle();
    expect(find.text(longPolicy), findsWidgets);
    await tester.tap(find.text('编辑规则'));
    await tester.pumpAndSettle();
    tester.view.viewInsets = const FakeViewPadding(bottom: 236);
    addTearDown(tester.view.resetViewInsets);
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
    tester.view.resetViewInsets();
    await tester.pumpAndSettle();
    await tester.tap(find.text('应用规则'));
    await tester.pumpAndSettle();
    expect(submitted.single['rule']['policy'], longPolicy);
    final nav = find.byType(NavigationBar);
    for (final label in ['代理地址', '连接', '配置', '规则']) {
      await tester.tap(find.descendant(of: nav, matching: find.text(label)));
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
    }
  });

  testWidgets('selected rule survives compact-to-wide resizing', (
    tester,
  ) async {
    await show(tester, sample('ready'));
    await tester.tap(find.byKey(const ValueKey('rule-2')));
    await tester.pumpAndSettle();
    for (final width in [731.0, 730.0, 729.0, 1120.0]) {
      tester.view.physicalSize = Size(width, 760);
      await tester.pumpAndSettle();
      expect(
        find.byType(NavigationBar),
        width < 730 ? findsOneWidget : findsNothing,
      );
      expect(find.text('优先级 3'), width < 730 ? findsNothing : findsOneWidget);
      expect(tester.takeException(), isNull);
    }
  });

  testWidgets(
    'detects Clash without importing; import and refresh are explicit',
    (tester) async {
      final actions = <String>[];
      await show(
        tester,
        sample('empty'),
        page: 3,
        size: const Size(320, 568),
        command: (name, [args = const {}]) async {
          actions.add(name);
          return null;
        },
      );
      final import = find.byKey(const ValueKey('import-clash'));
      final detect = find.byKey(const ValueKey('detect-clash'));
      expect(actions, isEmpty);
      expect(find.text('手动选文件'), findsOneWidget);
      await tester.ensureVisible(import);
      await tester.tap(import);
      await tester.pumpAndSettle();
      await tester.ensureVisible(detect);
      await tester.tap(detect);
      await tester.pumpAndSettle();
      expect(actions, ['importClash', 'detectClash']);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets(
    'missing Clash configuration still offers manual file selection',
    (tester) async {
      final state = sample('empty')..remove('detectedClash');
      await show(tester, state, page: 3);
      expect(find.byKey(const ValueKey('import-clash')), findsNothing);
      expect(find.text('手动选文件'), findsOneWidget);
    },
  );

  testWidgets(
    'UniVPN discovery shows an explicit import and auto-import opt-in',
    (tester) async {
      final state = sample('empty')
        ..['uniVpn'] = {
          'found': true,
          'available': 1,
          'incomplete': false,
          'saveFailed': false,
          'autoImport': false,
          'gateways': <Json>[],
        };
      final actions = <Json>[];
      await show(
        tester,
        state,
        page: 3,
        size: const Size(320, 568),
        command: (name, [args = const {}]) async {
          actions.add({'command': name, ...args});
          return null;
        },
      );
      expect(actions, isEmpty);
      expect(find.text('检测到 1 个可导入的网关'), findsOneWidget);
      final import = find.byKey(const ValueKey('import-univpn'));
      await tester.ensureVisible(import);
      await tester.tap(import);
      await tester.pumpAndSettle();
      await tester.pump(const Duration(seconds: 5));
      await tester.pumpAndSettle();
      final auto = find.byKey(const ValueKey('auto-import-univpn'));
      await tester.ensureVisible(auto);
      await tester.tap(auto);
      await tester.pumpAndSettle();
      expect(actions, [
        {'command': 'importUniVpn'},
        {'command': 'setUniVpnAutoImport', 'enabled': true},
      ]);
      expect(tester.takeException(), isNull);
    },
  );
}
