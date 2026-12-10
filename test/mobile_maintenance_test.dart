import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/mobile_maintenance.dart';
import 'package:routing_studio/routing_design.dart';

void main() {
  const channel = MethodChannel('routingstudio/app_maintenance');

  testWidgets('维护页允许检查与取消，VPN 未停止时禁用安装', (tester) async {
    final commands = <String>[];
    var update = <String, Object?>{
      'status': 'ready',
      'currentVersion': '3.6.0',
      'latestVersion': '3.7.0',
      'busy': false,
      'ready': true,
      'automatic': false,
      'installAllowed': false,
      'bytes': 10,
      'total': 10,
    };
    tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(channel, (
      call,
    ) async {
      commands.add(call.method);
      if (call.method == 'checkUpdate') {
        update = {
          ...update,
          'status': 'checking',
          'busy': true,
          'ready': false,
        };
      } else if (call.method == 'cancelUpdate') {
        update = {...update, 'status': 'idle', 'busy': false};
      }
      return {
        'update': update,
        'startup': {'enabled': false, 'error': null},
      };
    });
    addTearDown(
      () => tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(
        channel,
        null,
      ),
    );
    await tester.pumpWidget(const MaterialApp(home: MobileMaintenancePage()));
    await tester.pumpAndSettle();
    final install = tester.widget<FilledButton>(
      find.byKey(const ValueKey('apply-app-update')),
    );
    expect(install.onPressed, isNull);
    await tester.tap(find.byKey(const ValueKey('check-app-update')));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 50));
    expect(find.byKey(const ValueKey('cancel-app-update')), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('cancel-app-update')));
    await tester.pumpAndSettle();
    expect(commands, ['snapshot', 'checkUpdate', 'cancelUpdate']);
    expect(tester.takeException(), isNull);
  });

  testWidgets('开机条件不足时显示原生原因并保留关闭状态', (tester) async {
    tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(channel, (
      call,
    ) async {
      if (call.method == 'setStartup') {
        throw PlatformException(
          code: 'startup_unavailable',
          message: '请先导入并保存配置。',
        );
      }
      return {
        'update': {
          'status': 'idle',
          'currentVersion': '3.6.0',
          'automatic': false,
          'busy': false,
        },
        'startup': {'enabled': false, 'error': null},
      };
    });
    addTearDown(
      () => tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(
        channel,
        null,
      ),
    );
    await tester.pumpWidget(const MaterialApp(home: MobileMaintenancePage()));
    await tester.pumpAndSettle();
    final startup = find.byKey(const ValueKey('startup-enabled'));
    await tester.ensureVisible(startup);
    await tester.tap(startup);
    await tester.pumpAndSettle();
    expect(find.text('请先导入并保存配置。'), findsOneWidget);
    expect(tester.widget<RoutingSwitchTile>(startup).value, isFalse);
    expect(tester.takeException(), isNull);
  });
}
