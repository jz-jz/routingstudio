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

  for (final checkingNetwork in [true, false]) {
    testWidgets(checkingNetwork ? '代理停止时仍更新本机网络检测' : '代理停止时仍更新 UniVPN 认证', (
      tester,
    ) async {
      final snapshot =
          jsonDecode(
                File('test/fixtures/preview-empty.json').readAsStringSync(),
              )
              as Json;
      snapshot['checkingExit'] = checkingNetwork;
      final account = <String, dynamic>{
        'host': 'vpn.example.com',
        'port': 443,
        'username': 'fixture-user',
        'connection': {'status': 'connecting', 'authenticated': false},
      };
      snapshot['uniVpn'] = {
        'found': true,
        'available': 1,
        'autoImport': false,
        'gateways': checkingNetwork ? [] : [account],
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
