import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:routing_studio/bridge.dart';
import 'package:routing_studio/main.dart';

import 'bridge_smoke.dart' show checkedStateLogs;

const _boundary = ValueKey('live-application-traffic');
const _liveTab = ValueKey('connection-tab-live');
const _historyTab = ValueKey('connection-tab-history');
const _logsTab = ValueKey('connection-tab-logs');
const _localHosts = {
  'curl.rs-check.test',
  'powershell.rs-check.test',
  'fallback.rs-check.test',
  'blocked.rs-check.test',
};

class _Bridge {
  _Bridge(this.process) {
    process.stdout
        .transform(utf8.decoder)
        .transform(const LineSplitter())
        .listen(
          (line) {
            final response = jsonDecode(line) as Json;
            pending.remove(response['id'])!.complete(response);
          },
          onDone: () {
            for (final request in pending.values) {
              request.completeError(
                StateError('Published bridge closed before replying'),
              );
            }
            pending.clear();
          },
        );
    unawaited(process.stderr.drain<void>());
  }

  final Process process;
  final pending = <int, Completer<Json>>{};
  int sequence = 0;

  Future<Json> send(String command, [Json parameters = const {}]) async {
    final id = ++sequence;
    final reply = Completer<Json>();
    pending[id] = reply;
    process.stdin.writeln(
      jsonEncode({'id': id, 'command': command, ...parameters}),
    );
    return reply.future.timeout(const Duration(seconds: 10));
  }

  Future<Json> state() async {
    final reply = await send('state');
    if (reply['error'] != null) throw StateError(reply['error'] as String);
    return reply['state'] as Json;
  }

  Future<Json> waitFor(bool Function(Json) ready) async {
    final deadline = DateTime.now().add(const Duration(seconds: 12));
    Json current;
    do {
      current = await state();
      if (ready(current)) return current;
      await Future<void>.delayed(const Duration(milliseconds: 80));
    } while (DateTime.now().isBefore(deadline));
    throw StateError(
      'Actual bridge did not reach the required state: ${current['message']}',
    );
  }

  Future<void> close() async {
    await process.stdin.close();
    await process.exitCode.timeout(const Duration(seconds: 10));
  }
}

class _Forwarder {
  _Forwarder(this.server, this.originPort) {
    server.listen((incoming) => unawaited(_forward(incoming)));
  }

  final ServerSocket server;
  final int originPort;
  final destinations = <String>[];
  final requests = <String>[];
  final sockets = <Socket>{};
  final errors = <String>[];
  bool closing = false;
  int uploadedBytes = 0;

  Stream<List<int>> _upload(
    StreamIterator<List<int>> reader,
    List<int> initial,
  ) async* {
    if (initial.isNotEmpty) {
      uploadedBytes += initial.length;
      yield initial;
    }
    while (await reader.moveNext()) {
      uploadedBytes += reader.current.length;
      yield reader.current;
    }
  }

  Future<void> _forward(Socket downstream) async {
    Socket? upstream;
    final reader = StreamIterator(downstream.cast<List<int>>());
    sockets.add(downstream);
    try {
      final buffer = <int>[];
      var headerEnd = -1;
      while (headerEnd < 0 && await reader.moveNext()) {
        buffer.addAll(reader.current);
        if (buffer.length > 16384) {
          throw const FormatException('Proxy header exceeds 16 KiB');
        }
        for (var index = 0; index + 3 < buffer.length; index++) {
          if (buffer[index] == 13 &&
              buffer[index + 1] == 10 &&
              buffer[index + 2] == 13 &&
              buffer[index + 3] == 10) {
            headerEnd = index;
            break;
          }
        }
      }
      if (headerEnd < 0) return;
      final firstLine = ascii
          .decode(buffer.sublist(0, headerEnd))
          .split('\r\n')
          .first;
      requests.add(firstLine);
      final parts = firstLine.split(' ');
      final destination = Uri.parse('http://${parts[1]}');
      final local =
          (_localHosts.contains(destination.host) ||
              destination.host == '127.0.0.1') &&
          destination.port == originPort;
      final public =
          destination.host == 'example.com' && destination.port == 443;
      if (parts[0] != 'CONNECT' || !(local || public)) {
        downstream.write('HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n');
        await downstream.flush();
        return;
      }
      upstream = await Socket.connect(
        local ? InternetAddress.loopbackIPv4 : destination.host,
        destination.port,
        timeout: const Duration(seconds: 5),
      );
      sockets.add(upstream);
      destinations.add('${destination.host}:${destination.port}');
      downstream.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      await downstream.flush();
      await Future.wait([
        _upload(reader, buffer.sublist(headerEnd + 4)).pipe(upstream),
        upstream.cast<List<int>>().pipe(downstream),
      ]);
    } on IOException catch (error) {
      if (!closing) errors.add(error.toString());
    } finally {
      upstream?.destroy();
      downstream.destroy();
      sockets.remove(upstream);
      sockets.remove(downstream);
      await reader.cancel();
    }
  }

  Future<void> close() async {
    closing = true;
    await server.close();
    for (final socket in sockets.toList()) {
      socket.destroy();
    }
  }
}

