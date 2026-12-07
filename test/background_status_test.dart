import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/main.dart';

void main() {
  const chrome = MethodChannel('routingstudio/window_chrome');
  final messenger =
      TestWidgetsFlutterBinding.ensureInitialized().defaultBinaryMessenger;

  setUp(
    () => messenger.setMockMethodCallHandler(
      chrome,
      (call) async => call.method == 'isMaximized' ? false : null,
    ),
  );
  tearDown(() => messenger.setMockMethodCallHandler(chrome, null));

  testWidgets('代理停止时仍刷新后台更新，活动账号不会被自动更新中断', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    final update = <String, dynamic>{
      'status': 'downloading',
      'busy': true,
      'automatic': true,
      'ready': false,
      'currentVersion': '3.6.0',
      'latestVersion': '3.7.0',
    };
    snapshot['update'] = update;
    snapshot['uniVpn'] = {
      'gateways': [
        {
          'connection': {'status': 'authenticated'},
          'checkingServer': false,
        },
      ],
    };
    var reads = 0;
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          commands.add(command);
          if (command == 'state') reads++;
          return {'state': jsonDecode(jsonEncode(snapshot))};
        },
      ),
    );
    await tester.pumpAndSettle();
    final initial = reads;
    update['busy'] = false;
    update['ready'] = true;
    update['status'] = 'ready';
    await tester.pump(const Duration(milliseconds: 500));
    await tester.pump();
    expect(reads, greaterThan(initial));
    expect(commands, contains('completeUpdateStartup'));
    expect(commands, isNot(contains('installUpdate')));
    expect(commands, isNot(contains('disconnectUniVpn')));
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  for (final (kind, description) in [
    ('network', '本机网络检测'),
    ('certificate', 'UniVPN 证书检查'),
    ('authentication', 'UniVPN 认证'),
  ]) {
    testWidgets('代理停止时仍更新$description', (tester) async {
      final snapshot =
          jsonDecode(
                File('test/fixtures/preview-empty.json').readAsStringSync(),
              )
              as Json;
      snapshot['checkingExit'] = kind == 'network';
      final account = <String, dynamic>{
        'host': 'vpn.example.com',
        'port': 443,
        'username': 'fixture-user',
        'checkingServer': kind == 'certificate',
        'connection': kind == 'authentication'
            ? {'status': 'connecting', 'authenticated': false}
            : null,
      };
      snapshot['uniVpn'] = {
        'found': true,
        'available': 1,
        'autoImport': false,
        'gateways': kind == 'network' ? [] : [account],
      };
      var reads = 0;
      await tester.pumpWidget(
        RoutingStudio(
          transport: (command, parameters) async {
            expect(command, 'state');
            reads++;
            return {'state': jsonDecode(jsonEncode(snapshot))};
          },
        ),
      );
      await tester.pumpAndSettle();
      final initial = reads;
      await tester.pump(const Duration(milliseconds: 500));
      await tester.pump();
      expect(reads, greaterThan(initial));

      snapshot['checkingExit'] = false;
      account['checkingServer'] = false;
      account['connection'] = {'status': 'failed', 'authenticated': false};
      await tester.pump(const Duration(milliseconds: 500));
      await tester.pump();
      final finished = reads;
      await tester.pump(const Duration(seconds: 1));
      expect(reads, finished);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox.shrink());
    });
  }
}
