import 'dart:async';
import 'dart:io';
import 'dart:ui' show AppExitResponse, AppExitType;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'bridge.dart';
import 'mobile_studio.dart';
import 'studio.dart';

void main(List<String> arguments) {
  StudioBridge.configure(arguments);
  runApp(
    Platform.isAndroid ? const MobileRoutingStudio() : const RoutingStudio(),
  );
}

class RoutingStudio extends StatefulWidget {
  const RoutingStudio({super.key, this.transport});
  final Future<Json> Function(String, Json)? transport;

  @override
  State<RoutingStudio> createState() => _RoutingStudioState();
}

class _RoutingStudioState extends State<RoutingStudio> {
  static const _lifecycleChannel = MethodChannel('routingstudio/lifecycle');
  StudioBridge? bridge;
  Timer? timer;
  AppLifecycleListener? lifecycle;
  final navigator = GlobalKey<NavigatorState>();
  late final _theme = studioTheme();
  Json state = const {};
  String? issue;
  bool connecting = false;
  bool reconnectAvailable = false;
  bool awaitingSnapshot = true;
  bool startupAcknowledged = false;
  bool startupComplete = false;
  bool candidateShown = false;
  bool candidateReconnectAttempted = false;
  bool requesting = false;
  bool polling = false;
  bool closing = false;
  bool installing = false;
  int idlePollTicks = 0;
  String? automaticUpdateAttempt;
  DateTime nextAutomaticCheck = DateTime.now().add(const Duration(hours: 24));
  int page = 0;

  String? get _workspaceNotice =>
      issue ??
      (awaitingSnapshot && state.isNotEmpty ? '工作区响应较慢，正在重新读取状态。' : null);

  @override
  void initState() {
    super.initState();
    if (Platform.isWindows) {
      lifecycle = AppLifecycleListener(onExitRequested: _confirmExit);
      _lifecycleChannel.setMethodCallHandler((call) async {
        if (call.method != 'requestExit') {
          throw MissingPluginException(call.method);
        }
        return await _confirmExit() == AppExitResponse.exit;
      });
    }
    if (Platform.isWindows || widget.transport != null) {
      timer = Timer.periodic(const Duration(milliseconds: 450), (_) => _tick());
      unawaited(_connect());
    }
  }

  Future<void> _connect() async {
    if (connecting || closing) return;
    setState(() => connecting = true);
    try {
      if (widget.transport == null) {
        final connection = await StudioBridge.open();
        if (!mounted) {
          connection.dispose();
          return;
        }
        final previous = bridge;
        bridge = connection;
        previous?.dispose();
        unawaited(
          connection.disconnected.then((_) {
            if (identical(bridge, connection)) {
              _connectionFailed('工作区连接已中断，可以重新连接。');
            }
          }),
        );
      }
      setState(() {
        issue = null;
        reconnectAvailable = false;
        awaitingSnapshot = true;
      });
      await _poll();
    } on ProcessException {
      _connectionFailed('无法启动工作区连接。请检查 Windows 便携包是否完整。');
    } finally {
      if (mounted) setState(() => connecting = false);
    }
  }

  void _connectionFailed(String message) {
    if (!mounted || closing) return;
    setState(() {
      issue = message;
      reconnectAvailable = true;
    });
  }

  void _tick() {
    if (closing || requesting || connecting) return;
    if (issue != null) {
      if (candidateShown &&
          !startupComplete &&
          reconnectAvailable &&
          !candidateReconnectAttempted) {
        candidateReconnectAttempted = true;
        unawaited(_connect());
      }
      return;
    }

    final update = state['update'] as Json?;
    if (startupComplete &&
        !awaitingSnapshot &&
        state['busy'] != true &&
        update?['automatic'] == true &&
        update?['busy'] != true &&
        DateTime.now().isAfter(nextAutomaticCheck)) {
      nextAutomaticCheck = DateTime.now().add(const Duration(hours: 24));
      unawaited(_command('checkUpdate'));
      return;
    }
    final accounts = state['uniVpn'] as Json?;
    final activeAccount = ((accounts?['gateways'] as List?) ?? const [])
        .cast<Json>()
        .any(
          (gateway) =>
              gateway['checkingServer'] == true ||
              switch ((gateway['connection'] as Json?)?['status']) {
                'armed' ||
                'connecting' ||
                'waitingOtp' ||
                'authenticated' ||
                'disconnecting' => true,
                _ => false,
              },
        );
    if (awaitingSnapshot ||
        !startupComplete ||
        state['running'] == true ||
        state['busy'] == true ||
        state['discovering'] == true ||
        state['checkingExit'] == true ||
        update?['busy'] == true ||
        activeAccount ||
        ++idlePollTicks >= 12) {
      idlePollTicks = 0;
      unawaited(_poll());
      return;
    }
    _scheduleAutomaticUpdate();
  }

