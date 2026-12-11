import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/studio.dart';

Future<void> _openStudio(
  WidgetTester tester,
  Json snapshot, {
  StudioCommand? command,
  Future<Json> Function(String, int)? readTrace,
}) async {
  tester.view.devicePixelRatio = 1;
  tester.view.physicalSize = const Size(420, 650);
  addTearDown(tester.view.resetDevicePixelRatio);
  addTearDown(tester.view.resetPhysicalSize);
  await tester.pumpWidget(
    MaterialApp(
      theme: studioTheme(),
      home: Studio(
        page: 2,
        onNavigate: (_) {},
        snapshot: snapshot,
        working: false,
        command: command ?? (_, [params = const {}]) async => null,
        readTrace: readTrace,
      ),
    ),
  );
  await tester.pumpAndSettle();
}

Future<void> _tap(WidgetTester tester, Finder finder) async {
  await tester.ensureVisible(finder);
  await tester.pumpAndSettle();
  await tester.tap(finder);
  await tester.pumpAndSettle();
}

void main() {
  testWidgets('日志分级与搜索叠加，切换标签后按同一条件复制', (tester) async {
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

    await _openStudio(tester, {
      'logs': [
        for (final (level, source, message) in [
          ('info', 'TUN', '入口就绪'),
          ('warning', 'TUN', '过滤器待重试'),
          ('warn', '工作区', '旧版级别'),
          ('error', 'TUN', '入口出错'),
        ])
          {
            'level': level,
            'source': source,
            'message': message,
            'time': '12:00',
          },
      ],
    });
    final logs = find.byKey(const ValueKey('connection-tab-logs'));
    final warning = find.byKey(const ValueKey('log-level-warning'));
    final search = find.byKey(const ValueKey('log-search'));
    await _tap(tester, logs);
    expect(find.text('显示 4 / 4 条'), findsOneWidget);
    await _tap(tester, warning);
    expect(find.text('过滤器待重试'), findsOneWidget);
    expect(find.text('旧版级别'), findsOneWidget);
    expect(find.text('入口就绪'), findsNothing);
    expect(find.text('入口出错'), findsNothing);

    await tester.enterText(search, 'tUn');
    await tester.pumpAndSettle();
    expect(find.text('显示 1 / 4 条'), findsOneWidget);
    expect(find.text('旧版级别'), findsNothing);
    await _tap(tester, find.byKey(const ValueKey('connection-tab-history')));
    await _tap(tester, logs);
    expect(tester.widget<ChoiceChip>(warning).selected, isTrue);
    expect(tester.widget<TextField>(search).controller!.text, 'tUn');
    await _tap(tester, find.text('复制可见日志'));
    expect(copied, ['12:00 · warning · TUN  过滤器待重试']);

    await _tap(tester, find.byKey(const ValueKey('log-level-error')));
    expect(find.text('入口出错'), findsOneWidget);
    expect(find.text('过滤器待重试'), findsNothing);
    await _tap(tester, find.byKey(const ValueKey('log-level-info')));
    expect(find.text('入口就绪'), findsOneWidget);
    expect(find.text('入口出错'), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('报文只在手动开启后出现，按游标区分真实包头与流字节', (tester) async {
    const flowId = '1234567890abcdef1234567890abcdef';
    final commands = <String>[];
    final cursors = <int>[];
    var recording = false;
    var received = false;
    await _openStudio(
      tester,
      {
        'running': true,
        'monitoringConnections': true,
        'activeConnections': [
          {
            'id': flowId,
            'target': '192.0.2.1:443',
            'network': 'tcp',
            'outlet': 'DIRECT',
            'upload': 0,
            'download': 0,
            'startedAt': '12:00:00',
          },
        ],
      },
      readTrace: (id, after) async {
        expect(id, flowId);
        cursors.add(after);
        return {
          'recording': recording,
          'ended': false,
          'dropped': received ? 2 : 0,
          'nextAfter': !received ? after : (after == 0 ? 12 : 23),
          'hasMore': received && after == 0,
          'items': [
            if (received && after == 0)
              {
                'sequence': 12,
                'direction': 'outbound',
                'time': '2026-12-08T12:00:00.000Z',
                'kind': 'stream',
                'length': 10,
                'capturedLength': 6,
                'truncated': true,
                'content': 'encrypted',
                'hex': '1603030001FF',
                'text': null,
                'headers': null,
              },
            if (received && after == 12)
              {
                'sequence': 23,
                'direction': 'inbound',
                'time': '2026-12-08T12:00:01.000Z',
                'kind': 'packet',
                'length': 31,
                'capturedLength': 31,
                'truncated': false,
                'content': 'plaintext',
                'hex':
                    '4500001F1234400040113C63C0000201C633640230390035000B1ED0616263',
                'text': 'abc',
                'headers': <String, dynamic>{
                  'ipVersion': 4,
                  'sourceAddress': '192.0.2.1',
                  'destinationAddress': '198.51.100.2',
                  'hopLimit': 64,
                  'ipHeaderLength': 20,
                  'ipChecksum': 15459,
                  'protocol': 'udp',
                  'sourcePort': 12345,
                  'destinationPort': 53,
                  'transportHeaderLength': 8,
                  'payloadLength': 3,
                  'transportChecksum': 7888,
                  'udpLength': 11,
                },
              },
          ],
        };
      },
      command: (name, [params = const {}]) async {
        expect(params, {'flowId': flowId});
        commands.add(name);
        recording = name == 'startTrace';
        return null;
      },
    );
    await _tap(tester, find.byKey(const ValueKey('connection-tab-live')));
    await _tap(tester, find.byTooltip('查看连接报文'));
    expect(find.text('记录未开启'), findsOneWidget);
    expect(find.textContaining('开启后只记录后续字节'), findsOneWidget);
    expect(find.text('此页没有保留的报文。'), findsOneWidget);
    expect(commands, isEmpty);

    await _tap(tester, find.text('开始记录'));
    expect(commands, ['startTrace']);
    expect(find.text('正在记录'), findsOneWidget);
    expect(find.text('此页暂无报文。产生流量后可刷新。'), findsOneWidget);

    received = true;
    await _tap(tester, find.text('刷新报文'));
    expect(find.textContaining('已丢失 2 条记录'), findsOneWidget);
    final stream = find.text('#12 · 上传 · 流字节');
    expect(find.textContaining('已截断，保留 6 B'), findsOneWidget);
    await _tap(tester, stream);
    expect(find.text('流字节无 IP 或传输层报文头。'), findsOneWidget);
    expect(find.text('TLS 原始字节（加密）'), findsOneWidget);
    final textChip = find.widgetWithText(ChoiceChip, '文本');
    expect(tester.widget<ChoiceChip>(textChip).onSelected, isNull);

    await _tap(tester, find.text('下一页'));
    expect(cursors, [0, 0, 0, 12]);
    expect(stream, findsNothing);
    await _tap(tester, find.text('#23 · 下载 · IP 报文'));
    expect(find.text('IPv4 · UDP'), findsOneWidget);
    expect(find.text('源 192.0.2.1:12345'), findsOneWidget);
    expect(find.text('UDP 长度 11 B'), findsOneWidget);
    await _tap(tester, textChip);
    expect(find.text('abc'), findsOneWidget);

    await _tap(tester, find.text('停止记录'));
    expect(commands, ['startTrace', 'stopTrace']);
    expect(find.text('记录未开启'), findsOneWidget);
    expect(find.text('#23 · 下载 · IP 报文'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });
}
