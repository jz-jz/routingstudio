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
  bool _inputClosed = false;

  static Future<StudioBridge> open() async {
    final directory = File(Platform.resolvedExecutable).parent.path;
    return StudioBridge._(
      await Process.start('$directory\\bridge\\RoutingBridge.exe', const []),
    );
  }

  Future<Json> send(String command, [Json parameters = const {}]) async {
    if (_closed || _inputClosed) throw const BridgeFailure('工作区连接已关闭，请重新打开应用。');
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
        const BridgeFailure('工作区连接已中断，请重新打开 RoutingStudio。'),
      );
    }
    _pending.clear();
  }

  Future<void> closeGracefully() async {
    if (!_inputClosed) {
      _inputClosed = true;
      await _process.stdin.close();
    }
    final int result;
    try {
      result = await _process.exitCode.timeout(const Duration(seconds: 30));
    } on TimeoutException {
      throw const BridgeFailure('后台仍在关闭连接并恢复网络设置，请稍后重试退出。');
    }
    if (result == 4) {
      throw const BridgeFailure(
        '网络已恢复，但更新助手未能启动，旧版尚未替换。请重新打开应用后重试。',
        recoveryUnconfirmed: false,
      );
    }
    if (result == 5) {
      throw const BridgeFailure(
        '网络已恢复，但更新暂存文件未能回收。可以退出，重新打开应用后将再次检查清理。',
        recoveryUnconfirmed: false,
      );
    }
    if (result != 0) {
      throw const BridgeFailure('工作区未能确认网络设置已恢复。请重新打开应用检查恢复状态。');
    }
  }

  void dispose() {
    _disconnect();
    if (!_inputClosed) {
      _inputClosed = true;
      unawaited(_process.stdin.close().catchError((Object _) {}));
    }
  }
}

class BridgeFailure implements Exception {
  const BridgeFailure(this.message, {this.recoveryUnconfirmed = true});
  final String message;
  final bool recoveryUnconfirmed;
}
