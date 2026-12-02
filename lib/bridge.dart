import 'dart:async';
import 'dart:convert';
import 'dart:io';

typedef Json = Map<String, dynamic>;

class StudioBridge {
  StudioBridge._(this._process) {
    _process.stdout
        .transform(utf8.decoder)
        .transform(const LineSplitter())
        .listen(_receive, onError: _disconnect, onDone: _disconnect);
    _process.stderr.drain<void>();
  }

  final Process _process;
  final _pending = <int, Completer<Json>>{};
  int _sequence = 0;
  bool _closed = false;

  static Future<StudioBridge> open() async {
    final directory = File(Platform.resolvedExecutable).parent.path;
    return StudioBridge._(
      await Process.start('$directory\\bridge\\RoutingBridge.exe', const []),
    );
  }

  Future<Json> send(String command, [Json parameters = const {}]) async {
    if (_closed) throw const BridgeFailure('工作区连接已关闭，请重新打开应用。');
    final id = ++_sequence;
    final result = Completer<Json>();
    _pending[id] = result;
    try {
      _process.stdin.writeln(
        jsonEncode({'id': id, 'command': command, ...parameters}),
      );
      return await result.future.timeout(
        const Duration(seconds: 12),
        onTimeout: () => throw const BridgeFailure('工作区未响应，请重新打开应用。'),
      );
    } finally {
      _pending.remove(id);
    }
  }

  void _receive(String line) {
    try {
      final response = jsonDecode(line) as Json;
      _pending.remove(response['id'])?.complete(response);
    } on FormatException {
      _disconnect();
    }
  }

  void _disconnect([Object? error, StackTrace? stack]) {
    _closed = true;
    for (final request in _pending.values) {
      request.completeError(
        const BridgeFailure('工作区连接已关闭。请关闭其他正在运行的 RoutingStudio 后重试。'),
      );
    }
    _pending.clear();
  }

  void dispose() {
    _disconnect();
    unawaited(_process.stdin.close().catchError((Object _) {}));
  }
}

class BridgeFailure implements Exception {
  const BridgeFailure(this.message);
  final String message;
}