  Future<Json> _send(String command, Json parameters) =>
      widget.transport?.call(command, parameters) ??
      bridge!.send(command, parameters);

  Future<List<Json>> _readImportedRules(int offset, String? revision) async {
    if (issue case final error?) throw BridgeFailure(error);
    final answer = await _send('readClashRules', {
      'offset': offset,
      'revision': ?revision,
    });
    if (answer['error'] case final String error) throw BridgeFailure(error);
    final states = answer['importedRuleStates'] as List?;
    if (states != null) return states.cast<Json>();
    // 旧宿主只返回文本，界面显示列表但不提供可写开关。
    return [
      for (final (index, text) in (answer['importedRules'] as List).indexed)
        {'index': offset + index, 'text': text, 'enabled': true},
    ];
  }

  Future<Json> _readTrace(String flowId, int after) async {
    final answer = await _send('readTrace', {'flowId': flowId, 'after': after});
    if (answer['error'] case final String error) throw BridgeFailure(error);
    return answer['trace'] as Json;
  }

  Future<List<Json>> _readApplications() async {
    final answer = await _send('applications', const {});
    if (answer['error'] case final String error) throw BridgeFailure(error);
    return (answer['applications'] as List).map((item) {
      final application = item as Json;
      return {'name': application['Name'], 'process': application['Process']};
    }).toList();
  }

  Future<void> _poll() async {
    if (polling || requesting) return;
    polling = true;
    try {
      final answer = await _send('state', const {});
      if (mounted && !requesting) {
        if (answer['error'] case final String error) {
          _connectionFailed(error);
          return;
        }
        setState(() {
          state = answer['state'] as Json;
          awaitingSnapshot = false;
        });
        final runtime = state['runtime'] as Json?;
        final activeUi = runtime?['activeUiProcessId'] as int? ?? 0;
        if (!closing &&
            bridge != null &&
            activeUi > 0 &&
            activeUi != pid &&
            runtime?['replacedUiProcessId'] == pid) {
          closing = true;
          try {
            await bridge!.detachUi();
            timer?.cancel();
            await ServicesBinding.instance.exitApplication(
              AppExitType.required,
            );
          } finally {
            closing = false;
          }
          return;
        }
        if (!startupComplete && !closing) await _completeStartup();
        _scheduleAutomaticUpdate();
      }
    } on BridgeFailure catch (error) {
      if (error.disconnected) {
        _connectionFailed(error.message);
      } else if (error.transient && mounted) {
        // 超时不能证明代理仍在运行或已经停止，只重读状态，不重发操作。
        setState(() => awaitingSnapshot = true);
      } else if (mounted) {
        setState(() => issue = error.message);
      }
    } finally {
      polling = false;
    }
  }

  Future<void> _completeStartup() async {
    if (state['update'] is Json) {
      await WidgetsBinding.instance.endOfFrame;
      if (!mounted || closing || issue != null) return;
      if (!startupAcknowledged) {
        final response = await _send('completeUpdateStartup', const {});
        if (response['error'] case final String error) {
          throw BridgeFailure(error);
        }
        if (!mounted) return;
        setState(() => state = response['state'] as Json);
        startupAcknowledged = true;
      }
      if (StudioBridge.updateNonce case final nonce?) {
        if (!candidateShown) {
          const chrome = MethodChannel('routingstudio/window_chrome');
          try {
            final protocol = await chrome.invokeMethod<int>('prepareHotUi');
            if (protocol != 1) {
              throw const BridgeFailure('新版窗口不支持本次界面切换。');
            }
            await chrome.invokeMethod<void>('showAfterUpdate');
          } on PlatformException {
            throw const BridgeFailure('新版窗口未能显示，当前版本继续运行。');
          } on MissingPluginException {
            throw const BridgeFailure('新版窗口不支持本次界面切换。');
          }
          candidateShown = true;
        }
        // 回包丢失后先读取宿主的接管结果。同一事务可重复确认。
        if ((state['runtime'] as Json?)?['activeUiProcessId'] != pid) {
          final response = await _send('confirmHotUpdate', {
            'nonce': nonce,
            'processId': pid,
          });
          if (response['error'] case final String error) {
            throw BridgeFailure(error);
          }
          if (!mounted) return;
          setState(() => state = response['state'] as Json);
        }
      }
    }
    if (mounted) setState(() => startupComplete = true);
  }

