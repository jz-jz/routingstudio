import 'dart:ui' show PointerDeviceKind;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/routing_design.dart';
import 'package:routing_studio/studio.dart';
import 'package:routing_studio/window_chrome.dart';

void main() {
  const channel = MethodChannel('routingstudio/window_chrome');
  final messenger =
      TestWidgetsFlutterBinding.ensureInitialized().defaultBinaryMessenger;
  final windows = TargetPlatformVariant({TargetPlatform.windows});
  final calls = <String>[];
  final trayStates = <bool?>[];
  var stateReads = 0;

  setUp(() {
    calls.clear();
    trayStates.clear();
    stateReads = 0;
    messenger.setMockMethodCallHandler(channel, (call) async {
      if (call.method == 'isMaximized') {
        stateReads++;
      } else if (call.method == 'setTrayState') {
        trayStates.add((call.arguments as Map)['running'] as bool?);
      } else {
        calls.add(call.method);
      }
      return call.method == 'isMaximized' ? false : null;
    });
  });
  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  Future<void> showStudio(
    WidgetTester tester,
    Size size, {
    int page = 0,
    ValueChanged<int>? onNavigate,
    bool? running,
    String? notice,
  }) async {
    tester.view
      ..devicePixelRatio = 1
      ..physicalSize = size;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(
      MaterialApp(
        theme: studioTheme(),
        home: Studio(
          page: page,
          onNavigate: onNavigate ?? (_) {},
          snapshot: running == null ? const {} : {'running': running},
          working: false,
          platformNotice: notice,
          command: (name, [arguments = const {}]) async => null,
        ),
      ),
    );
    await tester.pumpAndSettle();
  }

  Future<void> notifyMaximized(WidgetTester tester, bool maximized) async {
    await messenger.handlePlatformMessage(
      channel.name,
      channel.codec.encodeMethodCall(MethodCall('maximizedChanged', maximized)),
      null,
    );
    await tester.pump();
  }

  testWidgets(
    'Windows caption keeps minimize, maximize and tray close at 320px',
    (tester) async {
      await showStudio(tester, const Size(320, 568));
      final brand = tester.getRect(find.text('RoutingStudio'));
      final buttons = tester.getRect(find.byType(WindowCaptionButtons));
      expect(brand.right, lessThanOrEqualTo(buttons.left));
      expect(buttons.right, lessThanOrEqualTo(320));
      expect(find.byType(NavigationBar), findsOneWidget);
      expect(find.byTooltip('窗口菜单'), findsNothing);
      expect(find.byTooltip('最小化窗口'), findsOneWidget);
      expect(find.byTooltip('最大化窗口'), findsOneWidget);
      expect(find.byTooltip('还原窗口'), findsNothing);

      await tester.tap(find.byTooltip('最小化窗口'));
      await tester.tap(find.byTooltip('最大化窗口'));
      await notifyMaximized(tester, true);
      expect(find.byTooltip('最大化窗口'), findsNothing);
      await tester.tap(find.byTooltip('还原窗口'));
      await notifyMaximized(tester, false);
      expect(find.byTooltip('最大化窗口'), findsOneWidget);
      await tester.tap(find.byTooltip('收进托盘（不会退出）'));
      await tester.pump();

      expect(stateReads, 1);
      expect(calls, ['minimize', 'toggleMaximize', 'toggleMaximize', 'close']);
      expect(tester.takeException(), isNull);
    },
    variant: windows,
  );

  testWidgets('tray state follows the engine and settings can really exit', (
    tester,
  ) async {
    await showStudio(tester, const Size(900, 640), running: false);
    await showStudio(tester, const Size(900, 640), running: true);
    await showStudio(tester, const Size(900, 640), page: 3, running: true);
    expect(trayStates, [false, true]);
    expect(stateReads, 1);
    expect(find.byTooltip('窗口菜单'), findsNothing);
    expect(find.text('本机工作区'), findsNothing);
    await tester.tap(find.text('退出程序'));
    await tester.pumpAndSettle();
    expect(calls.last, 'exit');
    expect(calls.where((method) => method == 'close'), isEmpty);
    expect(tester.takeException(), isNull);
  }, variant: windows);

  testWidgets('工作区断开时托盘清除旧状态，重新连接后重新同步', (tester) async {
    const size = Size(900, 640);
    await showStudio(tester, size, running: true);
    await showStudio(tester, size, running: true, notice: '工作区已断开。');
    expect(trayStates, [true, null]);
    await showStudio(tester, size, running: true);
    expect(trayStates, [true, null, true]);
    expect(tester.takeException(), isNull);
  }, variant: windows);

  testWidgets('窄窗口两倍字号仍可访问退出按钮', (tester) async {
    tester.platformDispatcher.textScaleFactorTestValue = 2;
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    await showStudio(tester, const Size(320, 640), page: 3);
    final exitButton = find.byKey(const ValueKey('exit-program'));
    await tester.ensureVisible(exitButton);
    final itemBounds = tester.getRect(exitButton);
    expect(itemBounds.left, greaterThanOrEqualTo(0));
    expect(itemBounds.right, lessThanOrEqualTo(320));
    expect(itemBounds.height, greaterThanOrEqualTo(40));
    await tester.tap(exitButton);
    await tester.pumpAndSettle();
    expect(stateReads, 1);
    expect(calls, ['exit']);
    expect(tester.takeException(), isNull);
  }, variant: windows);

  test('桌面主题的辅助文字、输入边框和键盘焦点满足基础对比度', () {
    final theme = routingTheme(desktop: true);
    final colors = theme.colorScheme;
    final field = theme.inputDecorationTheme.enabledBorder!;
    final menuStyle = theme.menuButtonTheme.style!;
    final menuFocus = menuStyle.side!.resolve({WidgetState.focused})!;
    final iconFocus = theme.iconButtonTheme.style!.side!.resolve({
      WidgetState.focused,
    })!;

    double contrast(Color ink, Color background) {
      final first = ink.computeLuminance();
      final second = background.computeLuminance();
      return first >= second
          ? (first + .05) / (second + .05)
          : (second + .05) / (first + .05);
    }

    expect(
      contrast(colors.onSurfaceVariant, theme.scaffoldBackgroundColor),
      greaterThanOrEqualTo(4.5),
    );
    expect(contrast(colors.error, colors.surface), greaterThanOrEqualTo(4.5));
    expect(
      contrast(field.borderSide.color, colors.surface),
      greaterThanOrEqualTo(3),
    );
    for (final focus in [menuFocus, iconFocus]) {
      expect(focus.width, 2);
      expect(contrast(focus.color, colors.surface), greaterThanOrEqualTo(3));
    }
    expect(menuStyle.side!.resolve({}), isNull);
  });

  testWidgets('Windows drag regions leave navigation interactive', (
    tester,
  ) async {
    final navigations = <int>[];
    await showStudio(tester, const Size(900, 640), onNavigate: navigations.add);
    final nav = find.byKey(const ValueKey('nav-1'));
    await tester.drag(nav, const Offset(35, 0), kind: PointerDeviceKind.mouse);
    await tester.tap(nav, kind: PointerDeviceKind.mouse);
    expect(navigations, [1]);
    expect(calls, isEmpty);

    final blank = find.byType(WindowDragRegion).last;
    await tester.drag(
      blank,
      const Offset(35, 0),
      kind: PointerDeviceKind.mouse,
    );
    final brand = find.text('RoutingStudio');
    await tester.tap(brand, kind: PointerDeviceKind.mouse);
    await tester.pump(const Duration(milliseconds: 60));
    await tester.tap(brand, kind: PointerDeviceKind.mouse);
    await tester.pumpAndSettle();

    expect(calls, ['startDrag', 'toggleMaximize']);
    expect(stateReads, 1);
    expect(tester.takeException(), isNull);
  }, variant: windows);
}
