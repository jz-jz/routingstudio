import 'dart:ui' show PointerDeviceKind;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/studio.dart';
import 'package:routing_studio/window_chrome.dart';

void main() {
  const channel = MethodChannel('routingstudio/window_chrome');
  final messenger =
      TestWidgetsFlutterBinding.ensureInitialized().defaultBinaryMessenger;
  final windows = TargetPlatformVariant({TargetPlatform.windows});
  final calls = <String>[];
  final trayStates = <bool>[];

  setUp(() {
    calls.clear();
    trayStates.clear();
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call.method);
      if (call.method == 'setTrayState') {
        trayStates.add((call.arguments as Map)['running'] as bool);
      }
      return call.method == 'isMaximized' ? false : null;
    });
  });
  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  Future<void> showStudio(
    WidgetTester tester,
    Size size, {
    ValueChanged<int>? onNavigate,
    bool? running,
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
          page: 0,
          onNavigate: onNavigate ?? (_) {},
          snapshot: running == null ? const {} : {'running': running},
          working: false,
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

  testWidgets('Windows caption remains usable at 320px', (tester) async {
    await showStudio(tester, const Size(320, 568));
    final brand = tester.getRect(find.text('RoutingStudio'));
    final buttons = tester.getRect(find.byType(WindowCaptionButtons));
    expect(brand.right, lessThanOrEqualTo(buttons.left));
    expect(buttons.right, lessThanOrEqualTo(320));
    expect(find.byType(NavigationBar), findsOneWidget);

    await tester.tap(find.byTooltip('最小化到托盘'));
    await tester.tap(find.byTooltip('最大化窗口'));
    await notifyMaximized(tester, true);
    expect(find.byTooltip('最大化窗口'), findsNothing);
    await tester.tap(find.byTooltip('还原窗口'));
    await notifyMaximized(tester, false);
    expect(find.byTooltip('最大化窗口'), findsOneWidget);
    await tester.tap(find.byTooltip('关闭到托盘'));
    await tester.pump();

    expect(calls, [
      'isMaximized',
      'minimize',
      'toggleMaximize',
      'toggleMaximize',
      'close',
    ]);
    expect(tester.takeException(), isNull);
  }, variant: windows);

  testWidgets('tray state tracks the engine and the menu can really exit', (
    tester,
  ) async {
    await showStudio(tester, const Size(900, 640), running: false);
    await showStudio(tester, const Size(900, 640), running: true);
    await showStudio(tester, const Size(900, 640), running: true);
    expect(trayStates, [false, true]);
    await tester.tap(find.byTooltip('窗口菜单'));
    await tester.pumpAndSettle();
    expect(find.text('最小化到托盘'), findsOneWidget);
    await tester.tap(find.text('退出程序'));
    await tester.pumpAndSettle();
    expect(calls.last, 'exit');
    expect(calls.where((method) => method == 'close'), isEmpty);
    expect(tester.takeException(), isNull);
  }, variant: windows);

  testWidgets('tray menu is keyboard accessible at compact width', (
    tester,
  ) async {
    tester.platformDispatcher.textScaleFactorTestValue = 1.6;
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    await showStudio(tester, const Size(320, 640));
    await tester.sendKeyEvent(LogicalKeyboardKey.tab);
    await tester.sendKeyEvent(LogicalKeyboardKey.enter);
    await tester.pumpAndSettle();
    expect(find.text('退出程序'), findsOneWidget);
    expect(find.text('最大化窗口'), findsOneWidget);
    await tester.sendKeyEvent(LogicalKeyboardKey.escape);
    await tester.pumpAndSettle();
    expect(find.text('退出程序'), findsNothing);
    expect(calls, ['isMaximized']);
    // 关闭菜单后焦点返回触发按钮，可再次用键盘打开。
    await tester.sendKeyEvent(LogicalKeyboardKey.enter);
    await tester.pumpAndSettle();
    expect(find.text('退出程序'), findsOneWidget);
    await tester.sendKeyEvent(LogicalKeyboardKey.arrowDown);
    await tester.sendKeyEvent(LogicalKeyboardKey.arrowDown);
    await tester.sendKeyEvent(LogicalKeyboardKey.enter);
    await tester.pumpAndSettle();
    expect(calls.last, 'exit');
    expect(tester.takeException(), isNull);
  }, variant: windows);

  testWidgets(
    'window menu follows native restore state and can hide to tray',
    (tester) async {
      await showStudio(tester, const Size(900, 640));
      await tester.tap(find.byTooltip('窗口菜单'));
      await tester.pumpAndSettle();
      await notifyMaximized(tester, true);
      expect(find.widgetWithText(MenuItemButton, '还原窗口'), findsOneWidget);
      await tester.tap(find.widgetWithText(MenuItemButton, '还原窗口'));
      await tester.pumpAndSettle();
      await tester.tap(find.byTooltip('窗口菜单'));
      await tester.pumpAndSettle();
      await tester.tap(find.widgetWithText(MenuItemButton, '最小化到托盘'));
      await tester.pumpAndSettle();

      expect(calls, ['isMaximized', 'toggleMaximize', 'minimize']);
      expect(find.text('退出程序'), findsNothing);
      expect(tester.takeException(), isNull);
    },
    variant: windows,
  );

  testWidgets('Windows drag regions leave navigation interactive', (
    tester,
  ) async {
    final navigations = <int>[];
    await showStudio(tester, const Size(900, 640), onNavigate: navigations.add);
    final nav = find.byKey(const ValueKey('nav-1'));
    await tester.drag(nav, const Offset(35, 0), kind: PointerDeviceKind.mouse);
    await tester.tap(nav, kind: PointerDeviceKind.mouse);
    expect(navigations, [1]);
    expect(calls, ['isMaximized']);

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

    expect(calls, ['isMaximized', 'startDrag', 'toggleMaximize']);
    expect(tester.takeException(), isNull);
  }, variant: windows);
}