  Future<String?> _command(String command, [Json parameters = const {}]) async {
    if (_workspaceNotice case final error?) return error;
    if (command == 'installUpdate' && !parameters.containsKey('processId')) {
      await _installUpdate();
      return null;
    }
    if (requesting) return '请等待上一个操作完成。';
    setState(() => requesting = true);
    try {
      final response = await _send(command, parameters);
      if (mounted) setState(() => state = response['state'] as Json);
      return response['error'] as String?;
    } on BridgeFailure catch (error) {
      if (error.disconnected) _connectionFailed(error.message);
      if (error.transient && mounted) {
        setState(() => awaitingSnapshot = true);
        return '操作回执超时，请核对最新状态。';
      }
      return error.message;
    } finally {
      if (mounted) setState(() => requesting = false);
    }
  }

  void _scheduleAutomaticUpdate() {
    final update = state['update'] as Json?;
    if (!startupComplete ||
        awaitingSnapshot ||
        issue != null ||
        closing ||
        requesting ||
        installing ||
        update?['automatic'] != true ||
        update?['ready'] != true ||
        state['busy'] == true ||
        state['dirty'] == true ||
        state['clashImportPreview'] != null ||
        navigator.currentState?.canPop() != false) {
      return;
    }
    final latest = update?['latestVersion'] as String?;
    if (latest == null || automaticUpdateAttempt == latest) {
      return;
    }
    unawaited(_installUpdate(automatic: true));
  }

  Future<void> _installUpdate({bool automatic = false}) async {
    if (closing ||
        installing ||
        requesting ||
        issue != null ||
        (state['update'] as Json?)?['ready'] != true) {
      return;
    }
    final context = navigator.currentContext;
    if (context == null) return;
    if (automatic) {
      // 根导航栈上的对话框与底部弹层可能仍持有未提交的草稿。
      if (navigator.currentState!.canPop()) return;
      automaticUpdateAttempt =
          (state['update'] as Json)['latestVersion'] as String;
    }
    setState(() => installing = true);
    try {
      if (state['dirty'] == true) {
        final error = await _command('saveRules');
        if (error != null) throw BridgeFailure(error);
        final deadline = DateTime.now().add(const Duration(seconds: 30));
        while (state['busy'] == true && DateTime.now().isBefore(deadline)) {
          await Future<void>.delayed(const Duration(milliseconds: 450));
          await _poll();
        }
      }
      final error = await _command('installUpdate', {'processId': pid});
      if (error != null) throw BridgeFailure(error);
    } on BridgeFailure catch (error) {
      if (mounted) {
        if (context.mounted) {
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(SnackBar(content: Text(error.message)));
        }
      }
    } finally {
      if (mounted) setState(() => installing = false);
    }
  }

