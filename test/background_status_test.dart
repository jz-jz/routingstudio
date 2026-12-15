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

  testWidgets('桌面状态轮询不重复触发主题动画', (tester) async {
    var reads = 0;
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, _) async {
          if (command == 'state') reads++;
          return {
            'state': {'running': true},
          };
        },
      ),
    );
    await tester.pumpAndSettle();
    final app = find.byType(MaterialApp);
    final theme = tester.widget<MaterialApp>(app).theme;
    final previous = reads;
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(reads, greaterThan(previous));
    expect(tester.widget<MaterialApp>(app).theme, same(theme));
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('原生退出请求保留未保存确认，取消后继续运行', (tester) async {
    if (!Platform.isWindows) return;
    const lifecycle = MethodChannel('routingstudio/lifecycle');
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['dirty'] = true;
    snapshot['update'] = {'currentVersion': '3.8.2', 'automatic': false};
    await tester.pumpWidget(
      RoutingStudio(transport: (_, _) async => {'state': snapshot}),
    );
    await tester.pumpAndSettle();
    Object? response;
    final request = messenger.handlePlatformMessage(
      lifecycle.name,
      lifecycle.codec.encodeMethodCall(const MethodCall('requestExit')),
      (data) => response = lifecycle.codec.decodeEnvelope(data!),
    );
    await tester.pumpAndSettle();
    expect(find.text('保存分流规则？'), findsOneWidget);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    await request;
    expect(response, isFalse);
    expect(find.text('保存分流规则？'), findsNothing);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('首次状态超时后仍读取快照并完成启动确认', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['update'] = {'currentVersion': '3.8.1', 'automatic': false};
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          commands.add(command);
          if (commands.length == 1) {
            throw const BridgeFailure('工作区响应较慢。', transient: true);
          }
          return {'state': snapshot};
        },
      ),
    );
    expect(commands, ['state']);
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(commands, ['state', 'state', 'completeUpdateStartup']);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('连接中断后可以重新接管同一个后台，不发送停止命令', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['running'] = true;
    snapshot['runtime'] = {'hostProcessId': 123};
    var reads = 0;
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          commands.add(command);
          if (command == 'state' && ++reads == 2) {
            throw const BridgeFailure('工作区已断开。', disconnected: true);
          }
          return {'state': snapshot};
        },
      ),
    );
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(find.text('工作区已断开。'), findsWidgets);
    await tester.tap(find.widgetWithText(FilledButton, '重新连接'));
    await tester.pump();
    expect(find.text('重新连接'), findsNothing);
    expect(find.text('工作区已断开。'), findsNothing);
    expect(commands, ['state', 'state', 'state']);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('状态读取报错后可以重新连接，不会卡在不可用状态', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, _) async {
          commands.add(command);
          if (commands.length == 1) return {'error': '暂时无法读取工作区。'};
          return {'state': snapshot};
        },
      ),
    );
    await tester.pump();
    expect(find.text('暂时无法读取工作区。'), findsWidgets);
    await tester.tap(find.widgetWithText(FilledButton, '重新连接'));
    await tester.pump();
    expect(commands, ['state', 'state']);
    expect(find.text('重新连接'), findsNothing);
    expect(find.text('暂时无法读取工作区。'), findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('状态失联时保留历史快照，重连后只展示新入口', (tester) async {
    const target = 'sample.example:443';
    const application = 'Example.exe';
    const diagnosis = '1 条实时连接，1 条使用配置的出口。';
    var reads = 0;
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, _) async {
          expect(command, 'state');
          if (++reads == 2) {
            throw const BridgeFailure('工作区已断开。', disconnected: true);
          }
          final port = reads == 1 ? 51234 : 51235;
          return {
            'state': {
              'running': true,
              'capture': {'mode': 'manual'},
              'profile': 'sample.yaml',
              'rules': [
                {
                  'kind': 0,
                  'target': application,
                  'port': '',
                  'policy': 'DIRECT',
                },
              ],
              'applicationRouteDiagnosis': {
                'application': application,
                'policy': 'DIRECT',
                'checkedAt': '10:00:00',
                'running': true,
                'connectionsFresh': true,
                'activeConnections': 1,
                'selectedOutletConnections': 1,
                'observedOutlets': ['DIRECT'],
                'localHops': <Json>[],
              },
              'records': [
                {'id': 'sample-flow', 'target': target, 'outlet': 'DIRECT'},
              ],
              'addresses': [
                {'port': port, 'activePort': port},
              ],
            },
          };
        },
      ),
    );
    await tester.pump();
    expect(find.text('复制默认代理地址'), findsOneWidget);
    expect(find.text(diagnosis), findsOneWidget);
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(find.text('状态待确认'), findsOneWidget);
    expect(find.text('复制默认代理地址'), findsNothing);
    expect(find.text(diagnosis), findsNothing);
    expect(find.text('查看应用连接记录'), findsOneWidget);

    await tester.tap(find.byKey(const ValueKey('nav-2')));
    await tester.pumpAndSettle();
    expect(find.text(target), findsOneWidget);
    expect(find.textContaining('上次快照'), findsOneWidget);
    expect(find.byTooltip('查看连接报文'), findsNothing);
    await tester.tap(find.byKey(const ValueKey('connection-tab-live')));
    await tester.pumpAndSettle();
    expect(find.text('连接快照（待刷新）'), findsOneWidget);
    expect(find.text('检测入口连接'), findsNothing);

    await tester.tap(find.byKey(const ValueKey('nav-1')));
    await tester.pumpAndSettle();
    expect(find.text('代理入口待确认'), findsOneWidget);
    expect(find.text('127.0.0.1:51234'), findsNothing);
    expect(find.text('复制地址'), findsNothing);
    expect(find.text('检测出口 IP'), findsNothing);
    await tester.tap(find.widgetWithText(FilledButton, '重新连接'));
    await tester.pumpAndSettle();
    expect(find.text('127.0.0.1:51235'), findsOneWidget);
    expect(find.text('复制地址'), findsOneWidget);
    expect(find.text('检测出口 IP'), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('nav-0')));
    await tester.pumpAndSettle();
    expect(find.text(diagnosis), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('状态查询超时后继续轮询，不把后台误判为断开', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['running'] = true;
    snapshot['capture'] = {'mode': 'tun', 'active': true};
    snapshot['update'] = {'automatic': true, 'busy': false};
    var reads = 0;
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          if (command != 'state') return {'state': snapshot};
          if (++reads == 2) {
            throw const BridgeFailure('工作区响应较慢，正在等待恢复。', transient: true);
          }
          return {'state': jsonDecode(jsonEncode(snapshot))};
        },
      ),
    );
    const runtime = ValueKey('runtime');
    await tester.pump();
    expect(find.text('系统分流中'), findsOneWidget);
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(find.text('系统分流中'), findsNothing);
    expect(find.text('状态待确认'), findsOneWidget);
    expect(find.text('重新连接'), findsNothing);
    expect(tester.widget<FilledButton>(find.byKey(runtime)).onPressed, isNull);

    snapshot['running'] = false;
    snapshot['canStart'] = true;
    snapshot['capture'] = {'mode': 'tun', 'active': false};
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(reads, 3);
    expect(find.text('代理已停止'), findsOneWidget);
    expect(find.text('状态待确认'), findsNothing);
    expect(
      tester.widget<FilledButton>(find.byKey(runtime)).onPressed,
      isNotNull,
    );
    expect(find.text('正在检查更新恢复'), findsNothing);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('启动回执超时后只核对状态，不重复启动代理', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['canStart'] = true;
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, _) async {
          commands.add(command);
          if (command == 'start') {
            snapshot['running'] = true;
            snapshot['canStart'] = false;
            throw const BridgeFailure('启动回执丢失。', transient: true);
          }
          return {'state': Json.of(snapshot)};
        },
      ),
    );
    const runtime = ValueKey('runtime');
    await tester.pump();
    await tester.tap(find.byKey(runtime));
    await tester.pump();
    expect(find.text('状态待确认'), findsOneWidget);
    expect(tester.widget<FilledButton>(find.byKey(runtime)).onPressed, isNull);
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(commands, ['state', 'start', 'state']);
    expect(find.text('本地入口已运行'), findsOneWidget);
    expect(find.text('停止代理'), findsOneWidget);
    expect(
      tester.widget<FilledButton>(find.byKey(runtime)).onPressed,
      isNotNull,
    );
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('活动账号期间自动热更新，不触发断开账号或停止核心', (tester) async {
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
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 50));
    await tester.pump();
    final initial = reads;
    update['busy'] = false;
    update['ready'] = true;
    update['status'] = 'ready';
    await tester.pump(const Duration(milliseconds: 500));
    await tester.pump();
    await tester.pump();
    expect(reads, greaterThan(initial));
    expect(commands, contains('completeUpdateStartup'));
    expect(commands, contains('installUpdate'));
    expect(commands, isNot(contains('disconnectUniVpn')));
    expect(commands, isNot(contains('stop')));
    expect(commands, isNot(contains('closeRuntime')));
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
      await tester.pump();
      await tester.pump(const Duration(milliseconds: 50));
      await tester.pump();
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

  testWidgets('新版首帧和窗口均已显示后才提交热更新，回包丢失后读取接管结果', (tester) async {
    final steps = <String>[];
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['update'] = {
      'currentVersion': '3.8.1',
      'automatic': false,
      'ready': false,
    };
    snapshot['runtime'] = {'hostProcessId': 123};
    var confirmations = 0;
    StudioBridge.updateNonce = 'ui-handoff-test';
    addTearDown(() => StudioBridge.updateNonce = null);
    messenger.setMockMethodCallHandler(chrome, (call) async {
      if (call.method == 'prepareHotUi') {
        steps.add('prepare-window');
        return 1;
      }
      if (call.method == 'showAfterUpdate') steps.add('show-window');
      return call.method == 'isMaximized' ? false : null;
    });
    tester.binding.addPostFrameCallback((_) => steps.add('frame'));
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          steps.add(command);
          if (command == 'confirmHotUpdate') {
            confirmations++;
            expect(parameters['nonce'], 'ui-handoff-test');
            expect(parameters['processId'], pid);
            expect(steps, contains('frame'));
            snapshot['runtime']['activeUiProcessId'] = pid;
            throw const BridgeFailure('确认回包丢失。', transient: true);
          }
          return {'state': jsonDecode(jsonEncode(snapshot))};
        },
      ),
    );
    await tester.pump();
    await tester.pump();
    await tester.pump();
    expect(steps.indexOf('frame'), lessThan(steps.indexOf('confirmHotUpdate')));
    expect(
      steps.indexOf('prepare-window'),
      lessThan(steps.indexOf('confirmHotUpdate')),
    );
    expect(
      steps.indexOf('show-window'),
      lessThan(steps.indexOf('confirmHotUpdate')),
    );
    final readsAfterConfirm = steps.where((step) => step == 'state').length;
    await tester.pump(const Duration(milliseconds: 450));
    await tester.pump();
    expect(
      steps.where((step) => step == 'state').length,
      readsAfterConfirm + 1,
    );
    expect(confirmations, 1);
    expect(steps, isNot(contains('stop')));
    expect(steps, isNot(contains('closeRuntime')));
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('新版窗口显示失败时不向宿主提交接管', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-empty.json').readAsStringSync())
            as Json;
    snapshot['update'] = {'currentVersion': '3.8.1', 'automatic': false};
    StudioBridge.updateNonce = 'ui-handoff-test';
    addTearDown(() => StudioBridge.updateNonce = null);
    messenger.setMockMethodCallHandler(chrome, (call) async {
      if (call.method == 'prepareHotUi') return 1;
      if (call.method == 'showAfterUpdate') {
        throw PlatformException(code: 'show');
      }
      return call.method == 'isMaximized' ? false : null;
    });
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          commands.add(command);
          return {'state': snapshot};
        },
      ),
    );
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 500));
    expect(commands, ['state', 'completeUpdateStartup']);
    expect(find.text('新版窗口未能显示，当前版本继续运行。'), findsWidgets);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('规则弹窗持有草稿时推迟自动安装，弹窗关闭后自动恢复', (tester) async {
    final snapshot =
        jsonDecode(File('test/fixtures/preview-ready.json').readAsStringSync())
            as Json;
    snapshot['dirty'] = false;
    snapshot['update'] = {
      'latestVersion': '3.8.2',
      'automatic': true,
      'ready': false,
      'busy': true,
    };
    final commands = <String>[];
    await tester.pumpWidget(
      RoutingStudio(
        transport: (command, parameters) async {
          commands.add(command);
          return {'state': jsonDecode(jsonEncode(snapshot))};
        },
      ),
    );
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 300));
    final addRule = find.byKey(const ValueKey('new-rule'));
    await tester.ensureVisible(addRule);
    await tester.tap(addRule);
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 300));
    await tester.enterText(
      find.byKey(const ValueKey('target')),
      'draft.example',
    );
    snapshot['update']['ready'] = true;
    snapshot['update']['busy'] = false;
    await tester.pump(const Duration(milliseconds: 500));
    await tester.pump();
    expect(find.text('draft.example'), findsOneWidget);
    expect(commands, isNot(contains('installUpdate')));
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    await tester.pump(const Duration(milliseconds: 500));
    await tester.pump();
    expect(
      commands.where((command) => command == 'installUpdate'),
      hasLength(1),
    );
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
