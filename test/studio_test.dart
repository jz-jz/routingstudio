import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/routing_design.dart';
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
    Future<List<Json>> Function(int, String?)? readImportedRules,
    Future<List<Json>> Function()? readApplications,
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
              command: (name, [parameters = const {}]) async {
                final error = await command?.call(name, parameters);
                if (context.mounted) setState(() {});
                return error;
              },
              readImportedRules: readImportedRules,
              readApplications: readApplications,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('rejected capture settings keep the confirmed choices', (
    tester,
  ) async {
    final commands = <Json>[];
    await show(
      tester,
      {
        'capture': {'mode': 'tun'},
      },
      page: 3,
      size: const Size(480, 800),
      command: (name, [parameters = const {}]) async {
        commands.add({'command': name, ...parameters});
        return '无法保存工作区设置。';
      },
    );

    for (final (key, choice, original) in [
      ('capture-mode-tun', '仅本地入口 · 高级', '系统分流 · TUN'),
      ('ipv6-null', '启用 IPv6', '跟随导入配置'),
    ]) {
      final field = find.byKey(ValueKey(key));
      await tester.ensureVisible(field);
      await tester.tap(field);
      await tester.pumpAndSettle();
      await tester.tap(find.text(choice).last);
      await tester.pumpAndSettle();
      await tester.ensureVisible(field);
      expect(find.text(original).hitTestable(), findsOneWidget);
      expect(find.text('无法保存工作区设置。'), findsOneWidget);
    }
    expect(commands, [
      {'command': 'setCaptureMode', 'value': 'manual'},
      {'command': 'setIpv6Enabled', 'enabled': true},
    ]);
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'IPv6 override exposes imported setting and sends an explicit choice',
    (tester) async {
      final state = sample('ready')
        ..['capture'] = {
          'mode': 'tun',
          'active': false,
          'configuredIpv6': false,
          'ipv6Override': null,
          'effectiveIpv6': false,
        };
      final actions = <Json>[];
      await show(
        tester,
        state,
        page: 3,
        size: const Size(480, 800),
        command: (name, [parameters = const {}]) async {
          actions.add({'command': name, ...parameters});
          (state['capture'] as Json)['ipv6Override'] = parameters['enabled'];
          return null;
        },
      );
      final field = find.byKey(const ValueKey('ipv6-null'));
      await tester.ensureVisible(field);
      expect(find.textContaining('导入配置：禁用'), findsOneWidget);
      await tester.tap(field);
      await tester.pumpAndSettle();
      await tester.tap(find.text('启用 IPv6').last);
      await tester.pumpAndSettle();
      expect(actions, [
        {'command': 'setIpv6Enabled', 'enabled': true},
      ]);
      expect((state['capture'] as Json)['configuredIpv6'], false);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets(
    'three connection views create a priority route from structured identity',
    (tester) async {
      for (final mode in ['history', 'live', 'logs']) {
        await tester.pumpWidget(const SizedBox.shrink());
        final identity = <String, dynamic>{
          'host': 'api.example.test',
          'port': 443,
          'process': 'App.exe',
        };
        final state = sample('ready')
          ..['records'] = [
            {
              ...identity,
              'time': '12:00:00',
              'target': 'api.example.test:443',
              'outlet': 'REJECT',
              'matchedRule': 'MATCH',
              'problem': '规则拒绝',
            },
          ]
          ..['activeConnections'] = [
            {
              ...identity,
              'id': 'one',
              'network': 'tcp',
              'target': 'api.example.test:443',
              'outlet': 'DIRECT',
              'matchedRule': 'MATCH',
              'upload': 0,
              'download': 0,
              'startedAt': '12:00:00',
            },
          ]
          ..['logs'] = [
            {
              ...identity,
              'time': '12:00:00',
              'level': 'warning',
              'source': '核心',
              'message': '展示文字中的 other.test 不应成为匹配值',
            },
          ];
        Json? submitted;
        await show(
          tester,
          state,
          page: 2,
          command: (name, [args = const {}]) async {
            if (name == 'quickRoute') submitted = args['rule'] as Json;
            return null;
          },
        );
        await tester.tap(find.byKey(ValueKey('connection-tab-$mode')));
        await tester.pumpAndSettle();
        await tester.tap(find.byTooltip('快捷分流'));
        await tester.pumpAndSettle();
        await tester.tap(find.text('域名：api.example.test'));
        await tester.pumpAndSettle();
        expect(
          tester
              .widget<TextField>(find.byKey(const ValueKey('target')))
              .controller!
              .text,
          'api.example.test',
        );
        await tester.tap(find.byType(DropdownButtonFormField<String>));
        await tester.pumpAndSettle();
        await tester.tap(find.text('直连 · DIRECT').last);
        await tester.pumpAndSettle();
        await tester.tap(find.text('保存并应用'));
        await tester.pumpAndSettle();
        expect(submitted, {
          'kind': 1,
          'target': 'api.example.test',
          'port': '',
          'policy': 'DIRECT',
        });
        expect(find.text('快捷规则已保存，下次启动生效。'), findsOneWidget);
      }
    },
  );

  testWidgets(
    'saved shortcut reports a later apply failure on the connection page',
    (tester) async {
      var state = sample('running')
        ..['records'] = [
          {
            'time': '12:00:00',
            'target': 'api.example.test:443',
            'host': 'api.example.test',
            'port': 443,
            'process': 'App.exe',
            'outlet': 'REJECT',
            'matchedRule': 'MATCH',
            'problem': '规则拒绝',
          },
        ];
      late StateSetter update;
      await tester.pumpWidget(
        MaterialApp(
          theme: studioTheme(),
          home: StatefulBuilder(
            builder: (context, change) {
              update = change;
              return Studio(
                page: 2,
                onNavigate: (_) {},
                snapshot: state,
                working: false,
                command: (name, [args = const {}]) async {
                  if (name == 'quickRoute') {
                    change(
                      () => state = {
                        ...state,
                        'busy': true,
                        'pendingChanges': true,
                        'warning': false,
                      },
                    );
                  }
                  return null;
                },
              );
            },
          ),
        ),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.byTooltip('快捷分流'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('域名：api.example.test'));
      await tester.pumpAndSettle();
      await tester.tap(find.byType(DropdownButtonFormField<String>));
      await tester.pumpAndSettle();
      await tester.tap(find.text('直连 · DIRECT').last);
      await tester.pumpAndSettle();
      await tester.tap(find.widgetWithText(FilledButton, '保存并应用').last);
      await tester.pumpAndSettle();
      expect(find.text('快捷规则已保存，正在应用。已有连接保持原出口。'), findsOneWidget);
      update(
        () => state = {
          ...state,
          'busy': false,
          'pendingChanges': true,
          'warning': true,
          'message': '新配置校验失败，当前代理继续使用原配置。',
        },
      );
      await tester.pumpAndSettle();
      expect(find.textContaining('快捷规则已保存，但未应用。'), findsOneWidget);
      expect(find.text('快捷规则已应用，新连接生效；已有连接保持原出口。'), findsNothing);
    },
  );

  testWidgets(
    'application shortcut keeps a save failure visible without claiming success',
    (tester) async {
      final state = sample('ready')
        ..['records'] = [
          {
            'time': '12:00:00',
            'target': '192.0.2.1:443',
            'host': '192.0.2.1',
            'port': 443,
            'process': 'App.exe',
            'outlet': 'REJECT',
            'matchedRule': 'MATCH',
            'problem': '规则拒绝',
          },
        ];
      await show(
        tester,
        state,
        page: 2,
        command: (name, [args = const {}]) async =>
            name == 'quickRoute' ? '保存失败，请检查目录。' : null,
      );
      await tester.tap(find.byTooltip('快捷分流'));
      await tester.pumpAndSettle();
      expect(find.textContaining('域名：'), findsNothing);
      await tester.tap(find.text('应用：App.exe'));
      await tester.pumpAndSettle();
      await tester.tap(find.byType(DropdownButtonFormField<String>));
      await tester.pumpAndSettle();
      await tester.tap(find.text('直连 · DIRECT').last);
      await tester.pumpAndSettle();
      await tester.tap(find.text('保存并应用'));
      await tester.pumpAndSettle();
      expect(find.text('保存失败，请检查目录。'), findsOneWidget);
      expect(find.text('快捷规则已保存，下次启动生效。'), findsNothing);
      expect(find.byType(AlertDialog), findsOneWidget);
    },
  );

  testWidgets('unstructured log text cannot offer a route shortcut', (
    tester,
  ) async {
    final state = sample('ready')
      ..['logs'] = [
        {
          'time': '12:00:00',
          'level': 'warning',
          'source': '核心',
          'message': 'tcp example.test:443 来源 App.exe',
        },
      ];
    await show(tester, state, page: 2);
    await tester.tap(find.byKey(const ValueKey('connection-tab-logs')));
    await tester.pumpAndSettle();
    expect(find.byTooltip('快捷分流'), findsNothing);
  });

  testWidgets(
    'captures the desktop window controls offscreen',
    (tester) async {
      const channel = MethodChannel('routingstudio/window_chrome');
      final messenger = tester.binding.defaultBinaryMessenger;
      messenger.setMockMethodCallHandler(
        channel,
        (call) async => call.method == 'isMaximized' ? true : null,
      );
      addTearDown(() => messenger.setMockMethodCallHandler(channel, null));
      final oldDisableShadows = debugDisableShadows;
      if (previews != null) debugDisableShadows = false;
      try {
        await show(tester, sample('ready'));
        expect(find.byTooltip('窗口菜单'), findsNothing);
        expect(find.text('本机工作区'), findsNothing);
        await preview(tester, '12-window-controls');
      } finally {
        debugDisableShadows = oldDisableShadows;
      }
    },
    variant: TargetPlatformVariant({TargetPlatform.windows}),
  );

  testWidgets('imported subscription and read-only rules remain visible', (
    tester,
  ) async {
    final state = sample('empty')
      ..['profile'] = 'clash-verge.yaml'
      ..['clash'] = {
        'subscriptionName': '验收订阅',
        'ruleCount': 51,
        'proxyProviderNames': ['验收节点源'],
      };
    final requests = <int>[];
    await show(
      tester,
      state,
      page: 3,
      readImportedRules: (offset, revision) async {
        requests.add(offset);
        final texts = offset == 0
            ? List.generate(
                50,
                (index) => 'DOMAIN,fixture-$index.example,DIRECT',
              )
            : ['MATCH,REJECT'];
        return [
          for (final (index, text) in texts.indexed)
            {'index': offset + index, 'text': text, 'enabled': true},
        ];
      },
    );
    expect(find.text('订阅来源：验收订阅'), findsOneWidget);
    expect(find.text('YAML 节点提供器：验收节点源'), findsOneWidget);
    await tester.ensureVisible(find.text('已导入 51 条原规则 · 前往规则'));
    await tester.tap(find.text('已导入 51 条原规则 · 前往规则'));
    await tester.pumpAndSettle();
    expect(requests, [0]);
    expect(
      find.text('1. DOMAIN,fixture-0.example,DIRECT', findRichText: true),
      findsOneWidget,
    );
    await tester.tap(find.byTooltip('下一页'));
    await tester.pumpAndSettle();
    expect(find.text('51. MATCH,REJECT', findRichText: true), findsOneWidget);
    expect(requests, [0, 50]);
    expect(tester.takeException(), isNull);
  });

  testWidgets('rule preferences keep an edited rule off until enabled', (
    tester,
  ) async {
    final rule = <String, dynamic>{
      'kind': 1,
      'target': 'internal.example',
      'port': '',
      'policy': 'office-node',
    };
    final state = <String, dynamic>{
      'profile': 'test.yaml',
      'running': true,
      'capture': {'mode': 'manual'},
      'rules': [rule],
      'policies': ['DIRECT', 'REJECT', 'office-node'],
      'policyAliases': {'office-node': '办公出口'},
    };
    final actions = <Json>[];
    await show(
      tester,
      state,
      command: (name, [arguments = const {}]) async {
        actions.add({'command': name, ...arguments});
        if (name == 'setRuleEnabled') {
          rule['enabled'] = arguments['enabled'];
          state['pendingChanges'] = true;
        } else if (name == 'setRule') {
          rule.addAll(arguments['rule'] as Json);
        } else if (name == 'apply') {
          state['pendingChanges'] = false;
        }
        return null;
      },
    );

    final toggle = find.byKey(const ValueKey('rule-enabled-0'));
    expect(tester.widget<RoutingSwitch>(toggle).value, isTrue);
    expect(find.text('办公出口', findRichText: true), findsWidgets);
    expect(find.text('原名：office-node', findRichText: true), findsOneWidget);
    await tester.tap(toggle);
    await tester.pumpAndSettle();
    expect(tester.widget<RoutingSwitch>(toggle).value, isFalse);
    expect(actions.single, {
      'command': 'setRuleEnabled',
      'index': 0,
      'enabled': false,
    });

    final edit = find.text('编辑规则');
    await tester.ensureVisible(edit);
    await tester.tap(edit);
    await tester.pumpAndSettle();
    expect(find.text('此规则已停用，保存修改后仍保持停用。'), findsOneWidget);
    await tester.enterText(
      find.byKey(const ValueKey('target')),
      'changed.example',
    );
    await tester.tap(find.text('保存修改'));
    await tester.pumpAndSettle();
    expect(tester.widget<RoutingSwitch>(toggle).value, isFalse);
    expect((actions[1]['rule'] as Json)['policy'], 'office-node');
    expect((actions[1]['rule'] as Json).containsKey('enabled'), isFalse);
    await tester.tap(find.byKey(const ValueKey('apply-changes')));
    await tester.pumpAndSettle();
    expect(actions.last, {'command': 'apply'});
    expect(find.byKey(const ValueKey('apply-changes')), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('rule preferences toggle only the selected imported occurrence', (
    tester,
  ) async {
    const raw = 'DOMAIN,duplicate.example,office-node';
    final state = <String, dynamic>{
      'profile': 'test.yaml',
      'canStart': true,
      'clash': {
        'ruleCount': 2,
        'disabledRuleCount': 0,
        'rulesRevision': 'revision',
      },
      'policies': ['DIRECT', 'office-node'],
      'policyAliases': {'office-node': '办公出口'},
      'rules': [
        {'kind': 1, 'target': 'custom.example', 'port': '', 'policy': 'DIRECT'},
      ],
    };
    final imported = <Json>[
      for (var index = 0; index < 2; index++)
        {'index': index, 'text': raw, 'policy': 'office-node', 'enabled': true},
    ];
    final actions = <Json>[];
    final pending = Completer<void>();
    await show(
      tester,
      state,
      readImportedRules: (offset, revision) async {
        expect(revision, 'revision');
        return imported.skip(offset).toList();
      },
      command: (name, [arguments = const {}]) async {
        actions.add({'command': name, ...arguments});
        if (name == 'setImportedRuleEnabled') {
          await pending.future;
          imported[arguments['index'] as int]['enabled'] = arguments['enabled'];
          (state['clash'] as Json)['disabledRuleCount'] = 1;
          state['dirty'] = true;
        } else if (name == 'saveRules') {
          state['dirty'] = false;
        }
        return null;
      },
    );
    expect(find.text('custom.example'), findsWidgets);
    await tester.tap(find.text('Clash 导入'));
    await tester.pumpAndSettle();
    final first = find.byKey(const ValueKey('imported-rule-enabled-0'));
    final second = find.byKey(const ValueKey('imported-rule-enabled-1'));
    expect(find.text('出口：办公出口（原名：office-node）'), findsNWidgets(2));
    expect(find.byType(AlertDialog), findsNothing);
    await tester.tap(second);
    await tester.pump();
    expect(tester.widget<RoutingSwitch>(second).updating, isTrue);
    expect(tester.widget<RoutingSwitch>(first).onChanged, isNull);
    pending.complete();
    await tester.pumpAndSettle();
    expect(tester.widget<RoutingSwitch>(first).value, isTrue);
    expect(tester.widget<RoutingSwitch>(second).value, isFalse);
    expect(actions.single, {
      'command': 'setImportedRuleEnabled',
      'revision': 'revision',
      'index': 1,
      'enabled': false,
    });
    expect(find.text('Clash 原规则 · 2 条 · 1 条停用'), findsOneWidget);
    await preview(tester, '13-imported-rule-toggles');
    await tester.tap(find.text('保存规则'));
    await tester.pumpAndSettle();
    expect(actions.last, {'command': 'saveRules'});
    expect(tester.takeException(), isNull);
  });

  testWidgets('rule preferences rename provider members without changing IDs', (
    tester,
  ) async {
    final group = <String, dynamic>{
      'name': 'office-group',
      'options': ['DIRECT', 'provider-node'],
      'selected': 'provider-node',
    };
    final aliases = {'office-group': '办公策略'};
    final state = <String, dynamic>{
      'profile': 'test.yaml',
      'running': true,
      'policies': ['DIRECT', 'REJECT', 'office-group'],
      'policyGroups': [group],
      'policyAliases': aliases,
    };
    final actions = <Json>[];
    await show(
      tester,
      state,
      page: 3,
      command: (name, [arguments = const {}]) async {
        actions.add({'command': name, ...arguments});
        final policy = arguments['policy'] as String;
        final alias = arguments['alias'] as String;
        if (alias.isEmpty) {
          aliases.remove(policy);
        } else {
          aliases[policy] = alias;
        }
        return null;
      },
    );

    final manage = find.byKey(const ValueKey('manage-policy-aliases'));
    final rename = find.byKey(const ValueKey('rename-policy-provider-node'));
    final choice = find.byKey(const ValueKey('policy-group-office-group'));
    await tester.ensureVisible(manage);
    await tester.tap(manage);
    await tester.pumpAndSettle();
    expect(find.byKey(const ValueKey('rename-policy-DIRECT')), findsNothing);
    expect(find.byKey(const ValueKey('rename-policy-REJECT')), findsNothing);
    await tester.tap(rename);
    await tester.pumpAndSettle();
    await tester.enterText(find.byKey(const ValueKey('policy-alias')), '订阅节点');
    await tester.tap(find.text('保存别名'));
    await tester.pumpAndSettle();
    expect(find.text('原名：provider-node', findRichText: true), findsOneWidget);
    await tester.tap(find.text('关闭'));
    await tester.pumpAndSettle();
    expect(
      tester.widget<DropdownButton<String>>(choice).value,
      'provider-node',
    );
    expect(find.text('订阅节点'), findsOneWidget);
    expect(find.byKey(const ValueKey('apply-changes')), findsNothing);

    await tester.tap(manage);
    await tester.pumpAndSettle();
    await tester.tap(rename);
    await tester.pumpAndSettle();
    await tester.tap(find.text('恢复原名'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('关闭'));
    await tester.pumpAndSettle();
    expect(find.text('provider-node'), findsOneWidget);
    expect(actions, [
      {'command': 'setPolicyAlias', 'policy': 'provider-node', 'alias': '订阅节点'},
      {'command': 'setPolicyAlias', 'policy': 'provider-node', 'alias': ''},
    ]);
    expect(tester.takeException(), isNull);
  });

  testWidgets('UniVPN is selectable in rule edit, quick routing and defaults', (
    tester,
  ) async {
    const policy = 'UniVPN · vpn.example:443 · 832EBF567ABF';
    const account = 'UniVPN · office-user';
    final fallback = <String, dynamic>{'selected': null, 'inherited': 'DIRECT'};
    final authentication = <String, dynamic>{'status': 'disconnected'};
    final rules = <Json>[];
    final state = sample('ready')
      ..['rules'] = rules
      ..['defaultOutlet'] = fallback
      ..['policies'] = [
        'DIRECT',
        'REJECT',
        for (var index = 0; index < 50; index++) 'node-$index',
        policy,
      ]
      ..['capture'] = {'mode': 'tun'}
      ..['uniVpn'] = {
        'available': 1,
        'autoImport': false,
        'gateways': [
          {
            'policy': policy,
            'host': 'vpn.example',
            'port': 443,
            'username': 'office-user',
            'connection': authentication,
          },
        ],
      }
      ..['records'] = [
        {
          'time': '12:00:00',
          'target': 'host.example:443',
          'host': 'host.example',
          'port': 443,
          'outlet': 'DIRECT',
          'matchedRule': 'Match',
          'process': 'App.exe',
          'problem': null,
        },
      ];
    final actions = <Json>[];
    await show(
      tester,
      state,
      command: (name, [arguments = const {}]) async {
        actions.add({'command': name, ...arguments});
        switch (name) {
          case 'setRule':
            final rule = arguments['rule'] as Json;
            if (arguments['index'] == -1) {
              rules.add(rule);
            } else {
              rules[arguments['index'] as int] = rule;
            }
          case 'setDefaultOutlet':
            fallback['selected'] = arguments['policy'];
            state['dirty'] = true;
          case 'saveRules':
            state['dirty'] = false;
        }
        return null;
      },
    );

    Future<void> choose(Finder dropdown) async {
      await tester.ensureVisible(dropdown);
      await tester.tap(dropdown);
      await tester.pumpAndSettle();
      expect(find.text('未认证 · vpn.example:443'), findsWidgets);
      await tester.tap(find.text(account).last);
      await tester.pumpAndSettle();
      expect(find.textContaining('认证失败时连接会报错'), findsOneWidget);
    }

    final ruleOutlet = find.byKey(const ValueKey('rule-outlet'));
    final defaultOutlet = find.byKey(const ValueKey('default-outlet'));
    await tester.tap(find.byKey(const ValueKey('new-rule')));
    await tester.pumpAndSettle();
    await tester.enterText(
      find.byKey(const ValueKey('target')),
      'internal.example',
    );
    await choose(ruleOutlet);
    await tester.tap(find.text('管理 UniVPN 认证'));
    await tester.pumpAndSettle();
    expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
    authentication['status'] = 'authenticated';
    await tester.tap(find.text('关闭'));
    await tester.pumpAndSettle();
    expect(find.text('已认证 · vpn.example:443'), findsOneWidget);
    expect(find.textContaining('认证失败时连接会报错'), findsNothing);
    await tester.tap(find.text('添加规则'));
    await tester.pumpAndSettle();
    expect(rules.single['policy'], policy);

    authentication['status'] = 'disconnected';
    final edit = find.text('编辑规则');
    await tester.ensureVisible(edit);
    await tester.tap(edit);
    await tester.pumpAndSettle();
    expect(find.textContaining('认证失败时连接会报错'), findsOneWidget);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();

    await tester.tap(find.byKey(const ValueKey('nav-2')));
    await tester.pumpAndSettle();
    await tester.tap(find.byTooltip('快捷分流'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('域名：host.example'));
    await tester.pumpAndSettle();
    await choose(ruleOutlet);
    await tester.tap(find.text('保存并应用'));
    await tester.pumpAndSettle();
    expect(actions.last['command'], 'quickRoute');
    expect((actions.last['rule'] as Json)['policy'], policy);

    await tester.tap(find.byKey(const ValueKey('nav-3')));
    await tester.pumpAndSettle();
    await choose(defaultOutlet);
    expect(actions.last, {'command': 'setDefaultOutlet', 'policy': policy});
    await preview(tester, '14-univpn-default');
    final save = find.text('保存规则与出口');
    await tester.ensureVisible(save);
    await tester.tap(save);
    await tester.pumpAndSettle();
    expect(actions.last['command'], 'saveRules');
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'a saved UniVPN site without a username is selectable while running',
    (tester) async {
      const policy = 'UniVPN · vpn.example:443 · 832EBF567ABF';
      const label = 'UniVPN · vpn.example:443';
      final fallback = <String, dynamic>{
        'selected': null,
        'inherited': 'DIRECT',
      };
      final state = sample('running')
        ..['rules'] = <Json>[]
        ..['defaultOutlet'] = fallback
        ..['policies'] = ['DIRECT', 'REJECT', policy]
        ..['capture'] = {'mode': 'tun', 'active': true}
        ..['uniVpn'] = {
          'available': 1,
          'autoImport': false,
          'gateways': [
            {
              'policy': policy,
              'host': 'vpn.example',
              'port': 443,
              'username': null,
              'connection': {'status': 'disconnected'},
            },
          ],
        };
      final actions = <Json>[];
      await show(
        tester,
        state,
        command: (name, [arguments = const {}]) async {
          actions.add({'command': name, ...arguments});
          if (name == 'setDefaultOutlet') {
            fallback['selected'] = arguments['policy'];
          }
          return null;
        },
      );

      Future<void> choose(String key) async {
        final dropdown = find.byKey(ValueKey(key));
        await tester.ensureVisible(dropdown);
        await tester.tap(dropdown);
        await tester.pumpAndSettle();
        expect(find.text('待填写用户名 · vpn.example:443'), findsWidgets);
        await tester.tap(find.text(label).last);
        await tester.pumpAndSettle();
        expect(find.textContaining('使用前请填写用户名并完成认证'), findsOneWidget);
      }

      expect(find.text('已导入的 UniVPN 站点可以在「新建规则」中选为出口。'), findsOneWidget);
      await tester.tap(find.byKey(const ValueKey('new-rule')));
      await tester.pumpAndSettle();
      await tester.enterText(
        find.byKey(const ValueKey('target')),
        'internal.example',
      );
      await choose('rule-outlet');
      await tester.tap(find.text('添加规则'));
      await tester.pumpAndSettle();
      expect(actions.single['command'], 'setRule');
      expect((actions.single['rule'] as Json)['policy'], policy);

      await tester.tap(find.byKey(const ValueKey('nav-3')));
      await tester.pumpAndSettle();
      await choose('default-outlet');
      expect(actions.last, {'command': 'setDefaultOutlet', 'policy': policy});
    },
  );

  testWidgets('confirmed Clash import opens visible rules and can start', (
    tester,
  ) async {
    final state = sample('empty')
      ..['clashImportPreview'] = {'rules': 1, 'outlets': 1};
    final commands = <String>[];
    await show(
      tester,
      state,
      page: 3,
      command: (name, [parameters = const {}]) async {
        commands.add(name);
        if (name == 'confirmClashImport') {
          state
            ..['profile'] = 'clash-verge.yaml'
            ..['clashImportPreview'] = null
            ..['canStart'] = true
            ..['clash'] = {
              'ruleCount': 1,
              'rulePreview': ['DOMAIN,fixture.example,REJECT'],
            };
        }
        return null;
      },
    );
    await tester.ensureVisible(find.text('确认导入'));
    await tester.tap(find.text('确认导入'));
    await tester.pumpAndSettle();
    expect(find.text('1. DOMAIN,fixture.example,REJECT'), findsOneWidget);
    expect(commands, ['confirmClashImport']);
    await tester.tap(find.byKey(const ValueKey('runtime')));
    expect(commands, ['confirmClashImport', 'start']);
    expect(tester.takeException(), isNull);
  });

  testWidgets('application selection searches and fills the real rule field', (
    tester,
  ) async {
    var reads = 0;
    await show(
      tester,
      sample('ready'),
      readApplications: () async {
        reads++;
        return [
          {'name': 'HTTP client', 'process': 'curl.exe'},
          {'name': 'Browser', 'process': 'msedge.exe'},
        ];
      },
    );
    await tester.tap(find.byKey(const ValueKey('choose-application')));
    await tester.pumpAndSettle();
    expect(reads, 1);
    await tester.enterText(find.widgetWithText(TextField, '搜索应用或进程名'), 'curl');
    await tester.pumpAndSettle();
    expect(find.text('Browser'), findsNothing);
    await preview(tester, '08-application-picker');
    await tester.tap(find.text('HTTP client'));
    await tester.pumpAndSettle();
    expect(
      tester
          .widget<TextField>(find.byKey(const ValueKey('target')))
          .controller!
          .text,
      'curl.exe',
    );
    expect(tester.takeException(), isNull);
  });

  testWidgets('unfinished matching is not evidence of a route decision', (
    tester,
  ) async {
    final state = sample('running')
      ..['records'] = [
        {
          'time': '12:00:00',
          'target': 'early.example:443',
          'outlet': '未选定出口',
          'matchedRule': '尚未完成规则匹配',
          'problem': '目标域名解析失败',
        },
        {
          'time': '12:00:01',
          'target': 'later.example:443',
          'outlet': '未选定出口',
          'matchedRule': '等待匹配',
          'ruleMatched': false,
          'problem': '目标域名解析失败',
        },
      ];
    await show(tester, state);
    expect(find.text('尚未确认规则命中'), findsOneWidget);
    expect(find.text('已命中规则，出口连接失败'), findsNothing);
    await tester.tap(find.text('检查规则生效'));
    await tester.pumpAndSettle();
    expect(find.textContaining('2 条拦截或失败'), findsOneWidget);
    expect(find.text('命中：等待匹配'), findsNothing);
  });

  testWidgets('fallback rejection and unsupported UDP are not rule rejection', (
    tester,
  ) async {
    final state = sample('running');
    for (final (rule, problem, expected) in [
      ('未匹配规则，拒绝连接', '规则拒绝连接', '尚未确认规则命中'),
      ('无法确认来源进程，进程规则要求拒绝', '规则拒绝连接', '尚未确认规则命中'),
      ('Match', '规则拒绝 UDP 请求。', '已命中拒绝规则'),
      ('Match', '所选代理出口不支持 UDP，已拒绝请求。', '已命中规则，出口连接失败'),
    ]) {
      state['records'] = [
        {'matchedRule': rule, 'problem': problem},
      ];
      await show(tester, state);
      expect(find.text(expected), findsOneWidget);
    }
  });

  testWidgets('route feedback separates UniVPN prerequisites from failures', (
    tester,
  ) async {
    const pending = {
      'matchedRule': 'Match',
      'certificatePending': true,
      'problem': '证书待确认，本次未发起认证',
    };
    const unauthenticated = {
      'matchedRule': 'Match',
      'problem': 'UniVPN 账号未认证，本次未发起连接',
    };
    const timeout = {'matchedRule': 'Match', 'problem': '出口连接超时'};
    final state = sample('running');
    for (final (records, expected) in [
      ([pending], '已命中规则，证书待确认'),
      ([unauthenticated], '已命中规则，UniVPN 待认证'),
      ([pending, unauthenticated, timeout], '已命中规则，出口连接失败'),
    ]) {
      state['records'] = records;
      await show(tester, state);
      expect(find.text(expected), findsOneWidget);
    }
    final details = tester.widget<Tooltip>(
      find.ancestor(
        of: find.text('已命中规则，出口连接失败'),
        matching: find.byType(Tooltip),
      ),
    );
    expect(details.message, contains('1 条证书待确认'));
    expect(details.message, contains('1 条待认证'));
    expect(details.message, contains('1 条出口失败'));
  });

  testWidgets('connection search accepts displayed and original rule names', (
    tester,
  ) async {
    final state = sample('running')
      ..['records'] = [
        for (final (name, rule) in [
          ('default', 'Match'),
          ('domain', 'DomainSuffix(example.com)'),
        ])
          {
            'time': '12:00:00',
            'target': '$name.example.com:443',
            'outlet': 'DIRECT',
            'matchedRule': rule,
          },
      ];
    await show(tester, state, page: 2);
    for (final query in ['默认规则', '域名后缀', 'DomainSuffix(example.com)']) {
      await tester.enterText(
        find.byKey(const ValueKey('connection-search')),
        query,
      );
      await tester.pumpAndSettle();
      final name = query == '默认规则' ? 'default' : 'domain';
      expect(find.text('$name.example.com:443'), findsOneWidget);
      expect(find.text('已转发'), findsOneWidget);
    }
  });

  testWidgets('normal closes stay visible but are not failures or forwards', (
    tester,
  ) async {
    final closed = <String, dynamic>{
      'time': '12:00:00',
      'target': 'closed.example:443',
      'outlet': 'DIRECT',
      'matchedRule': 'Match',
      'ruleMatched': true,
      'problem': '来源应用已关闭连接',
      'closedNormally': true,
    };
    final state = sample('running')..['records'] = [closed];
    await show(tester, state);
    expect(find.text('已命中规则，连接已关闭'), findsOneWidget);
    expect(find.text('已命中规则，出口连接失败'), findsNothing);
    state['records'] = [
      closed,
      {
        ...closed,
        'target': 'timeout.example:443',
        'problem': '出口连接超时',
        'closedNormally': false,
      },
    ];
    await show(tester, state);
    expect(find.text('已命中规则，出口连接失败'), findsOneWidget);
    await tester.tap(find.text('检查规则生效'));
    await tester.pumpAndSettle();
    expect(find.textContaining('1 条拦截或失败'), findsOneWidget);
    expect(find.text('closed.example:443'), findsOneWidget);
    expect(find.text('命中：默认规则'), findsNWidgets(2));
    expect(find.text('已转发'), findsNothing);
    await tester.tap(find.text('仅拦截/失败'));
    await tester.pumpAndSettle();
    expect(find.text('closed.example:443'), findsNothing);
    expect(find.text('timeout.example:443'), findsOneWidget);
  });

  testWidgets('legacy host close reasons respect explicit negative flags', (
    tester,
  ) async {
    const legacy = {
      'time': '12:00:00',
      'outlet': 'DIRECT',
      'matchedRule': 'Match',
    };
    final state = sample('running')
      ..['records'] = [
        for (final problem in [
          '来源应用已关闭连接 [client_read_eof]',
          '来源应用已断开，无法回传数据 [client_write_reset]',
          '来源侧 TCP 连接已重置 [client_read_reset]',
          '代理停止，连接已关闭',
        ])
          {...legacy, 'target': 'closed.example:443', 'problem': problem},
      ];
    await show(tester, state);
    expect(find.text('已命中规则，连接已关闭'), findsOneWidget);
    state['records'] = [
      ...(state['records'] as List),
      {
        ...legacy,
        'target': 'explicit.example:443',
        'problem': '来源应用已关闭连接',
        'closedNormally': false,
      },
      {...legacy, 'target': 'cancel.example:443', 'problem': '连接超时或已取消'},
      {
        ...legacy,
        'target': 'upstream.example:443',
        'problem': '上游重置连接 [upstream_read_reset]',
      },
    ];
    await show(tester, state);
    await tester.tap(find.text('检查规则生效'));
    await tester.pumpAndSettle();
    expect(find.textContaining('3 条拦截或失败'), findsOneWidget);
    await tester.tap(find.text('仅拦截/失败'));
    await tester.pumpAndSettle();
    expect(find.text('closed.example:443'), findsNothing);
    expect(find.text('explicit.example:443'), findsOneWidget);
    expect(find.text('cancel.example:443'), findsOneWidget);
    expect(find.text('upstream.example:443'), findsOneWidget);
  });

  testWidgets('rule feedback distinguishes waiting, matches and old sessions', (
    tester,
  ) async {
    final state = sample('running')..['records'] = <Json>[];
    await show(tester, state);
    expect(find.text('等待应用流量'), findsOneWidget);
    expect(find.text('已观察到规则命中'), findsNothing);
    state['records'] = [
      {
        'target': 'example.com:443',
        'time': '12:00:00',
        'outlet': '办公出口',
        'problem': null,
        'matchedRule': 'DomainSuffix(example.com)',
      },
    ];
    await show(tester, state);
    expect(find.text('已观察到规则命中'), findsOneWidget);
    expect(
      tester
          .widget<Tooltip>(
            find.ancestor(
              of: find.text('已观察到规则命中'),
              matching: find.byType(Tooltip),
            ),
          )
          .message,
      contains('即使已转发也可能显示本机 IP'),
    );
    await tester.tap(find.text('检查规则生效'));
    await tester.pumpAndSettle();
    expect(find.text('命中：域名后缀 · example.com'), findsOneWidget);
    await tester.enterText(
      find.byKey(const ValueKey('connection-search')),
      'no-match',
    );
    await tester.pumpAndSettle();
    expect(find.text('example.com:443'), findsNothing);
    state['running'] = false;
    await show(tester, state);
    expect(find.text('已观察到规则命中'), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'rejection stays distinct from forwarding and rule checks filter',
    (tester) async {
      final state = sample('running')
        ..['records'] = [
          {
            'target': 'blocked.example:443',
            'time': '12:00:00',
            'outlet': 'REJECT',
            'problem': '规则拒绝连接',
            'matchedRule': 'DomainSuffix(blocked.example)',
          },
        ];
      await show(tester, state);
      expect(find.text('已命中拒绝规则'), findsOneWidget);
      expect(find.text('已观察到规则命中'), findsNothing);
      await tester.tap(find.byKey(const ValueKey('nav-2')));
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const ValueKey('connection-tab-logs')));
      await tester.pumpAndSettle();
      expect(find.byKey(const ValueKey('log-search')), findsOneWidget);
      await tester.tap(find.byKey(const ValueKey('nav-0')));
      await tester.pumpAndSettle();
      await tester.ensureVisible(find.text('检查这条规则'));
      await tester.tap(find.text('检查这条规则'));
      await tester.pumpAndSettle();
      expect(
        tester
            .widget<ChoiceChip>(
              find.byKey(const ValueKey('connection-tab-history')),
            )
            .selected,
        isTrue,
      );
      expect(
        tester
            .widget<TextField>(find.byKey(const ValueKey('connection-search')))
            .controller!
            .text,
        state['rules'][0]['target'],
      );
      expect(find.text('已转发'), findsNothing);
      expect(tester.takeException(), isNull);
    },
  );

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
    await tester.tap(find.text('添加规则'));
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
      await tester.tap(find.text('仅拦截/失败'));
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
    'certificate-pending connections collapse and link to verification',
    (tester) async {
      const policy = 'UniVPN · office-user';
      final state = sample('running');
      state.addAll({
        'records': [
          for (var index = 0; index < 20; index++)
            {
              'id': 'pending-$index',
              'time': '10:33:5$index',
              'target': 'tns.feishu.cn:443',
              'outlet': policy,
              'matchedRule': 'DomainSuffix(feishu.cn)',
              'process': 'Feishu.exe',
              'application': 'Feishu.exe',
              'problem': '证书待确认，本次未发起认证',
              'certificatePending': true,
            },
        ],
        'uniVpn': {
          'available': 0,
          'autoImport': false,
          'gateways': [
            {
              'policy': policy,
              'host': 'vpn.example',
              'port': 443,
              'username': 'office-user',
              'connection': {
                'status': 'failed',
                'certificateIssue': 'UntrustedRoot, NameMismatch',
              },
            },
          ],
        },
      });
      var opened = 0;
      await show(
        tester,
        state,
        page: 2,
        command: (name, [arguments = const {}]) async {
          if (name == 'inspectUniVpn') opened++;
          return null;
        },
      );
      await tester.tap(find.byKey(const ValueKey('connection-tab-history')));
      await tester.pumpAndSettle();
      expect(find.text('证书待确认 · 1 个出口'), findsOneWidget);
      expect(find.textContaining('期间有 20 条连接因此未转发'), findsOneWidget);
      expect(find.text('证书待确认 · 1 个出口'), findsOneWidget);
      expect(find.text('证书待确认'), findsNWidgets(20));
      final inspect = find.text('核对网关证书');
      await tester.ensureVisible(inspect);
      await tester.tap(inspect);
      await tester.pumpAndSettle();
      expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
      expect(find.text('检查并核对证书'), findsOneWidget);
      await tester.tap(find.text('检查并核对证书'));
      await tester.pumpAndSettle();
      expect(opened, 1);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets('unauthenticated UniVPN connections collapse and link to auth', (
    tester,
  ) async {
    const policy = 'UniVPN · office-user';
    final state = sample('running');
    state.addAll({
      'records': [
        for (var index = 0; index < 12; index++)
          {
            'id': 'unauth-$index',
            'time': '11:07:22',
            'target': 'mcs-bd.feishu.cn:443',
            'outlet': policy,
            'matchedRule': 'DomainSuffix(feishu.cn)',
            'process': 'Feishu.exe',
            'application': 'Feishu.exe',
            'problem': 'UniVPN 账号未认证，本次未发起连接',
          },
      ],
      'uniVpn': {
        'available': 0,
        'autoImport': false,
        'gateways': [
          {
            'policy': policy,
            'host': 'vpn.example',
            'port': 443,
            'username': 'office-user',
            'connection': {'status': 'disconnected'},
          },
        ],
      },
    });
    var opened = 0;
    await show(
      tester,
      state,
      page: 2,
      command: (name, [arguments = const {}]) async {
        if (name == 'inspectUniVpn') opened++;
        return null;
      },
    );
    await tester.tap(find.byKey(const ValueKey('connection-tab-history')));
    await tester.pumpAndSettle();
    expect(find.text('UniVPN 待认证 · 1 个出口'), findsOneWidget);
    expect(find.textContaining('期间有 12 条连接因此未转发'), findsOneWidget);
    expect(find.text('待认证'), findsNWidgets(12));
    expect(find.textContaining('12 条待认证'), findsOneWidget);
    final auth = find.text('前往认证');
    await tester.ensureVisible(auth);
    await tester.tap(auth);
    await tester.pumpAndSettle();
    expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
    expect(opened, 0);
    expect(tester.takeException(), isNull);
  });

  testWidgets('unrestored rules block edits and offer the recovery action', (
    tester,
  ) async {
    final state = sample('ready')
      ..['canStart'] = false
      ..['rulesRestoreIssue'] = '未能恢复上次保存的规则。请重新打开规则文件后再启动。'
      ..['message'] = '未能恢复上次保存的规则。请重新打开规则文件后再启动。'
      ..['warning'] = true;
    await show(tester, state);
    expect(find.text('规则待恢复'), findsOneWidget);
    expect(find.text(state['rulesRestoreIssue'] as String), findsOneWidget);
    expect(
      tester
          .widget<FilledButton>(find.byKey(const ValueKey('new-rule')))
          .onPressed,
      isNull,
    );
    expect(
      tester
          .widget<TextButton>(find.widgetWithText(TextButton, '重新打开规则'))
          .onPressed,
      isNotNull,
    );
    expect(find.text('启动代理'), findsNothing);
    await tester.tap(find.byKey(const ValueKey('nav-1')));
    await tester.pumpAndSettle();
    expect(find.text(state['rulesRestoreIssue'] as String), findsOneWidget);
    expect(find.text('规则待恢复'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('rule recovery remains visible with Clash and no custom rules', (
    tester,
  ) async {
    final state = sample('ready')
      ..['canStart'] = false
      ..['rules'] = <Json>[]
      ..['rulesRestoreIssue'] = '未能恢复上次保存的规则。'
      ..['profile'] = 'fixture-clash.yaml'
      ..['clash'] = {'ruleCount': 2};
    await show(tester, state, readImportedRules: (_, _) async => []);
    expect(
      tester
          .widget<SegmentedButton<bool>>(
            find.byKey(const ValueKey('rule-source')),
          )
          .selected,
      {true},
    );
    expect(find.text('重新打开规则'), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('nav-1')));
    await tester.pumpAndSettle();
    await tester.tap(find.text('恢复规则'));
    await tester.pumpAndSettle();
    expect(
      tester
          .widget<SegmentedButton<bool>>(
            find.byKey(const ValueKey('rule-source')),
          )
          .selected,
      {false},
    );
    expect(find.text('重新打开规则'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('view all connections clears the query and failure filter', (
    tester,
  ) async {
    await show(tester, sample('running'), page: 2);
    await tester.tap(find.text('仅拦截/失败'));
    await tester.enterText(
      find.byKey(const ValueKey('connection-search')),
      'no-connection-matches-this-query',
    );
    await tester.pumpAndSettle();
    expect(find.text('没有符合筛选的连接'), findsOneWidget);
    await tester.tap(find.text('查看全部连接'));
    await tester.pumpAndSettle();
    final search = tester.widget<TextField>(
      find.byKey(const ValueKey('connection-search')),
    );
    expect(search.controller!.text, isEmpty);
    expect(find.text('example.com:443'), findsOneWidget);
    expect(find.text('private.example:443'), findsWidgets);
    expect(tester.takeException(), isNull);
  });

  testWidgets('live connections and logs preserve the record search', (
    tester,
  ) async {
    final state = sample('running')
      ..['monitoringConnections'] = true
      ..['connectionsIssue'] = null
      ..['activeConnections'] = [
        {
          'id': 'live-1',
          'process': 'curl.exe',
          'network': 'tcp',
          'target': 'live.example:443',
          'outlet': '办公出口',
          'matchedRule': 'DomainSuffix(live.example)',
          'upload': 128,
          'download': 4096,
          'startedAt': '12:00:00',
        },
      ]
      ..['logs'] = [
        {
          'time': '12:01:00',
          'level': 'error',
          'source': 'Mihomo',
          'message': '入口监听失败',
        },
        {
          'time': '12:00:00',
          'level': 'info',
          'source': '工作台',
          'message': '已导入 UniVPN 站点',
        },
      ];
    final messenger =
        TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    final copied = <String>[];
    messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') {
        copied.add((call.arguments as Map)['text'] as String);
      }
      return null;
    });
    addTearDown(
      () => messenger.setMockMethodCallHandler(SystemChannels.platform, null),
    );
    await show(tester, state, page: 2, size: const Size(320, 568));
    final recordSearch = find.byKey(const ValueKey('connection-search'));
    expect(recordSearch, findsOneWidget);
    await tester.enterText(recordSearch, 'example.com');
    await tester.pumpAndSettle();
    expect(find.text('example.com:443'), findsOneWidget);

    Future<void> switchTo(String mode) async {
      final tab = find.byKey(ValueKey('connection-tab-$mode'));
      await tester.ensureVisible(tab);
      await tester.tap(tab);
      await tester.pumpAndSettle();
    }

    await switchTo('live');
    expect(find.text('目标：live.example:443'), findsOneWidget);
    expect(find.text('应用：curl.exe · tcp'), findsOneWidget);
    expect(find.text('实际出口：办公出口'), findsOneWidget);
    expect(find.text('命中规则：域名后缀 · live.example'), findsOneWidget);
    expect(find.text('上传：128 B'), findsOneWidget);
    expect(find.text('下载：4.0 KiB'), findsOneWidget);
    expect(find.text('开始：12:00:00'), findsOneWidget);
    expect(recordSearch, findsNothing);

    state
      ..['connectionsStale'] = true
      ..['monitoringConnections'] = false;
    await show(tester, state, page: 2, size: const Size(320, 568));
    expect(find.text('连接快照（待刷新）'), findsOneWidget);
    expect(find.textContaining('连接快照已过期'), findsOneWidget);
    state
      ..['connectionsStale'] = false
      ..['monitoringConnections'] = true;

    await switchTo('logs');
    expect(find.text('入口监听失败'), findsOneWidget);
    expect(find.text('已导入 UniVPN 站点'), findsOneWidget);
    final logSearch = find.byKey(const ValueKey('log-search'));
    await tester.enterText(logSearch, 'MIHOMO');
    await tester.pumpAndSettle();
    expect(find.text('已导入 UniVPN 站点'), findsNothing);
    final copy = find.text('复制可见日志');
    await tester.ensureVisible(copy);
    await tester.tap(copy);
    await tester.pumpAndSettle();
    expect(copied, ['12:01:00 · error · Mihomo  入口监听失败']);
    await tester.pump(const Duration(seconds: 5));
    await tester.pumpAndSettle();

    await switchTo('history');
    expect(
      tester.widget<TextField>(recordSearch).controller!.text,
      'example.com',
    );
    expect(find.text('example.com:443'), findsOneWidget);
    await switchTo('logs');
    expect(tester.widget<TextField>(logSearch).controller!.text, 'MIHOMO');
    expect(tester.takeException(), isNull);
  });

  testWidgets('empty connections explain scope and only probe on a click', (
    tester,
  ) async {
    final state = sample('running')
      ..['records'] = <Json>[]
      ..['activeConnections'] = <Json>[]
      ..['monitoringConnections'] = false
      ..['connectionsIssue'] = '暂时无法读取代理核心的连接';
    final actions = <Json>[];
    await show(
      tester,
      state,
      page: 2,
      size: const Size(320, 568),
      command: (name, [args = const {}]) async {
        actions.add({'command': name, ...args});
        return null;
      },
    );
    expect(find.text('尚无连接记录'), findsOneWidget);
    expect(find.textContaining('显示 RoutingStudio 接管的连接与实际出口'), findsOneWidget);
    await tester.tap(find.byKey(const ValueKey('connection-tab-live')));
    await tester.pumpAndSettle();
    expect(find.text('暂时无法读取代理核心的连接'), findsOneWidget);
    expect(find.textContaining('Cloudflare trace'), findsOneWidget);
    expect(actions, isEmpty);
    final check = find.text('检测入口连接');
    await tester.ensureVisible(check);
    await tester.tap(check);
    await tester.pumpAndSettle();
    expect(actions, [
      {'command': 'checkExit', 'value': null},
    ]);
    expect(find.text('默认入口'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('running rule edits can be applied from another page', (
    tester,
  ) async {
    final state = sample('running');
    final actions = <String>[];
    Future<String?> command(String name, [Json args = const {}]) async {
      actions.add(name);
      if (name == 'setRule') {
        expect(args['index'], 0);
        expect(args['rule']['target'], 'changed.example');
        state
          ..['dirty'] = true
          ..['pendingChanges'] = true;
      } else if (name == 'apply') {
        state
          ..['dirty'] = false
          ..['pendingChanges'] = false;
      }
      return null;
    }

    await show(tester, state, command: command);
    expect(find.byKey(const ValueKey('apply-changes')), findsNothing);
    expect(
      tester
          .widget<OutlinedButton>(
            find.byKey(const ValueKey('choose-application')),
          )
          .onPressed,
      isNotNull,
    );
    expect(
      tester
          .widget<TextButton>(find.widgetWithText(TextButton, '打开规则'))
          .onPressed,
      isNotNull,
    );
    final edit = find.text('编辑规则');
    await tester.ensureVisible(edit);
    await tester.tap(edit);
    await tester.pumpAndSettle();
    await tester.enterText(
      find.byKey(const ValueKey('target')),
      'changed.example',
    );
    await tester.tap(find.text('保存修改'));
    await tester.pumpAndSettle();
    expect(actions, ['setRule']);
    expect(find.text('保存并应用'), findsOneWidget);

    await tester.tap(find.byKey(const ValueKey('nav-2')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('apply-changes')));
    await tester.pumpAndSettle();
    expect(actions, ['setRule', 'apply']);
    await show(tester, state, page: 2, command: command);
    expect(find.byKey(const ValueKey('apply-changes')), findsNothing);
    expect(find.text('停止代理'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'application diagnosis distinguishes local proxy hops from rule success',
    (tester) async {
      final state = sample('running')
        ..['rules'] = [
          {'kind': 0, 'target': 'Feishu.exe', 'port': '', 'policy': '办公出口'},
        ]
        ..['applicationRouteDiagnosis'] = {
          'application': 'Feishu.exe',
          'policy': '办公出口',
          'checkedAt': '14:01:05',
          'running': true,
          'captureActive': true,
          'pendingChanges': false,
          'connectionsFresh': true,
          'activeConnections': 0,
          'selectedOutletConnections': 0,
          'observedOutlets': <String>[],
          'localHops': [
            {
              'endpoint': '127.0.0.1:7897',
              'process': 'verge-mihomo.exe',
              'connections': 2,
              'managed': false,
            },
          ],
          'issue': null,
        };
      final commands = <Json>[];
      await show(
        tester,
        state,
        command: (command, [args = const {}]) async {
          commands.add({'command': command, ...args});
          return null;
        },
      );
      expect(find.textContaining('不能确认出口已生效'), findsOneWidget);
      expect(find.textContaining('检测到其他本机连接'), findsOneWidget);
      expect(find.textContaining('127.0.0.1:7897'), findsNothing);
      expect(find.text('复制应用入口'), findsNothing);
      final check = find.text('检查这条规则');
      await tester.ensureVisible(check);
      await tester.tap(check);
      await tester.pumpAndSettle();
      expect(commands, [
        {'command': 'diagnoseApplicationRoute', 'index': 0},
      ]);
      await preview(tester, '15-application-route-diagnosis');
      expect(tester.takeException(), isNull);

      final diagnosis = state['applicationRouteDiagnosis'] as Json;
      diagnosis['running'] = false;
      await show(tester, state);
      expect(find.textContaining('代理未运行，已保存的规则'), findsOneWidget);
      diagnosis
        ..['running'] = true
        ..['pendingChanges'] = true;
      await show(tester, state);
      expect(find.textContaining('规则有待应用变更'), findsOneWidget);
      diagnosis
        ..['pendingChanges'] = false
        ..['enabled'] = false;
      await show(tester, state);
      expect(find.textContaining('规则已停用；已有连接'), findsOneWidget);
    },
  );

  testWidgets(
    'application search includes actual process and parent application',
    (tester) async {
      final state = sample('running')
        ..['records'] = [
          {
            'target': 'old-direct.example:443',
            'time': '12:00:00',
            'outlet': 'DIRECT',
            'matchedRule': 'Match',
            'problem': null,
            'process': 'OfficeClient.exe',
          },
          {
            'target': 'shared-target.example:443',
            'time': '12:00:01',
            'outlet': '办公出口',
            'matchedRule': 'Match',
            'problem': null,
            'process': 'middle.exe',
            'application': 'meeting-client.exe',
            'processAncestors': ['meeting-client.exe', 'launcher.exe'],
          },
        ];
      await show(tester, state, page: 2);
      final search = find.byKey(const ValueKey('connection-search'));
      await tester.enterText(search, 'officeclient.exe');
      await tester.pumpAndSettle();
      expect(find.text('old-direct.example:443'), findsOneWidget);
      expect(find.text('shared-target.example:443'), findsNothing);
      await tester.enterText(search, 'meeting-client.exe');
      await tester.pumpAndSettle();
      expect(find.text('shared-target.example:443'), findsOneWidget);
      expect(find.text('应用：meeting-client.exe'), findsOneWidget);
      expect(find.text('old-direct.example:443'), findsNothing);
      await tester.enterText(search, 'launcher.exe');
      await tester.pumpAndSettle();
      expect(find.text('shared-target.example:443'), findsOneWidget);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets(
    'system capture keeps one proxy control without per application setup',
    (tester) async {
      Json diagnosis(
        String app,
        int index, {
        bool running = true,
        bool pending = false,
        bool enabled = true,
        int port = 51000,
      }) => {
        'application': app,
        'policy': '办公出口',
        'checkedAt': '14:01:05',
        'index': index,
        'enabled': enabled,
        'running': running,
        'captureMode': 'tun',
        'captureActive': true,
        'pendingChanges': pending,
        'connectionsFresh': true,
        'activeConnections': 0,
        'selectedOutletConnections': 0,
        'observedOutlets': <String>[],
        'activePort': port,
        'localHops': <Json>[],
        'issue': null,
      };
      final state = sample('running')
        ..['rules'] = [
          for (final app in [
            'OfficeClient.exe',
            'meeting-client.exe',
            'browser.exe',
          ])
            {'kind': 0, 'target': app, 'port': '', 'policy': '办公出口'},
        ]
        ..['applicationRoutes'] = [
          diagnosis('OfficeClient.exe', 0)
            ..['localHops'] = [
              {
                'endpoint': '127.0.0.1:7897',
                'process': 'local-middle.exe',
                'connections': 1,
                'managed': false,
              },
            ],
          diagnosis('meeting-client.exe', 1, pending: true),
          diagnosis('browser.exe', 2, enabled: false, port: 0),
        ];
      (state['capture'] as Json)
        ..['mode'] = 'tun'
        ..['active'] = true;
      await show(tester, state);
      expect(find.text('应用接入检查'), findsNothing);
      expect(find.text('复制应用入口'), findsNothing);
      expect(find.text('复制默认代理地址'), findsNothing);
      expect(find.text('系统分流中'), findsOneWidget);
      expect(find.text('停止代理'), findsOneWidget);
      expect(find.byKey(const ValueKey('choose-application')), findsOneWidget);
      await preview(tester, '16-all-application-routes');
      await tester.tap(find.byKey(const ValueKey('nav-2')));
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const ValueKey('connection-tab-live')));
      await tester.pumpAndSettle();
      expect(find.textContaining('将本机代理地址填入目标应用'), findsNothing);
      expect(find.textContaining('按已保存的规则选择出口'), findsOneWidget);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets(
    'child connections show one application with optional process details',
    (tester) async {
      final state = sample('running')
        ..['activeConnections'] = [
          for (final process in ['renderer.exe', 'network-service.exe'])
            {
              'id': process,
              'target': 'office.example:443',
              'application': 'OfficeClient.exe',
              'process': process,
              'network': 'tcp',
              'outlet': '办公出口',
              'matchedRule': 'ProcessName(OfficeClient.exe)',
              'upload': 32,
              'download': 64,
              'startedAt': '14:02:00',
            },
        ];
      (state['capture'] as Json)
        ..['mode'] = 'tun'
        ..['active'] = true;
      await show(tester, state, page: 2);
      await tester.tap(find.byKey(const ValueKey('connection-tab-live')));
      await tester.pumpAndSettle();
      expect(find.text('应用：OfficeClient.exe · tcp'), findsNWidgets(2));
      expect(find.text('应用入口：OfficeClient.exe'), findsNothing);
      expect(find.text('来源进程：renderer.exe'), findsNothing);
      await tester.tap(find.text('进程详情').first);
      await tester.pumpAndSettle();
      expect(find.text('来源进程：renderer.exe'), findsOneWidget);
      await preview(tester, '17-unified-application');
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets('running Clash import waits for apply without an external core', (
    tester,
  ) async {
    final state = sample('running')
      ..['clashImportPreview'] = {'rules': 1, 'outlets': 1};
    final actions = <String>[];
    await show(
      tester,
      state,
      page: 3,
      command: (name, [args = const {}]) async {
        actions.add(name);
        if (name == 'confirmClashImport') {
          state
            ..['clashImportPreview'] = null
            ..['pendingChanges'] = true;
        }
        return null;
      },
    );
    expect(
      tester
          .widget<OutlinedButton>(find.widgetWithText(OutlinedButton, '手动选文件'))
          .onPressed,
      isNotNull,
    );
    expect(find.text('选择核心'), findsNothing);
    expect(find.text('分流与接入'), findsOneWidget);
    expect(find.text('本地入口已运行'), findsOneWidget);
    expect(find.text('系统分流中'), findsNothing);
    await tester.ensureVisible(find.text('确认导入'));
    await tester.tap(find.text('确认导入'));
    await tester.pumpAndSettle();
    expect(actions, ['confirmClashImport']);
    expect(find.text('分流规则'), findsOneWidget);
    expect(find.text('保存并应用'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('policy groups keep DIRECT and apply changes while running', (
    tester,
  ) async {
    const groupName = '一个用于检查窄屏截断和完整提示的超长策略组名称';
    const outlet = '一个用于检查窄屏菜单宽度的非常长的备用代理出口名称';
    final group = <String, dynamic>{
      'name': groupName,
      'options': ['DIRECT', outlet],
      'selected': 'DIRECT',
    };
    final state = sample('running')
      ..['policyGroups'] = <Json>[
        group,
        {
          'name': '办公策略',
          'options': ['DIRECT', '办公出口'],
          'selected': '办公出口',
        },
      ];
    final actions = <Json>[];
    await show(
      tester,
      state,
      page: 3,
      size: const Size(320, 568),
      command: (name, [args = const {}]) async {
        actions.add({'command': name, ...args});
        if (name == 'setPolicySelection') {
          group['selected'] = args['policy'];
          state['policySelectionDirty'] = true;
        } else if (name == 'apply') {
          state['policySelectionDirty'] = false;
          if (actions.length == 2) {
            state['pendingChanges'] = true;
            return '新配置校验失败，原代理继续运行。';
          }
          state['pendingChanges'] = false;
        }
        return null;
      },
    );
    final choice = find.byKey(const ValueKey('policy-group-$groupName'));
    String? selected() => tester.widget<DropdownButton<String>>(choice).value;
    expect(selected(), 'DIRECT');
    expect(find.text('直连·使用本机出口'), findsWidgets);
    expect(find.byTooltip(groupName), findsOneWidget);
    expect(find.byKey(const ValueKey('policy-group-办公策略')), findsOneWidget);
    expect(actions, isEmpty);

    await tester.ensureVisible(choice);
    await tester.tap(choice);
    await tester.pumpAndSettle();
    await tester.tap(find.text(outlet).last);
    await tester.pumpAndSettle();
    expect(selected(), outlet);
    expect(find.byTooltip(outlet), findsWidgets);
    final apply = find.byKey(const ValueKey('apply-changes'));
    expect(apply, findsOneWidget);
    expect(find.text('待应用选择'), findsOneWidget);
    await tester.tap(apply);
    await tester.pumpAndSettle();
    expect(find.text('待应用选择'), findsOneWidget);
    expect(apply, findsOneWidget);
    await tester.tap(apply);
    await tester.pumpAndSettle();
    expect(actions, [
      {'command': 'setPolicySelection', 'group': groupName, 'policy': outlet},
      {'command': 'apply'},
      {'command': 'apply'},
    ]);
    expect(find.text('停止代理'), findsOneWidget);
    expect(apply, findsNothing);
    expect(find.text('待应用选择'), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('policy groups show defaults and save stopped selections', (
    tester,
  ) async {
    final defaultGroup = <String, dynamic>{
      'name': '办公策略',
      'options': ['办公出口', 'DIRECT'],
      'selected': null,
    };
    final state = sample('ready')
      ..['policyGroups'] = <Json>[
        defaultGroup,
        {'name': '订阅策略', 'options': <String>[], 'selected': null},
      ];
    final actions = <Json>[];
    await show(
      tester,
      state,
      page: 3,
      command: (name, [args = const {}]) async {
        actions.add({'command': name, ...args});
        if (name == 'setPolicySelection') {
          defaultGroup['selected'] = args['policy'];
          state['policySelectionDirty'] = true;
        } else if (name == 'saveRules') {
          state['policySelectionDirty'] = false;
        }
        return null;
      },
    );

    final choice = find.byKey(const ValueKey('policy-group-办公策略'));
    final empty = find.byKey(const ValueKey('policy-group-订阅策略'));
    final save = find.byKey(const ValueKey('save-policy-selection'));
    expect(tester.widget<DropdownButton<String>>(choice).value, isNull);
    expect(find.text('默认：首项（办公出口）'), findsOneWidget);
    expect(find.text('请先校验配置以加载出口'), findsOneWidget);
    expect(tester.widget<DropdownButton<String>>(empty).onChanged, isNull);
    expect(actions, isEmpty);
    expect(save, findsNothing);

    await tester.ensureVisible(choice);
    await tester.tap(choice);
    await tester.pumpAndSettle();
    await tester.tap(find.text('直连·使用本机出口').last);
    await tester.pumpAndSettle();
    expect(find.text('待保存选择'), findsOneWidget);
    expect(find.byKey(const ValueKey('apply-changes')), findsNothing);
    await tester.ensureVisible(save);
    await tester.tap(save);
    await tester.pumpAndSettle();
    expect(actions, [
      {'command': 'setPolicySelection', 'group': '办公策略', 'policy': 'DIRECT'},
      {'command': 'saveRules'},
    ]);
    expect(find.text('待保存选择'), findsNothing);
    expect(save, findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('pending ports only copy and probe active listeners', (
    tester,
  ) async {
    final state = sample('running')..['pendingChanges'] = true;
    final addresses = (state['addresses'] as List).cast<Json>();
    final defaultAddress = addresses.firstWhere((row) => row['key'] == null);
    final activePort = defaultAddress['activePort'] as int;
    final pendingPort = activePort == 61234 ? 61235 : 61234;
    defaultAddress['port'] = pendingPort;
    addresses.add({'key': 'pending.exe', 'port': 0, 'activePort': 0});
    final copied = <String>[];
    final messenger =
        TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') {
        copied.add((call.arguments as Map)['text'] as String);
      }
      return null;
    });
    addTearDown(
      () => messenger.setMockMethodCallHandler(SystemChannels.platform, null),
    );
    final actions = <Json>[];
    await show(
      tester,
      state,
      page: 1,
      size: const Size(320, 568),
      command: (name, [args = const {}]) async {
        actions.add({'command': name, ...args});
        return null;
      },
    );
    expect(find.text('127.0.0.1:$activePort'), findsOneWidget);
    expect(find.text('待应用端口：$pendingPort'), findsOneWidget);
    expect(find.text('入口尚未生效'), findsOneWidget);
    expect(find.text('待应用端口：自动分配'), findsOneWidget);
    expect(find.byKey(const ValueKey('check-exit-pending.exe')), findsNothing);
    final copy = find.text('复制地址').first;
    await tester.ensureVisible(copy);
    await tester.tap(copy);
    await tester.pumpAndSettle();
    expect(copied, ['127.0.0.1:$activePort']);
    await tester.pump(const Duration(seconds: 5));
    await tester.pumpAndSettle();

    final port = find.byTooltip('更改端口').first;
    await tester.ensureVisible(port);
    await tester.tap(port);
    await tester.pumpAndSettle();
    expect(
      tester.widget<TextField>(find.byType(TextField)).controller!.text,
      '$pendingPort',
    );
    await tester.enterText(find.byType(TextField), '61236');
    await tester.tap(find.text('保存端口'));
    await tester.pumpAndSettle();
    expect(actions, [
      {'command': 'setPort', 'value': null, 'port': 61236},
    ]);

    await tester.tap(find.text('规则'));
    await tester.pumpAndSettle();
    final copyDefault = find.text('复制默认代理地址');
    await tester.ensureVisible(copyDefault);
    await tester.tap(copyDefault);
    await tester.pumpAndSettle();
    expect(copied, List.filled(2, '127.0.0.1:$activePort'));
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'exit probe sends the entry and shows progress and IP comparison',
    (tester) async {
      final state = sample('running');
      final actions = <Json>[];
      Future<void> showAddresses() => show(
        tester,
        state,
        page: 1,
        size: const Size(320, 568),
        command: (name, [args = const {}]) async {
          actions.add({'command': name, ...args});
          return null;
        },
      );

      await showAddresses();
      expect(find.text('本地入口已运行'), findsOneWidget);
      expect(find.textContaining('api.ipify.org'), findsNothing);
      await tester.tap(find.text('出口检测与第三方服务'));
      await tester.pumpAndSettle();
      expect(find.textContaining('api.ipify.org'), findsOneWidget);
      expect(find.textContaining('实际使用的规则和出口可在「连接」核对'), findsOneWidget);
      expect(find.textContaining('DIRECT（直连）'), findsOneWidget);
      await tester.tap(find.text('出口检测与第三方服务'));
      await tester.pumpAndSettle();
      final defaultCheck = find.byKey(const ValueKey('check-exit-default'));
      final appCheck = find.byKey(const ValueKey('check-exit-mstsc.exe'));
      for (final button in [defaultCheck, appCheck]) {
        await tester.ensureVisible(button);
        await tester.tap(button);
        await tester.pumpAndSettle();
      }
      expect(actions, [
        {'command': 'checkExit', 'value': null},
        {'command': 'checkExit', 'value': 'mstsc.exe'},
      ]);

      state['checkingExit'] = true;
      await showAddresses();
      expect(find.text('正在检测出口 IP…'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(defaultCheck).onPressed, isNull);
      expect(tester.widget<OutlinedButton>(appCheck).onPressed, isNull);

      final result = <String, dynamic>{
        'entry': 'mstsc.exe',
        'proxyIp': '2001:db8::1',
        'localIp': '2001:db8::1',
        'error': null,
        'checkedAt': '12:00:00',
      };
      state
        ..['checkingExit'] = false
        ..['exitCheck'] = result;
      await showAddresses();
      expect(find.text('正在检测出口 IP…'), findsNothing);
      expect(find.text('最近检测 · mstsc.exe'), findsOneWidget);
      expect(find.text('所选入口的出口 IP：2001:db8::1'), findsOneWidget);
      expect(find.text('本机公网 IP：2001:db8::1'), findsOneWidget);
      expect(find.text('入口 IP 与本机 IP 相同。'), findsOneWidget);
      expect(find.text('检测时间：12:00:00'), findsOneWidget);

      result
        ..['proxyIp'] = null
        ..['error'] = '代理入口：检测超时或已取消';
      await showAddresses();
      expect(find.text('所选入口的出口 IP：未取得'), findsOneWidget);
      expect(find.text('本机公网 IP：2001:db8::1'), findsOneWidget);
      expect(find.text('代理入口：检测超时或已取消'), findsOneWidget);
      expect(find.text('入口 IP 与本机 IP 相同。'), findsNothing);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets('local network can be checked before a proxy is configured', (
    tester,
  ) async {
    final state = sample('empty')
      ..['network'] = {
        'localAddresses': [
          {'name': '测试接口', 'address': '192.0.2.10'},
        ],
        'issue': null,
      };
    final actions = <String>[];
    Future<void> render() => show(
      tester,
      state,
      page: 1,
      size: const Size(320, 640),
      command: (name, [args = const {}]) async {
        actions.add(name);
        return null;
      },
    );
    await render();
    expect(find.text('测试接口：192.0.2.10'), findsOneWidget);
    expect(actions, isEmpty);
    final check = find.byKey(const ValueKey('check-local-network'));
    await tester.ensureVisible(check);
    await tester.tap(check);
    await tester.pumpAndSettle();
    expect(actions, ['checkNetwork']);
    state['checkingExit'] = true;
    await render();
    expect(tester.widget<OutlinedButton>(check).onPressed, isNull);
    state
      ..['checkingExit'] = false
      ..['exitCheck'] = {
        'entry': '本机网络',
        'proxyIp': null,
        'localIp': '203.0.113.10',
        'proxySource': null,
        'localSource': 'https://www.cloudflare.com/cdn-cgi/trace',
        'error': null,
        'checkedAt': '12:00:00',
      };
    await render();
    expect(find.text('本机公网 IP：203.0.113.10'), findsOneWidget);
    expect(
      find.textContaining('本机检测来源：https://www.cloudflare.com/'),
      findsOneWidget,
    );
    expect(find.textContaining('所选入口的出口 IP：'), findsNothing);
    expect(tester.takeException(), isNull);
  });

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

  testWidgets('all compact pages reflow at large text scale', (tester) async {
    tester.platformDispatcher.textScaleFactorTestValue = 1.6;
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    await show(tester, sample('ready'), size: const Size(320, 720));
    final navigation = find.byType(NavigationBar);
    for (final label in ['规则', '代理地址', '连接', '配置']) {
      await tester.tap(
        find.descendant(of: navigation, matching: find.text(label)),
      );
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull, reason: label);
    }
    final status = tester.renderObject<RenderParagraph>(find.text('代理已停止'));
    expect(status.didExceedMaxLines, isFalse);
    expect(tester.getSize(find.text('管理配置、出口和流量接入。')).width, greaterThan(250));
    await preview(tester, '09-large-text-configuration');
  });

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
    await tester.ensureVisible(find.byKey(const ValueKey('rule-2')));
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
    await tester.tap(find.text('保存修改'));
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
    await tester.ensureVisible(find.byKey(const ValueKey('rule-2')));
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

  testWidgets('a prepared Clash profile exposes only preview actions', (
    tester,
  ) async {
    final actions = <String>[];
    final state = sample('empty')
      ..['clashImportPreview'] = {'outlets': 2, 'rules': 3, 'issue': null};
    await show(
      tester,
      state,
      page: 3,
      size: const Size(320, 568),
      command: (name, [args = const {}]) async {
        actions.add(name);
        return null;
      },
    );
    expect(find.text('2 个代理出口 · 3 条规则'), findsOneWidget);
    expect(actions, isEmpty);
    await tester.ensureVisible(find.text('取消预览'));
    await tester.tap(find.text('取消预览'));
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('确认导入'));
    await tester.tap(find.text('确认导入'));
    await tester.pumpAndSettle();
    expect(actions, ['discardClashImport', 'confirmClashImport']);
  });

  testWidgets(
    'UniVPN import opens saved sites and can fill or clear a username',
    (tester) async {
      final uniVpn = <String, dynamic>{
        'found': true,
        'available': 1,
        'incomplete': false,
        'saveFailed': false,
        'autoImport': false,
        'gateways': <Json>[],
      };
      final gateway = <String, dynamic>{
        'host': 'vpn.example.com',
        'port': 443,
        'username': null,
      };
      final state = sample('empty')..['uniVpn'] = uniVpn;
      final actions = <Json>[];
      final copied = <String>[];
      final messenger =
          TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
      messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
        if (call.method == 'Clipboard.setData') {
          copied.add((call.arguments as Map)['text'] as String);
        }
        return null;
      });
      addTearDown(
        () => messenger.setMockMethodCallHandler(SystemChannels.platform, null),
      );
      await show(
        tester,
        state,
        page: 3,
        size: const Size(320, 568),
        command: (name, [args = const {}]) async {
          actions.add({'command': name, ...args});
          if (name == 'importUniVpn') {
            uniVpn['gateways'] = [gateway];
          } else if (name == 'setUniVpnUsername') {
            final username = args['username'] as String;
            gateway['username'] = username.isEmpty ? null : username;
          } else if (name == 'setUniVpnAutoImport') {
            uniVpn['autoImport'] = args['enabled'];
          }
          return null;
        },
      );
      expect(actions, isEmpty);
      expect(find.text('已保存 0 个站点'), findsOneWidget);
      expect(find.text('检测到 1 个可导入的网关'), findsOneWidget);
      final import = find.byKey(const ValueKey('import-univpn'));
      await tester.ensureVisible(import);
      await tester.tap(import);
      await tester.pumpAndSettle();
      expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
      final savedSites = find.byType(AlertDialog);
      expect(
        find.descendant(of: savedSites, matching: find.text('网关未连接')),
        findsOneWidget,
      );
      expect(
        find.text('网关：vpn.example.com', findRichText: true),
        findsOneWidget,
      );
      expect(find.text('端口：443', findRichText: true), findsOneWidget);
      expect(find.text('用户名：未填写', findRichText: true), findsOneWidget);
      expect(find.byTooltip('复制用户名'), findsNothing);

      Future<void> setUsername(String value) async {
        final edit = find.byKey(const ValueKey('edit-univpn-0'));
        await tester.ensureVisible(edit);
        await tester.tap(edit);
        await tester.pumpAndSettle();
        await tester.enterText(
          find.byKey(const ValueKey('univpn-username')),
          value,
        );
        final save = find.text('保存用户名');
        await tester.ensureVisible(save);
        await tester.tap(save);
        await tester.pumpAndSettle();
      }

      await setUsername('fixture-user');
      expect(find.text('编辑用户名'), findsOneWidget);
      expect(find.text('用户名：fixture-user', findRichText: true), findsOneWidget);
      final copy = find.byTooltip('复制用户名');
      await tester.ensureVisible(copy);
      await tester.tap(copy);
      await tester.pumpAndSettle();
      expect(copied, ['fixture-user']);
      await setUsername('');
      expect(find.text('用户名：未填写', findRichText: true), findsOneWidget);
      await tester.tap(find.text('关闭'));
      await tester.pumpAndSettle();
      expect(find.text('已保存 1 个站点'), findsOneWidget);
      final view = find.byKey(const ValueKey('view-univpn'));
      await tester.ensureVisible(view);
      expect(
        tester.getTopLeft(view).dy,
        lessThan(tester.getTopLeft(find.text('分流与接入')).dy),
      );
      await tester.tap(view);
      await tester.pumpAndSettle();
      expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
      await tester.tap(find.text('关闭'));
      await tester.pumpAndSettle();
      await tester.pump(const Duration(seconds: 5));
      await tester.pumpAndSettle();
      final auto = find.byKey(const ValueKey('auto-import-univpn'));
      await tester.ensureVisible(auto);
      await tester.tap(auto);
      await tester.pumpAndSettle();
      expect(actions, [
        {'command': 'importUniVpn'},
        {
          'command': 'setUniVpnUsername',
          'index': 0,
          'username': 'fixture-user',
        },
        {'command': 'setUniVpnUsername', 'index': 0, 'username': ''},
        {'command': 'setUniVpnAutoImport', 'enabled': true},
      ]);
      expect(tester.takeException(), isNull);
    },
  );

  testWidgets('validation success is brief and does not replay on polling', (
    tester,
  ) async {
    final ready = sample('ready')..['validated'] = true;
    final checking = {
      ...ready,
      'validated': false,
      'busy': true,
      'status': '正在校验',
    };
    await show(
      tester,
      ready,
      page: 3,
      command: (name, [args = const {}]) async {
        expect(name, 'validate');
        ready
          ..clear()
          ..addAll(checking);
        return null;
      },
    );
    expect(find.text('配置校验通过。'), findsNothing);
    await tester.tap(find.text('校验配置'));
    await tester.pumpAndSettle();
    expect(find.text('正在校验'), findsOneWidget);
    expect(find.text('配置校验通过。'), findsNothing);

    final validated = {...checking, 'busy': false, 'validated': true};
    await show(tester, validated, page: 3);
    expect(find.widgetWithText(SnackBar, '配置校验通过。'), findsOneWidget);
    await tester.pump(const Duration(seconds: 3));
    await tester.pumpAndSettle();
    await show(tester, {...validated}, page: 3);
    expect(find.text('配置校验通过。'), findsNothing);
  });

  testWidgets(
    'profile blocker stays next to the profile and remains visible elsewhere',
    (tester) async {
      const problem = '配置无法启动：出口类型不受支持。';
      final invalid = sample('ready')
        ..addAll({
          'issue': problem,
          'warning': true,
          'message': problem,
          'canStart': false,
        });
      await show(tester, invalid, page: 3);
      expect(find.text(problem), findsOneWidget);
      expect(find.text('配置待修复'), findsOneWidget);
      expect(
        tester
            .widget<OutlinedButton>(find.widgetWithText(OutlinedButton, '校验配置'))
            .onPressed,
        isNull,
      );
      await tester.tap(find.byKey(const ValueKey('nav-1')));
      await tester.pumpAndSettle();
      expect(find.text(problem), findsOneWidget);
      expect(find.text('启动代理'), findsNothing);
      expect(find.byType(SnackBar), findsNothing);
    },
  );

  testWidgets(
    'startup failure stays visible when the same snapshot is polled',
    (tester) async {
      const problem = '系统接入自检失败，未启动代理。';
      final state = sample('ready');
      await show(
        tester,
        state,
        command: (name, [args = const {}]) async {
          expect(name, 'start');
          state.addAll({'warning': true, 'message': problem});
          return problem;
        },
      );
      await tester.tap(find.byKey(const ValueKey('runtime')));
      await tester.pumpAndSettle();
      expect(find.text(problem), findsOneWidget);
      await show(tester, {...state});
      await tester.pump(const Duration(seconds: 3));
      expect(find.text(problem), findsOneWidget);
      expect(find.byType(SnackBar), findsNothing);
    },
  );

  testWidgets('系统分流引导与恢复失败状态分别展示', (tester) async {
    final state = sample('ready')
      ..['capture'] = {'mode': 'tun', 'active': false};
    await show(tester, state);
    expect(find.textContaining('启动系统分流 → 在目标应用访问'), findsNothing);
    await tester.tap(find.text('如何检查规则生效'));
    await tester.pumpAndSettle();
    expect(find.textContaining('启动系统分流 → 在目标应用访问'), findsOneWidget);
    expect(find.textContaining('在应用中填入代理地址'), findsNothing);

    state
      ..['running'] = true
      ..['capture'] = {'mode': 'tun', 'active': true}
      ..['records'] = [];
    await show(tester, state);
    expect(find.text('系统分流中'), findsOneWidget);
    expect(find.text('等待应用流量'), findsOneWidget);
    expect(find.text('复制默认代理地址'), findsNothing);
    await preview(tester, '10-system-routing-feedback');

    state
      ..['running'] = false
      ..['recoveryIssue'] = '网络恢复未确认 · TUN 网卡、路由及 DNS [timeout]。请点击「重试恢复」。'
      ..['message'] = '网络恢复未确认 · TUN 网卡、路由及 DNS [timeout]。请点击「重试恢复」。'
      ..['canRetryRecovery'] = true
      ..['warning'] = true
      ..['canStart'] = false;
    await show(tester, state);
    expect(find.text('网络恢复待确认'), findsOneWidget);
    expect(find.textContaining('网络恢复未确认'), findsOneWidget);
    expect(find.byKey(const ValueKey('runtime')), findsNothing);
    expect(
      tester
          .widget<FilledButton>(find.widgetWithText(FilledButton, '重试恢复'))
          .onPressed,
      isNotNull,
    );
    expect(find.byType(SnackBar), findsNothing);
    expect(tester.takeException(), isNull);
    await preview(tester, '11-recovery-status');
  });
}