  Future<AppExitResponse> _confirmExit() async {
    if (closing || requesting || connecting) return AppExitResponse.cancel;
    final context = navigator.currentContext;
    if (context == null) return AppExitResponse.cancel;
    closing = true;
    try {
      if (StudioBridge.updateNonce != null && !startupComplete) {
        // 尚未接管的候选窗口退出时只断开自己的连接。
        bridge?.dispose();
        timer?.cancel();
        return AppExitResponse.exit;
      }
      if (state['dirty'] != true) return await _finishExit();
      final choice = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: const Text('保存分流规则？'),
          content: const Text('有未保存的修改。保存后，下次打开时会恢复。'),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(context),
              child: const Text('取消'),
            ),
            TextButton(
              onPressed: () => Navigator.pop(context, false),
              child: const Text('不保存'),
            ),
            FilledButton(
              onPressed: () => Navigator.pop(context, true),
              child: const Text('保存'),
            ),
          ],
        ),
      );
      if (choice == null) return AppExitResponse.cancel;
      if (!choice) return await _finishExit();
      final error = await _command('saveRules');
      if (error == null && state['dirty'] != true) {
        return await _finishExit();
      }
      if (context.mounted) {
        await showDialog<void>(
          context: context,
          builder: (context) => AlertDialog(
            title: const Text('规则未保存'),
            content: Text(error ?? state['message'] as String? ?? '请检查目标位置。'),
            actions: [
              TextButton(
                onPressed: () => Navigator.pop(context),
                child: const Text('返回'),
              ),
            ],
          ),
        );
      }
      return AppExitResponse.cancel;
    } finally {
      closing = false;
      if (timer?.isActive == true && bridge?.isDisconnected == true) {
        _connectionFailed('工作区连接已中断，可以重新连接。');
      }
    }
  }

  Future<AppExitResponse> _finishExit() async {
    try {
      final connection = bridge;
      if (connection == null) {
        throw const BridgeFailure('工作区未连接，无法确认后台是否已完成收尾。');
      }
      await connection.closeGracefully();
      timer?.cancel();
      return AppExitResponse.exit;
    } on BridgeFailure catch (error) {
      final context = navigator.currentContext;
      if (context == null || !context.mounted) return AppExitResponse.cancel;
      await _poll();
      if (!context.mounted) return AppExitResponse.cancel;
      final leave = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: Text(error.recoveryUnconfirmed ? '网络恢复尚未确认' : '应用收尾未完成'),
          content: Text(error.message),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(context, false),
              child: const Text('返回查看'),
            ),
            TextButton(
              onPressed: () => Navigator.pop(context, true),
              child: Text(error.recoveryUnconfirmed ? '退出并转交后台恢复' : '退出，稍后清理'),
            ),
          ],
        ),
      );
      if (leave == true && error.recoveryUnconfirmed && bridge != null) {
        try {
          await bridge!.closeForRecovery();
          timer?.cancel();
        } on BridgeFailure catch (recoveryError) {
          if (context.mounted) {
            ScaffoldMessenger.of(
              context,
            ).showSnackBar(SnackBar(content: Text(recoveryError.message)));
          }
          return AppExitResponse.cancel;
        }
      }
      if (leave != true) return AppExitResponse.cancel;
      timer?.cancel();
      return AppExitResponse.exit;
    }
  }

  @override
  void dispose() {
    if (Platform.isWindows) _lifecycleChannel.setMethodCallHandler(null);
    lifecycle?.dispose();
    timer?.cancel();
    final connection = bridge;
    bridge = null;
    connection?.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final supported = Platform.isWindows || widget.transport != null;
    return MaterialApp(
      title: 'RoutingStudio',
      navigatorKey: navigator,
      debugShowCheckedModeBanner: false,
      theme: _theme,
      builder: (context, child) => reconnectAvailable
          ? Column(
              children: [
                Expanded(child: child!),
                Material(
                  child: SafeArea(
                    top: false,
                    minimum: const EdgeInsets.symmetric(
                      horizontal: 24,
                      vertical: 8,
                    ),
                    child: Align(
                      alignment: Alignment.centerRight,
                      child: FilledButton(
                        onPressed: connecting ? null : _connect,
                        child: Text(connecting ? '正在重新连接…' : '重新连接'),
                      ),
                    ),
                  ),
                ),
              ],
            )
          : child!,
      home: Studio(
        page: page,
        onNavigate: (value) => setState(() => page = value),
        snapshot: state,
        working:
            requesting ||
            closing ||
            connecting ||
            awaitingSnapshot ||
            !startupComplete ||
            installing,
        platformNotice:
            _workspaceNotice ??
            (supported ? null : '本机代理驱动尚未接入此平台；不会启用系统 VPN。'),
        command: _command,
        readImportedRules: _readImportedRules,
        readApplications: _readApplications,
        readTrace: _readTrace,
      ),
    );
  }
}