Future<void> _capture(WidgetTester tester, String path) async {
  final previous = debugDisableShadows;
  final boundary = tester.renderObject<RenderRepaintBoundary>(
    find.byKey(_boundary),
  );
  void repaint(RenderObject object) {
    object.markNeedsPaint();
    object.visitChildren(repaint);
  }

  try {
    // 测试默认用粗线代替阴影，截图时恢复真实渲染。
    debugDisableShadows = false;
    repaint(boundary);
    await tester.pump();
    await tester.runAsync(() async {
      final frame = await boundary.toImage();
      try {
        final bytes = (await frame.toByteData(format: ui.ImageByteFormat.png))!;
        await File(path).writeAsBytes(bytes.buffer.asUint8List());
      } finally {
        frame.dispose();
      }
    });
  } finally {
    debugDisableShadows = previous;
    repaint(boundary);
    await tester.pump();
  }
}

void main() {
  const windowChannel = MethodChannel('routingstudio/window_chrome');
  final messenger =
      TestWidgetsFlutterBinding.ensureInitialized().defaultBinaryMessenger;
  setUp(() {
    messenger.setMockMethodCallHandler(windowChannel, (call) async {
      return call.method == 'isMaximized' ? false : null;
    });
  });
  tearDown(() {
    messenger.setMockMethodCallHandler(windowChannel, null);
  });
  final directory = Platform.environment['ROUTINGSTUDIO_TRAFFIC_STAGE']!;
  final bridgeExecutable =
      Platform.environment['ROUTINGSTUDIO_TRAFFIC_BRIDGE']!;
  final core = Platform.environment['ROUTINGSTUDIO_TRAFFIC_CORE']!;
  final curl = Platform.environment['ROUTINGSTUDIO_TRAFFIC_CURL']!;
  final powershell =
      '${Platform.environment['WINDIR']}/System32/WindowsPowerShell/v1.0/powershell.exe';

  setUpAll(() async {
    final stage = Directory(directory);
    if (await stage.exists() && !(await stage.list().isEmpty)) {
      throw StateError(
        'Traffic validation requires an empty stage directory. Recycle the previous stage before running.',
      );
    }
    for (final (family, file) in [
      ('Segoe UI', 'segoeui.ttf'),
      ('Microsoft YaHei UI', 'msyh.ttc'),
    ]) {
      await (FontLoader(family)..addFont(
            File(
              '${Platform.environment['WINDIR']}/Fonts/$file',
            ).readAsBytes().then(ByteData.sublistView),
          ))
          .load();
    }
    await (FontLoader('MaterialIcons')..addFont(
          File(
            '${Platform.environment['FLUTTER_ROOT']}/bin/cache/artifacts/material_fonts/MaterialIcons-Regular.otf',
          ).readAsBytes().then(ByteData.sublistView),
        ))
        .load();
  });

  testWidgets(
    'published bridge routes actual applications and the live UI detects them',
    (tester) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = const Size(1120, 840);
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      HttpServer? origin;
      _Forwarder? outletA;
      _Forwarder? outletB;
      _Bridge? bridge;
      final receivedPaths = <String>[];
      final evidence = <Json>[];
      bool uiPassed = false;
      bool connectionMonitorChecksPassed = false;
      bool logChecksPassed = false;
      Json? connectionMonitorSummary;
      Json? logSummary;
      final nonce = DateTime.now().microsecondsSinceEpoch.toString();
      int? proxyPort;
      int? coreProcessId;
      HttpResponse? liveResponse;
      Socket? liveSocket;
      StreamIterator<String>? liveReader;
      final releaseStream = Completer<void>();
      late final String liveTarget;
      late final Json initialLive;
      late Json currentLive;

      Future<String> readLiveMarker(String marker) async {
        final bytes = StringBuffer();
        while (!bytes.toString().contains(marker)) {
          expect(
            await liveReader!.moveNext().timeout(const Duration(seconds: 4)),
            isTrue,
            reason: 'Existing TCP stream closed before $marker',
          );
          bytes.write(liveReader!.current);
        }
        return bytes.toString();
      }

      List<Json> activeConnections(Json state) {
        expect(state.containsKey('connectionsIssue'), isTrue);
        expect(state['activeConnections'], isA<List>());
        return (state['activeConnections'] as List).cast<Json>();
      }

      Future<Json> observeLive({Json? previous}) async {
        bool matchesStream(Json row) =>
            row['target'] == liveTarget &&
            (previous == null || row['id'] == previous['id']) &&
            row['upload'] is int &&
            (row['upload'] as int) > 0 &&
            row['download'] is int &&
            (row['download'] as int) > (previous?['download'] as int? ?? 0);
        final state = await bridge!.waitFor((state) {
          final rows = activeConnections(state);
          return state['connectionsIssue'] == null && rows.any(matchesStream);
        });
        final row = activeConnections(state).singleWhere(matchesStream);
        for (final field in [
          'id',
          'network',
          'outlet',
          'matchedRule',
          'startedAt',
        ]) {
          expect(row[field], allOf(isA<String>(), isNotEmpty), reason: field);
        }
        expect((row['network'] as String).toLowerCase(), 'tcp');
        expect(row.containsKey('process'), isTrue);
        expect(row['process'], anyOf(isNull, isA<String>()));
        if (previous != null) {
          expect(row['startedAt'], previous['startedAt']);
          expect(row['upload'], greaterThanOrEqualTo(previous['upload']));
        }
        return row;
      }

      Future<void> flushUi() async {
        await tester.pump(const Duration(milliseconds: 500));
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
      }

      Future<void> capture(String name) =>
          _capture(tester, '$directory/$name.png');

      Future<ProcessResult> curlRequest(String url) => Process.run(
        curl,
        [
          '--disable',
          '--silent',
          '--show-error',
          '--fail',
          '--http1.1',
          '--connect-timeout',
          '5',
          '--max-time',
          '15',
          '--noproxy',
          '',
          '--proxy',
          'http://127.0.0.1:${proxyPort!}',
          '--header',
          'Connection: close',
          url,
        ],
        environment: {'NO_PROXY': '', 'no_proxy': ''},
      );

      Future<Json> observe(String host, String outlet, String rule) async {
        final state = await bridge!.waitFor(
          (state) => (state['records'] as List).cast<Json>().any(
            (record) =>
                record['target'] ==
                    '$host:${host == 'example.com' ? 443 : origin!.port}' &&
                record['outlet'] == outlet &&
                (record['matchedRule'] as String).contains(rule),
          ),
        );
        return (state['records'] as List).cast<Json>().firstWhere(
          (record) =>
              record['target'] ==
              '$host:${host == 'example.com' ? 443 : origin!.port}',
        );
      }

      Future<void> replaceApplicationOutlet(String policy) async {
        final before = await bridge!.state();
        final changed = await bridge!.send('setRule', {
          'index': 0,
          'rule': {
            'kind': 0,
            'target': 'curl.exe',
            'port': '',
            'policy': policy,
          },
        });
        expect(changed['error'], isNull);
        expect((changed['state'] as Json)['pendingChanges'], isTrue);
        expect((await bridge!.send('saveRules'))['error'], isNull);
        final after = await bridge!.waitFor(
          (state) => state['running'] == true && state['busy'] == false,
        );
        expect(after['warning'], isFalse, reason: after['message'] as String);
        expect(after['pendingChanges'], isFalse);
        expect(after['coreProcessId'], before['coreProcessId']);
        expect(
          (after['addresses'] as List).cast<Json>().first['activePort'],
          proxyPort,
        );
      }

      try {
        await tester.runAsync(() async {
          await Directory(directory).create(recursive: true);
          origin = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
          origin!.listen((request) async {
            receivedPaths.add(request.uri.path);
            if (request.uri.path == '/long-lived') {
              liveResponse = request.response;
              liveResponse!.bufferOutput = false;
              liveResponse!.write('before-$nonce\n');
              await liveResponse!.flush();
              await releaseStream.future;
              await liveResponse!.close();
              return;
            }
            request.response.headers.contentType = ContentType.json;
            request.response.headers.set(HttpHeaders.connectionHeader, 'close');
            request.response.write(
              jsonEncode({'nonce': nonce, 'path': request.uri.path}),
            );
            await request.response.close();
          });
          outletA = _Forwarder(
            await ServerSocket.bind(InternetAddress.loopbackIPv4, 0),
            origin!.port,
          );
          outletB = _Forwarder(
            await ServerSocket.bind(InternetAddress.loopbackIPv4, 0),
            origin!.port,
          );
          final configuration = File(
            '$directory/actual-application-traffic.yaml',
          );
          await configuration.writeAsString('''
proxies:
- {name: 验收出口 A, type: http, server: 127.0.0.1, port: ${outletA!.server.port}}
- {name: 验收出口 B, type: http, server: 127.0.0.1, port: ${outletB!.server.port}}
hosts:
${_localHosts.map((host) => '  $host: 127.0.0.1').join('\n')}
rules:
- MATCH,验收出口 B
''');
          final roaming = await Directory('$directory/roaming').create();
          bridge = _Bridge(
            await Process.start(
              bridgeExecutable,
              ['$directory/workspace.json'],
              environment: {'APPDATA': roaming.path},
            ),
          );
          expect(
            (await bridge!.send('core', {'value': core}))['error'],
            isNull,
          );
          expect(
            (await bridge!.send('profile', {
              'value': configuration.path,
            }))['error'],
            isNull,
          );
          expect((await bridge!.send('confirmClashImport'))['error'], isNull);
        });

        await tester.pumpWidget(
          RepaintBoundary(
            key: _boundary,
            child: RoutingStudio(
              transport: (command, params) => bridge!.send(command, params),
            ),
          ),
        );
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(const ValueKey('nav-3')));
        await tester.pumpAndSettle();
        await capture('live-configuration');
        await tester.tap(find.byKey(const ValueKey('nav-0')));
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(const ValueKey('new-rule')));
        await tester.pumpAndSettle();
        await tester.tap(find.byType(DropdownButtonFormField<int>));
        await tester.pumpAndSettle();
        await tester.tap(find.text('应用入口').last);
        await tester.pumpAndSettle();
        await tester.enterText(
          find.byKey(const ValueKey('target')),
          'curl.exe',
        );
        await tester.tap(find.byType(DropdownButtonFormField<String>));
        await tester.pumpAndSettle();
        await tester.tap(find.text('验收出口 A').last);
        await tester.pumpAndSettle();
        await tester.tap(find.text('添加规则'));
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        expect(find.text('保存并启动'), findsOneWidget);
        await tester.tap(find.byKey(const ValueKey('runtime')));
        final started = await tester.runAsync(
          () => bridge!.waitFor(
            (state) => state['running'] == true && state['busy'] == false,
          ),
        );
        proxyPort =
            ((started!['addresses'] as List).cast<Json>().firstWhere(
                  (address) => address['key'] == null,
                ))['port']
                as int;
        coreProcessId = started['coreProcessId'] as int;
        await flushUi();
        await tester.tap(find.byKey(const ValueKey('nav-1')));
        await tester.pumpAndSettle();
        await capture('live-proxy-addresses');
        await tester.tap(find.byKey(const ValueKey('nav-0')));
        await tester.pumpAndSettle();

        await tester.runAsync(() async {
          final response = await curlRequest(
            'http://curl.rs-check.test:${origin!.port}/curl-$nonce',
          );
          expect(response.exitCode, 0, reason: response.stderr as String);
          expect(jsonDecode(response.stdout as String), {
            'nonce': nonce,
            'path': '/curl-$nonce',
          });
          final detected = await observe(
            'curl.rs-check.test',
            '验收出口 A',
            'ProcessName,curl.exe',
          );
          expect(detected['problem'], isNull);
          expect(outletA!.destinations, ['127.0.0.1:${origin!.port}']);
          expect(outletB!.destinations, isEmpty);
          evidence.add({
            'case': 'curl-process-rule',
            'application': 'curl.exe',
            'bodyVerified': true,
            'originReceived': true,
            'outletAConnections': 1,
            'outletBConnections': 0,
            'detected': detected,
          });
        });
        await flushUi();
        expect(find.text('已观察到规则命中'), findsOneWidget);
        await tester.tap(find.byKey(const ValueKey('nav-2')));
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(_historyTab));
        await tester.pumpAndSettle();
        expect(find.text('命中：应用规则 · curl.exe'), findsOneWidget);
        expect(find.text('curl.rs-check.test:${origin!.port}'), findsOneWidget);

        await tester.runAsync(() async {
          final script =
              '''
\$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Net.Http
\$handler=[Net.Http.HttpClientHandler]::new()
\$handler.Proxy=[Net.WebProxy]::new('http://127.0.0.1:$proxyPort',\$false)
\$handler.UseProxy=\$true
\$client=[Net.Http.HttpClient]::new(\$handler)
\$client.Timeout=[TimeSpan]::FromSeconds(10)
\$client.DefaultRequestHeaders.ConnectionClose=\$true
try {\$client.GetStringAsync('http://powershell.rs-check.test:${origin!.port}/powershell-$nonce').GetAwaiter().GetResult()}
finally {\$client.Dispose()}
''';
          final response = await Process.run(powershell, [
            '-NoProfile',
            '-NonInteractive',
            '-Command',
            script,
          ]);
          expect(response.exitCode, 0, reason: response.stderr as String);
          expect(jsonDecode((response.stdout as String).trim()), {
            'nonce': nonce,
            'path': '/powershell-$nonce',
          });
          final detected = await observe(
            'powershell.rs-check.test',
            '验收出口 B',
            'Match',
          );
          expect(detected['problem'], isNull);
          expect(outletA!.destinations.length, 1);
          expect(outletB!.destinations, ['127.0.0.1:${origin!.port}']);
          evidence.add({
            'case': 'different-application-control',
            'application': 'powershell.exe',
            'bodyVerified': true,
            'originReceived': true,
            'outletAConnections': 0,
            'outletBConnections': 1,
            'detected': detected,
          });
        });
        await flushUi();
        expect(find.text('命中：默认规则'), findsOneWidget);
        expect(
          find.text('powershell.rs-check.test:${origin!.port}'),
          findsOneWidget,
        );
        await capture('live-application-detection');

        await tester.runAsync(() async {
          await replaceApplicationOutlet('验收出口 B');
          final response = await curlRequest(
            'http://fallback.rs-check.test:${origin!.port}/reroute-$nonce',
          );
          expect(response.exitCode, 0, reason: response.stderr as String);
          expect(jsonDecode(response.stdout as String), {
            'nonce': nonce,
            'path': '/reroute-$nonce',
          });
          final detected = await observe(
            'fallback.rs-check.test',
            '验收出口 B',
            'ProcessName,curl.exe',
          );
          expect(outletA!.destinations.length, 1);
          expect(outletB!.destinations.last, '127.0.0.1:${origin!.port}');
          evidence.add({
            'case': 'change-application-outlet',
            'application': 'curl.exe',
            'bodyVerified': true,
            'originReceived': true,
            'outletAConnections': 0,
            'outletBConnections': 1,
            'detected': detected,
          });
        });
        await flushUi();
        expect(
          find.text('fallback.rs-check.test:${origin!.port}'),
          findsOneWidget,
        );

        await tester.runAsync(() async {
          await replaceApplicationOutlet('REJECT');
          final beforeA = outletA!.destinations.length;
          final beforeB = outletB!.destinations.length;
          final beforeOrigin = receivedPaths.length;
          final response = await curlRequest(
            'http://blocked.rs-check.test:${origin!.port}/blocked-$nonce',
          );
          expect(response.exitCode, isNot(0));
          final detected = await observe(
            'blocked.rs-check.test',
            'REJECT',
            'ProcessName,curl.exe',
          );
          expect(detected['problem'], '规则拒绝连接');
          expect(outletA!.destinations.length, beforeA);
          expect(outletB!.destinations.length, beforeB);
          expect(receivedPaths.length, beforeOrigin);
          evidence.add({
            'case': 'reject-application-traffic',
            'application': 'curl.exe',
            'applicationExitCode': response.exitCode,
            'originReceived': false,
            'outletAConnections': 0,
            'outletBConnections': 0,
            'detected': detected,
          });
        });
        await flushUi();
        expect(find.text('规则拒绝连接'), findsOneWidget);
        await capture('live-application-rejection');

        await tester.runAsync(() async {
          await replaceApplicationOutlet('验收出口 A');
          final beforeA = outletA!.destinations.length;
          final beforeB = outletB!.destinations.length;
          final response = await curlRequest('https://example.com/');
          expect(response.exitCode, 0, reason: response.stderr as String);
          expect(response.stdout as String, contains('Example Domain'));
          final detected = await observe(
            'example.com',
            '验收出口 A',
            'ProcessName,curl.exe',
          );
          expect(outletA!.destinations.length, beforeA + 1);
          expect(outletB!.destinations.length, beforeB);
          evidence.add({
            'case': 'public-https',
            'application': 'curl.exe',
            'url': 'https://example.com/',
            'certificateVerificationEnabled': true,
            'responseBodyVerified': true,
            'responseBytes': utf8.encode(response.stdout as String).length,
            'outletAConnections': 1,
            'outletBConnections': 0,
            'detected': detected,
          });
          expect(outletA!.uploadedBytes, greaterThan(0));
          expect(outletB!.uploadedBytes, greaterThan(0));
        });
        await flushUi();
        expect(find.text('example.com:443'), findsOneWidget);
        expect(find.text('命中：应用规则 · curl.exe'), findsWidgets);
        await tester.runAsync(() async {
          liveTarget = '127.0.0.1:${origin!.port}';
          liveSocket = await Socket.connect(
            InternetAddress.loopbackIPv4,
            proxyPort!,
          );
          liveReader = StreamIterator(
            liveSocket!.cast<List<int>>().transform(utf8.decoder),
          );
          // 通过真实 CONNECT 隧道发送请求，请求和响应都计入核心流量。
          liveSocket!.write(
            'CONNECT $liveTarget HTTP/1.1\r\nHost: $liveTarget\r\n\r\n',
          );
          await liveSocket!.flush();
          expect(
            await readLiveMarker('\r\n\r\n'),
            matches(RegExp(r'^HTTP/1\.[01] 200(?: |\r)')),
          );
          liveSocket!.write(
            'GET /long-lived HTTP/1.1\r\n'
            'Host: $liveTarget\r\nConnection: keep-alive\r\n\r\n',
          );
          await liveSocket!.flush();
          await readLiveMarker('before-$nonce');
          initialLive = await observeLive();
          currentLive = initialLive;
          expect(initialLive['outlet'], contains('验收出口 B'));
          final before = await bridge!.state();
          await replaceApplicationOutlet('验收出口 B');
          liveResponse!.write('after-rule-$nonce\n');
          await liveResponse!.flush();
          await readLiveMarker('after-rule-$nonce');
          currentLive = await observeLive(previous: currentLive);
          evidence.add({
            'case': 'hot-update-keeps-established-connection',
            'sameCoreProcess':
                (await bridge!.state())['coreProcessId'] ==
                before['coreProcessId'],
            'existingResponseStreamContinued': true,
            'defaultPortUnchanged': true,
          });

          final allocation = await ServerSocket.bind(
            InternetAddress.loopbackIPv4,
            0,
          );
          final nextPort = allocation.port;
          await allocation.close();
          expect(
            (await bridge!.send('setPort', {
              'value': null,
              'port': nextPort,
            }))['error'],
            isNull,
          );
          expect((await bridge!.send('apply'))['error'], isNull);
          final portState = await bridge!.waitFor(
            (state) => state['busy'] == false,
          );
          expect(portState['running'], isTrue);
          expect(
            portState['pendingChanges'],
            isFalse,
            reason: portState['message'] as String,
          );
          expect(portState['coreProcessId'], before['coreProcessId']);
          proxyPort = nextPort;
          final afterPort = await curlRequest(
            'http://fallback.rs-check.test:${origin!.port}/new-port-$nonce',
          );
          expect(afterPort.exitCode, 0, reason: afterPort.stderr as String);
          expect(
            jsonDecode(afterPort.stdout as String)['path'],
            '/new-port-$nonce',
          );
          liveResponse!.write('after-port-$nonce\n');
          await liveResponse!.flush();
          await readLiveMarker('after-port-$nonce');
          currentLive = await observeLive(previous: currentLive);
          evidence.add({
            'case': 'hot-update-listening-port',
            'sameCoreProcess': true,
            'newPortForwardedRealTraffic': true,
            'existingResponseStreamContinued': true,
          });

          final invalid = File('$directory/invalid-hot-update.yaml');
          await invalid.writeAsString('''
proxies:
- {name: 验收出口 A, type: routingstudio-invalid}
- {name: 验收出口 B, type: routingstudio-invalid}
rules:
- MATCH,验收出口 B
''');
          expect(
            (await bridge!.send('profile', {'value': invalid.path}))['error'],
            isNull,
          );
          expect((await bridge!.send('confirmClashImport'))['error'], isNull);
          expect((await bridge!.send('apply'))['error'], isNull);
          final failed = await bridge!.waitFor(
            (state) => state['busy'] == false,
          );
          expect(failed['running'], isTrue);
          expect(failed['pendingChanges'], isTrue);
          expect(failed['warning'], isTrue);
          expect(failed['coreProcessId'], before['coreProcessId']);
          final preserved = await curlRequest(
            'http://fallback.rs-check.test:${origin!.port}/preserved-$nonce',
          );
          expect(preserved.exitCode, 0, reason: preserved.stderr as String);
          expect(
            jsonDecode(preserved.stdout as String)['path'],
            '/preserved-$nonce',
          );
          evidence.add({
            'case': 'invalid-hot-update-keeps-active-config',
            'sameCoreProcess': true,
            'oldConfigForwardedRealTraffic': true,
            'pendingChangesRetained': true,
          });
          expect(
            (await bridge!.send('profile', {
              'value': '$directory/actual-application-traffic.yaml',
            }))['error'],
            isNull,
          );
          expect((await bridge!.send('confirmClashImport'))['error'], isNull);
        });
        await flushUi();
        await tester.tap(find.byKey(const ValueKey('nav-0')));
        await tester.pumpAndSettle();
        expect(find.byKey(const ValueKey('apply-changes')), findsOneWidget);
        await capture('live-hot-update');
        await tester.tap(find.byKey(const ValueKey('apply-changes')));
        await tester.runAsync(() async {
          final applied = await bridge!.waitFor(
            (state) => state['busy'] == false,
          );
          expect(applied['running'], isTrue);
          expect(
            applied['pendingChanges'],
            isFalse,
            reason: applied['message'] as String,
          );
          expect(applied['warning'], isFalse);
          expect(applied['coreProcessId'], coreProcessId);
          final response = await curlRequest(
            'http://fallback.rs-check.test:${origin!.port}/ui-apply-$nonce',
          );
          expect(response.exitCode, 0, reason: response.stderr as String);
          expect(
            jsonDecode(response.stdout as String)['path'],
            '/ui-apply-$nonce',
          );
          liveResponse!.write('after-ui-apply-$nonce\n');
          await liveResponse!.flush();
          await readLiveMarker('after-ui-apply-$nonce');
          currentLive = await observeLive(previous: currentLive);
          evidence.add({
            'case': 'live-ui-save-and-apply',
            'sameCoreProcess': true,
            'pendingChangesCleared': true,
            'actualResponseBodyVerified': true,
            'existingResponseStreamContinued': true,
          });
        });
        await flushUi();
        expect(find.byKey(const ValueKey('apply-changes')), findsNothing);
        await tester.tap(find.byKey(const ValueKey('nav-2')));
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(_liveTab));
        await flushUi();
        expect(find.textContaining(liveTarget), findsOneWidget);
        expect(find.text('上传：${currentLive['upload']} B'), findsWidgets);
        expect(find.text('下载：${currentLive['download']} B'), findsWidgets);

        await tester.runAsync(() async {
          releaseStream.complete();
          await liveResponse!.done.timeout(const Duration(seconds: 4));
          liveSocket!.destroy();
          await liveReader!.cancel();
          liveSocket = null;
          liveReader = null;
          final closed = await bridge!.waitFor((state) {
            final rows = activeConnections(state);
            return state['connectionsIssue'] == null &&
                !rows.any(
                  (row) =>
                      row['id'] == initialLive['id'] ||
                      row['target'] == liveTarget,
                );
          });
          connectionMonitorSummary = {
            'target': liveTarget,
            'network': currentLive['network'],
            'processFieldPresent': currentLive.containsKey('process'),
            'uploadBytes': currentLive['upload'],
            'downloadBytesBeforeUpdates': initialLive['download'],
            'downloadBytesAfterUpdates': currentLive['download'],
            'sameConnectionAcrossUpdates':
                currentLive['id'] == initialLive['id'],
            'closedConnectionRemoved': true,
            'connectionsIssue': closed['connectionsIssue'],
          };
        });
        await flushUi();
        expect(find.textContaining(liveTarget), findsNothing);
        await tester.tap(find.byKey(_historyTab));
        await tester.pumpAndSettle();
        final curlTarget = 'curl.rs-check.test:${origin!.port}';
        final rejectedTarget = 'blocked.rs-check.test:${origin!.port}';
        expect(find.text(curlTarget), findsOneWidget);
        expect(find.text(rejectedTarget), findsOneWidget);
        expect(find.text('规则拒绝连接'), findsWidgets);
        connectionMonitorChecksPassed = true;

        late final String rejectionMessage;
        await tester.runAsync(() async {
          bool forwarded(Json log) {
            final message = log['message'] as String;
            return log['source'] == '代理核心' &&
                log['level'] == 'info' &&
                message.contains(curlTarget) &&
                message.contains('验收出口 A') &&
                message.contains('连接已交给出口');
          }

          bool rejected(Json log) {
            final message = log['message'] as String;
            return log['source'] == '代理核心' &&
                log['level'] == 'warning' &&
                message.contains(rejectedTarget) &&
                message.contains('REJECT') &&
                message.contains('规则拒绝连接');
          }

          await bridge!.waitFor((state) {
            final logs = checkedStateLogs(state);
            return logs.any(forwarded) && logs.any(rejected);
          });
          expect((await bridge!.send('stop'))['error'], isNull);
          final stopped = await bridge!.waitFor(
            (state) => state['running'] == false && state['busy'] == false,
          );
          final logs = checkedStateLogs(stopped);
          for (final message in ['已导入配置', '代理已启动', '已热更新', '代理已停止']) {
            expect(
              logs.any(
                (log) =>
                    log['source'] == '工作区' &&
                    (log['message'] as String).contains(message),
              ),
              isTrue,
              reason: 'Missing workspace log: $message',
            );
          }
          expect(logs.any(forwarded), isTrue);
          rejectionMessage = logs.firstWhere(rejected)['message'] as String;
          logSummary = {
            'eventCount': logs.length,
            'workspaceImportStartUpdateStopRecorded': true,
            'forwardedTarget': curlTarget,
            'forwardedOutlet': '验收出口 A',
            'rejectedTarget': rejectedTarget,
            'rejectedResult': 'REJECT',
            'privateMarkersAbsent': true,
          };
        });
        await flushUi();
        await tester.tap(find.byKey(_logsTab));
        await tester.pumpAndSettle();
        expect(find.text(rejectionMessage), findsWidgets);
        await capture('live-runtime-logs');
        logChecksPassed = true;
        expect(tester.takeException(), isNull);
        uiPassed = true;
      } finally {
        await tester.pumpWidget(const SizedBox.shrink());
        await tester.runAsync(() async {
          final finalState = await bridge?.state();
          await File('$directory/traffic-verification.json').writeAsString(
            const JsonEncoder.withIndent('  ').convert({
              'cases': evidence,
              'allPassed':
                  evidence.length == 9 &&
                  uiPassed &&
                  connectionMonitorChecksPassed &&
                  logChecksPassed,
              'liveUiChecksPassed': uiPassed,
              'connectionMonitorChecksPassed': connectionMonitorChecksPassed,
              'logChecksPassed': logChecksPassed,
              'connectionMonitor': connectionMonitorSummary,
              'logSummary': logSummary,
              'lastRecords': finalState?['records'],
              'outletARequests': outletA?.requests,
              'outletBRequests': outletB?.requests,
              'outletAErrors': outletA?.errors,
              'outletBErrors': outletB?.errors,
              'outletAUploadedBytes': outletA?.uploadedBytes,
              'outletBUploadedBytes': outletB?.uploadedBytes,
            }),
          );
          if (!releaseStream.isCompleted) releaseStream.complete();
          liveSocket?.destroy();
          await liveReader?.cancel();
          await bridge?.close();
          await outletA?.close();
          await outletB?.close();
          await origin?.close(force: true);
        });
      }
    },
    variant: TargetPlatformVariant({TargetPlatform.windows}),
  );

  testWidgets(
    'actual UniVPN import opens accounts and persists the UI edit',
    (tester) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = const Size(1120, 840);
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      final stage = '$directory/univpn-ui';
      const ini = '[GLOBAL]\nGatewayAddress=vpn.example.com\nGatewayPort=443\n';
      late File source;
      _Bridge? bridge;
      Future<_Bridge> open() async => _Bridge(
        await Process.start(
          bridgeExecutable,
          ['$stage/workspace.json'],
          environment: {'APPDATA': '$stage/roaming'},
        ),
      );
      try {
        await tester.runAsync(() async {
          await Directory(
            '$stage/roaming/UniVPN/config',
          ).create(recursive: true);
          source = File('$stage/roaming/UniVPN/config/site.ini');
          await source.writeAsString(ini);
          bridge = await open();
          await bridge!.state();
        });
        await tester.pumpWidget(
          RepaintBoundary(
            key: _boundary,
            child: RoutingStudio(
              transport: (command, parameters) =>
                  bridge!.send(command, parameters),
            ),
          ),
        );
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(const ValueKey('nav-3')));
        await tester.pumpAndSettle();
        await tester.ensureVisible(find.byKey(const ValueKey('import-univpn')));
        await tester.tap(find.byKey(const ValueKey('import-univpn')));
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        expect(find.text('已保存的 UniVPN 站点（1）'), findsOneWidget);
        expect(find.text('网关：vpn.example.com'), findsOneWidget);
        expect(find.text('用户名：未填写'), findsOneWidget);
        await tester.tap(find.byKey(const ValueKey('edit-univpn-0')));
        await tester.pumpAndSettle();
        await tester.enterText(
          find.byKey(const ValueKey('univpn-username')),
          'ui-fixture-user',
        );
        await tester.tap(find.text('保存用户名'));
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        expect(find.text('用户名：ui-fixture-user'), findsOneWidget);
        await tester.runAsync(() async {
          final current = await bridge!.state();
          expect(
            ((current['uniVpn'] as Json)['gateways'] as List)
                .single['username'],
            'ui-fixture-user',
          );
          expect(await source.readAsString(), ini);
        });
        await _capture(tester, '$directory/live-univpn-import.png');
        await tester.tap(find.text('关闭'));
        await tester.pumpAndSettle();
        await tester.tap(find.byTooltip('窗口菜单'));
        await tester.pumpAndSettle();
        expect(find.text('退出程序'), findsOneWidget);
        await _capture(tester, '$directory/live-window-menu.png');
        await tester.pumpWidget(const SizedBox.shrink());
        await tester.runAsync(() async {
          await bridge!.close();
          bridge = await open();
          final restored = await bridge!.state();
          expect(
            ((restored['uniVpn'] as Json)['gateways'] as List)
                .single['username'],
            'ui-fixture-user',
          );
          expect(await source.readAsString(), ini);
          await File('$directory/univpn-ui-verification.json').writeAsString(
            jsonEncode({
              'importOpenedSavedSites': true,
              'missingUsernameWasVisible': true,
              'usernameEditedThroughRealUiAndIpc': true,
              'restartRestoredUsername': true,
              'originalIniUnchanged': true,
            }),
          );
        });
        expect(tester.takeException(), isNull);
      } finally {
        await tester.pumpWidget(const SizedBox.shrink());
        await tester.runAsync(() async {
          await bridge?.close();
        });
      }
    },
    variant: TargetPlatformVariant({TargetPlatform.windows}),
  );

  testWidgets(
    'exit saves first rules in the workspace without a file picker',
    (tester) async {
      final stage = '$directory/exit-ui';
      _Bridge? bridge;
      late File profile;
      const source = 'rules:\n- MATCH,DIRECT\n';
      Future<_Bridge> open() async => _Bridge(
        await Process.start(
          bridgeExecutable,
          ['$stage/workspace.json'],
          environment: {'APPDATA': '$stage/roaming'},
        ),
      );
      try {
        await tester.runAsync(() async {
          await Directory('$stage/roaming').create(recursive: true);
          profile = File('$stage/profile.yaml');
          await profile.writeAsString(source);
          bridge = await open();
          expect(
            (await bridge!.send('profile', {'value': profile.path}))['error'],
            isNull,
          );
          expect((await bridge!.send('confirmClashImport'))['error'], isNull);
          expect(
            (await bridge!.send('setRule', {
              'index': -1,
              'rule': {
                'kind': 1,
                'target': 'exit.rs-check.test',
                'port': '',
                'policy': 'REJECT',
              },
            }))['error'],
            isNull,
          );
          final before = await bridge!.state();
          expect(before['dirty'], isTrue);
          expect(before['hasRuleFile'], isFalse);
        });
        await tester.pumpWidget(
          RoutingStudio(
            transport: (command, parameters) =>
                bridge!.send(command, parameters),
          ),
        );
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        final request = tester.binding.handleRequestAppExit();
        await tester.pumpAndSettle();
        expect(find.text('保存分流规则？'), findsOneWidget);
        await tester.tap(find.text('保存'));
        await tester.runAsync(() => bridge!.state());
        await tester.pumpAndSettle();
        expect(await request, ui.AppExitResponse.exit);
        await tester.pumpWidget(const SizedBox.shrink());
        await tester.runAsync(() async {
          final saved = await bridge!.state();
          expect(saved['dirty'], isFalse);
          expect(saved['hasRuleFile'], isTrue);
          expect(await File('$stage/rules.json').exists(), isTrue);
          expect(await profile.readAsString(), source);
          await bridge!.close();
          bridge = await open();
          final restored = await bridge!.state();
          expect(restored['dirty'], isFalse);
          expect(
            ((restored['rules'] as List).single as Json)['target'],
            'exit.rs-check.test',
          );
          await File('$directory/exit-ui-verification.json').writeAsString(
            jsonEncode({
              'saveConfirmationShown': true,
              'noFilePickerRequired': true,
              'rulesSavedInsideWorkspace': true,
              'exitApprovedAfterSave': true,
              'restartRestoredRules': true,
              'sourceProfileUnchanged': true,
            }),
          );
        });
        expect(tester.takeException(), isNull);
      } finally {
        await tester.pumpWidget(const SizedBox.shrink());
        await tester.runAsync(() async {
          await bridge?.close();
        });
      }
    },
    variant: TargetPlatformVariant({TargetPlatform.windows}),
  );
}
