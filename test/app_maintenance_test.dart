import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/app_maintenance.dart';

void main() {
  const ready = <String, dynamic>{
    'status': 'ready',
    'currentVersion': '3.6.0',
    'latestVersion': '3.7.0',
    'ready': true,
    'busy': false,
    'automatic': false,
  };

  testWidgets('Windows 更新和登录启动发出明确操作，缺少主程序时不登记', (tester) async {
    final calls = <String>[];
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: SingleChildScrollView(
            child: AppMaintenance(
              update: ready,
              startup: const {'enabled': false, 'available': false},
              enabled: true,
              command: (name, [arguments = const {}]) async => calls.add(name),
            ),
          ),
        ),
      ),
    );
    expect(
      tester
          .widget<SwitchListTile>(find.byKey(const ValueKey('startup-enabled')))
          .onChanged,
      isNull,
    );
    await tester.tap(find.byKey(const ValueKey('check-app-update')));
    await tester.tap(find.byKey(const ValueKey('apply-app-update')));
    expect(calls, ['checkUpdate', 'installUpdate']);
    expect(tester.takeException(), isNull);
  });

  for (final width in [320.0, 480.0, 1120.0]) {
    testWidgets('维护设置在 $width px 和两倍字号可滚动操作', (tester) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = Size(width, 760);
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      final calls = <String>[];
      await tester.pumpWidget(
        MaterialApp(
          home: MediaQuery(
            data: MediaQueryData(
              size: Size(width, 760),
              textScaler: const TextScaler.linear(2),
            ),
            child: Scaffold(
              body: SingleChildScrollView(
                padding: const EdgeInsets.all(16),
                child: AppMaintenance(
                  update: ready,
                  startup: const {'enabled': false},
                  enabled: true,
                  command: (name, [arguments = const {}]) async =>
                      calls.add(name),
                ),
              ),
            ),
          ),
        ),
      );
      await tester.pumpAndSettle();
      final startup = find.byKey(const ValueKey('startup-enabled'));
      await tester.ensureVisible(startup);
      await tester.pumpAndSettle();
      await tester.tap(startup);
      expect(calls, ['setStartup']);
      expect(tester.takeException(), isNull);
    });
  }
}
