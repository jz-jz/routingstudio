import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:routing_studio/bridge.dart';

Future<void> main(List<String> args) async {
  final executable = File(args[0]).absolute.path;
  final mihomo = File(args[1]).absolute.path;
  final directory = await Directory(args[2]).absolute.create(recursive: true);
  final outlet = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final alternate = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final accepted = <Socket>{};
  StreamSubscription<Socket> serve(
    ServerSocket server, {
    required bool deny,
  }) => server.listen((incoming) {
    accepted.add(incoming);
    final buffer = StringBuffer();
    incoming.listen(
      (bytes) {
        buffer.write(ascii.decode(bytes));
        if (!buffer.toString().contains('\r\n\r\n')) return;
        final denied =
            deny || buffer.toString().contains('private.example:443');
        incoming.write(
          denied
              ? 'HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\n\r\n'
              : 'HTTP/1.1 200 Connection Established\r\n\r\n',
        );
        if (denied) unawaited(incoming.close());
      },
      onDone: () {
        accepted.remove(incoming);
        incoming.destroy();
      },
    );
  });
  final subscriptions = [
    serve(outlet, deny: false),
    serve(alternate, deny: true),
  ];
  final configuration = File('${directory.path}/visual-profile.yaml');
  await configuration.writeAsString(
    'proxies:\n'
    '- {name: 办公出口, type: http, server: 127.0.0.1, port: ${outlet.port}}\n'
    '- {name: 备用出口, type: http, server: 127.0.0.1, port: ${alternate.port}}\n'
    'rules:\n- MATCH,办公出口\n',
  );
  final statePath = '${directory.path}/workspace.json';
  final roaming = '${directory.path}/roaming';
  final clashHome = '$roaming/io.github.clash-verge-rev.clash-verge-rev';
  await Directory('$clashHome/profiles').create(recursive: true);
  final index = File('$clashHome/profiles.yaml');
  final merged = File('$clashHome/clash-verge.yaml');
  final original = File('$clashHome/profiles/current.yaml');
  const currentProfile = '''
items:
- uid: current
  type: local
  file: current.yaml
- uid: other
  type: remote
  file: other.yaml
''';
  const mergedConfig =
      'rules:\n- DOMAIN-SUFFIX,example.com,REJECT\n- MATCH,DIRECT\n';
  const originalConfig = 'rules:\n- MATCH,REJECT\n';
  await index.writeAsString('current: current\n$currentProfile');
  await merged.writeAsString(mergedConfig);
  await original.writeAsString(originalConfig);
  Process? process;
  StreamIterator<String>? replies;
  try {
    process = await Process.start(
      executable,
      [statePath],
      environment: {'APPDATA': roaming},
    );
    final reader = StreamIterator(
      process.stdout.transform(utf8.decoder).transform(const LineSplitter()),
    );
    replies = reader;
    process.stderr.drain<void>();
    var id = 0;
    Future<Json> send(
      String command, [
      Json params = const {},
      String? expectedError,
    ]) async {
      process!.stdin.writeln(
        jsonEncode({'id': ++id, 'command': command, ...params}),
      );
      require(
        await reader.moveNext().timeout(const Duration(seconds: 8)),
        'Missing bridge reply',
      );
      final response = jsonDecode(reader.current) as Json;
      require(response['id'] == id, 'Reply ID mismatch');
      final error = response['error'] as String?;
      require(
        expectedError == null
            ? error == null
            : error?.contains(expectedError) == true,
        '$command: $error',
      );
      return response['state'] as Json;
    }

    Future<Json> waitFor(bool Function(Json) ready) async {
      for (var attempt = 0; attempt < 85; attempt++) {
        final state = await send('state');
        if (ready(state)) return state;
        await Future<void>.delayed(const Duration(milliseconds: 90));
      }
      throw StateError('Bridge did not reach expected state');
    }

    final first = await send('state');
    require(
      first['detectedClash']?['generated'] == true &&
          first['profile'] == null &&
          first['running'] == false,
      'Startup must detect without importing or starting',
    );
    await File(
      '${directory.path}/preview-empty.json',
    ).writeAsString(jsonEncode(first));
    final imported = await send('importClash');
    require(
      imported['profile'] == 'clash-verge.yaml' &&
          imported['running'] == false &&
          await merged.readAsString() == mergedConfig &&
          await original.readAsString() == originalConfig &&
          await index.readAsString() == 'current: current\n$currentProfile',
      'One-click import must leave Clash files and proxy unchanged',
    );
    await index.writeAsString('current: other\n$currentProfile');
    final changed = await send('importClash', {}, '配置已变化');
    require(
      changed['profile'] == 'clash-verge.yaml',
      'Changed source imported',
    );
    await index.writeAsString('current: missing\n$currentProfile');
    final none = await send('detectClash');
    require(none['detectedClash'] == null, 'Stale merged file was detected');
    await index.writeAsString('current: current\n$currentProfile');
    await merged.writeAsString('mode: rule\n');
    final detectedOriginal = await send('detectClash');
    require(
      detectedOriginal['detectedClash']?['generated'] == false &&
          detectedOriginal['profile'] == 'clash-verge.yaml',
      'Fallback must detect without replacing the imported profile',
    );
    final importedOriginal = await send('importClash');
    require(
      importedOriginal['profile'] == 'current.yaml',
      'Failed to import the selected original file',
    );
    await send('core', {'value': mihomo});
    await send('profile', {'value': configuration.path});
    await send('setRule', {'index': -1, 'rule': rule(1, 'example.com', '')});
    await send('setRule', {'index': -1, 'rule': rule(0, 'mstsc.exe', '')});
    await send('setRule', {'index': -1, 'rule': rule(2, '192.0.2.8', '8443')});
    final mismatch = await send('importClash', {}, '缺少现有规则');
    require(
      mismatch['profile'] == 'visual-profile.yaml' &&
          (mismatch['rules'] as List).length == 3,
      'Incompatible import changed an existing profile or its rules',
    );
    await send('setRule', {'index': -1, 'rule': rule(1, '', '')}, '域名');
    await send('setRule', {
      'index': -1,
      'rule': {...rule(1, 'example.com', ''), 'policy': '备用出口'},
    });
    await send('move', {'index': 2, 'destination': 1});
    await send('move', {'index': 1, 'destination': 2});
    final ready = await send('saveRules', {
      'value': '${directory.path}/rules.json',
    });
    require(
      ready['dirty'] == false && (ready['rules'] as List).length == 4,
      'Rules not saved',
    );
    await File(
      '${directory.path}/preview-ready.json',
    ).writeAsString(jsonEncode(ready));
    await send('exportRules', {'value': '${directory.path}/rules.js'});
    require(
      await File('${directory.path}/rules.js').exists(),
      'Export missing',
    );
    await send('validate');
    final checked = await waitFor((state) => state['busy'] == false);
    require(
      checked['validated'] == true,
      'Core validation failed: ${checked['message']}',
    );
    await send('start');
    final running = await waitFor((state) => state['busy'] == false);
    require(
      running['running'] == true,
      'Core startup failed: ${running['message']}',
    );
    final ports = (running['addresses'] as List)
        .cast<Json>()
        .map((row) => row['port'] as int)
        .toList();
    await connect(ports[0], 'example.com:443', expectSuccess: true);
    await connect(ports[1], 'private.example:443', expectSuccess: false);
    final records = await waitFor(
      (state) => (state['records'] as List).length >= 2,
    );
    require(
      (records['records'] as List).cast<Json>().any(
        (record) => record['problem'] == '出口认证失败',
      ),
      'No upstream failure in records',
    );
    require(
      (records['records'] as List).cast<Json>().any(
        (record) =>
            record['target'] == 'example.com:443' &&
            record['outlet'] == '办公出口' &&
            record['problem'] == null,
      ),
      'No successful record through the first overlapping rule',
    );
    await File(
      '${directory.path}/preview-running.json',
    ).writeAsString(jsonEncode(records));
    await send('stop');
    await waitFor(
      (state) => state['busy'] == false && state['running'] == false,
    );
    await send('setPort', {'value': 'mstsc.exe', 'port': ports[0]}, '其他入口');
    await send('move', {'index': 3, 'destination': 0});
    final reordered = await send('saveRules');
    require(
      reordered['dirty'] == false && reordered['rules'][0]['policy'] == '备用出口',
      'New first rule was not saved',
    );
    await send('start');
    final restarted = await waitFor((state) => state['busy'] == false);
    require(
      restarted['running'] && restarted['addresses'][1]['port'] == ports[1],
      'Immediate restart changed the port',
    );
    await connect(ports[0], 'example.com:443', expectSuccess: false);
    await waitFor(
      (state) => (state['records'] as List).cast<Json>().any(
        (record) =>
            record['target'] == 'example.com:443' &&
            record['outlet'] == '备用出口' &&
            record['problem'] == '出口认证失败',
      ),
    );
    await process.stdin.close();
    require(
      await process.exitCode.timeout(const Duration(seconds: 8)) == 0,
      'Bridge did not exit on EOF',
    );
    process = null;
    for (final port in ports) {
      final listener = await ServerSocket.bind(
        InternetAddress.loopbackIPv4,
        port,
        shared: true,
      );
      await listener.close();
    }
    stdout.writeln(
      'PASS real Clash detection/import, rule protection, save/export, Mihomo validation, two TCP entries, first-match order after restart, EOF cleanup',
    );
  } finally {
    process?.kill();
    await replies?.cancel();
    for (final subscription in subscriptions) {
      await subscription.cancel();
    }
    await outlet.close();
    await alternate.close();
    for (final socket in accepted.toList()) {
      socket.destroy();
    }
  }
}

Json rule(int kind, String target, String port) => {
  'kind': kind,
  'target': target,
  'port': port,
  'policy': '办公出口',
};

Future<void> connect(
  int port,
  String destination, {
  required bool expectSuccess,
}) async {
  final socket = await Socket.connect(
    InternetAddress.loopbackIPv4,
    port,
    timeout: const Duration(seconds: 3),
  );
  try {
    socket.write('CONNECT $destination HTTP/1.1\r\nHost: $destination\r\n\r\n');
    if (expectSuccess) {
      final response = ascii.decode(
        await socket.first.timeout(const Duration(seconds: 4)),
      );
      require(
        response.startsWith('HTTP/1.1 200'),
        'Proxy tunnel did not connect',
      );
    } else {
      await socket.drain<void>().timeout(const Duration(seconds: 4));
    }
  } finally {
    socket.destroy();
  }
}

void require(bool condition, String message) {
  if (!condition) throw StateError(message);
}
