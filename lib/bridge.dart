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
    unawaited(_process.stdin.done.then<void>((_) {}, onError: _disconnect));
  }

  final Process _process;
  final _pending = <int, Completer<Json>>{};
  final _disconnected = Completer<void>();
  int _sequence = 0;
  bool _inputClosed = false;
  bool _hostClosed = false;
  static String? _applicationDirectory;
  static String? updateNonce;

  static String get applicationDirectory =>
      _applicationDirectory ?? File(Platform.resolvedExecutable).parent.path;

  Future<void> get disconnected => _disconnected.future;
  bool get isDisconnected => _disconnected.isCompleted;

  static const _connectionLost = BridgeFailure(
    '工作区连接已中断，可以重新连接。',
    disconnected: true,
  );

  static void configure(List<String> arguments) {
    final root = arguments.indexOf('--runtime-root');
    if (root >= 0 && root + 1 < arguments.length) {
      _applicationDirectory = Directory(arguments[root + 1]).absolute.path;
    }
    final nonce = arguments.indexOf('--update-nonce');
    if (nonce >= 0 && nonce + 1 < arguments.length) {
      updateNonce = arguments[nonce + 1];
    }
  }

  static Future<StudioBridge> open() async {
    final directory = applicationDirectory;
    return StudioBridge._(
      await Process.start('$directory\\bridge\\RoutingBridge.exe', [
        '--attach',
        '$directory\\bridge\\workspace\\workspace.json',
      ]),
    );
  }

  Future<Json> send(String command, [Json parameters = const {}]) async {
    if (_disconnected.isCompleted || _inputClosed) throw _connectionLost;
    final id = ++_sequence;
    try {
      _process.stdin.writeln(
        jsonEncode({'id': id, 'command': command, ...parameters}),
      );
    } on IOException {
      _disconnect();
      throw _connectionLost;
    } on StateError {
      _disconnect();
      throw _connectionLost;
    }
    final result = Completer<Json>();
    _pending[id] = result;
    try {
      return await result.future.timeout(
        Duration(seconds: command == 'closeRuntime' ? 30 : 12),
        onTimeout: () =>
            throw const BridgeFailure('工作区响应较慢，正在等待恢复。', transient: true),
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
    if (_disconnected.isCompleted) return;
    _disconnected.complete();
    for (final request in _pending.values) {
      request.completeError(_connectionLost);
    }
    _pending.clear();
  }

  Future<void> closeGracefully() async {
    if (!_hostClosed) {
      final response = await send('closeRuntime');
      if (response['error'] case final String error) {
        throw BridgeFailure(
          error,
          recoveryUnconfirmed:
              (response['state'] as Json?)?['recoveryIssue'] != null,
        );
      }
      _hostClosed = true;
    }
    await detachUi();
  }

  Future<void> detachUi() async {
    if (!_inputClosed) {
      _inputClosed = true;
      try {
        await _process.stdin.close();
      } on IOException {
        // 连接代理可能已随宿主结束，最终退出码负责报告结果。
      }
    }
    final int result;
    try {
      result = await _process.exitCode.timeout(const Duration(seconds: 30));
    } on TimeoutException {
      throw const BridgeFailure('后台仍在关闭连接并恢复网络设置，请稍后重试退出。');
    }
    if (result != 0) {
      throw _hostClosed
          ? const BridgeFailure('未能确认网络宿主已正常完成收尾。请重新连接核对状态。')
          : const BridgeFailure('界面连接未正常结束，网络宿主的状态需要重新核对。');
    }
  }

  Future<void> closeForRecovery() async {
    final answer = await send('closeRuntimeForRecovery');
    if (answer['error'] case final String error) throw BridgeFailure(error);
    await detachUi();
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
  const BridgeFailure(
    this.message, {
    this.recoveryUnconfirmed = false,
    this.transient = false,
    this.disconnected = false,
  });
  final String message;
  final bool recoveryUnconfirmed;
  final bool transient;
  final bool disconnected;
}
