import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/app_maintenance.dart';
import 'package:routing_studio/routing_design.dart';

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
          .widget<RoutingSwitchTile>(
            find.byKey(const ValueKey('startup-enabled')),
          )
          .onChanged,
      isNull,
    );
    await tester.tap(find.byKey(const ValueKey('check-app-update')));
    await tester.tap(find.byKey(const ValueKey('apply-app-update')));
    expect(calls, ['checkUpdate', 'installUpdate']);
    expect(tester.takeException(), isNull);
  });

  testWidgets('更新恢复受阻时提供重新核验入口', (tester) async {
    final calls = <String>[];
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: SingleChildScrollView(
            child: AppMaintenance(
              update: const {
                'status': 'error',
                'currentVersion': '3.8.1',
                'ready': false,
                'busy': false,
                'automatic': false,
                'error': '更新助手仍在运行，已暂停再次更新。',
              },
              enabled: false,
              canRecheckRecovery: true,
              command: (name, [arguments = const {}]) async => calls.add(name),
            ),
          ),
        ),
      ),
    );
    expect(find.text('重新核验恢复'), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('check-app-update')));
    expect(calls, ['recheckUpdateRecovery']);
    expect(tester.takeException(), isNull);
  });

  testWidgets('热更新交接期间可以取消，其他维护操作保持禁用', (tester) async {
    final calls = <String>[];
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: AppMaintenance(
            update: {...ready, 'status': 'applying', 'busy': true},
            enabled: false,
            command: (name, [arguments = const {}]) async => calls.add(name),
          ),
        ),
      ),
    );
    await tester.tap(find.byKey(const ValueKey('cancel-app-update')));
    expect(calls, ['cancelUpdate']);
    expect(
      tester
          .widget<FilledButton>(find.byKey(const ValueKey('apply-app-update')))
          .onPressed,
      isNull,
    );
  });

  testWidgets('候选包校验失败后可重新下载同一版本', (tester) async {
    final calls = <String>[];
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: AppMaintenance(
            update: {
              ...ready,
              'status': 'error',
              'ready': false,
              'error': '更新校验失败。请重新下载更新。',
            },
            enabled: true,
            command: (name, [arguments = const {}]) async => calls.add(name),
          ),
        ),
      ),
    );
    expect(find.byKey(const ValueKey('apply-app-update')), findsNothing);
    await tester.tap(find.byKey(const ValueKey('download-app-update')));
    expect(calls, ['downloadUpdate']);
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
