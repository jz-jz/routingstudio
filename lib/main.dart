import 'dart:async';
import 'dart:io';
import 'dart:ui' show AppExitResponse, AppExitType;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'bridge.dart';
import 'mobile_studio.dart';
import 'studio.dart';

void main() => runApp(
  Platform.isAndroid ? const MobileRoutingStudio() : const RoutingStudio(),
);

class RoutingStudio extends StatefulWidget {
  const RoutingStudio({super.key, this.transport});
  final Future<Json> Function(String, Json)? transport;

  @override
  State<RoutingStudio> createState() => _RoutingStudioState();
}

class _RoutingStudioState extends State<RoutingStudio> {
  StudioBridge? bridge;
  Timer? timer;
  AppLifecycleListener? lifecycle;
  final navigator = GlobalKey<NavigatorState>();
  Json state = const {};
  String? issue;
  bool requesting = false;
  bool polling = false;
  bool closing = false;
  String? automaticUpdateAttempt;
  DateTime nextAutomaticCheck = DateTime.now().add(const Duration(hours: 24));
  int page = 0;

  @override
  void initState() {
    super.initState();
    if (Platform.isWindows) {
      lifecycle = AppLifecycleListener(onExitRequested: _confirmExit);
    }
    if (Platform.isWindows || widget.transport != null) unawaited(_connect());
  }

  Future<void> _connect() async {
    try {
      if (widget.transport == null) {
        final connection = await StudioBridge.open();
        if (!mounted) {
          connection.dispose();
          return;
        }
        bridge = connection;
      }
      await _poll();
      if (mounted && issue == null && state['update'] is Json) {
        await WidgetsBinding.instance.endOfFrame;
        if (!mounted) return;
        final response = await _send('completeUpdateStartup', const {});
        if (mounted) setState(() => state = response['state'] as Json);
      }
      if (mounted && issue == null) {
        timer = Timer.periodic(const Duration(milliseconds: 450), (_) {
          final update = state['update'] as Json?;
          if (!closing &&
              !requesting &&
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
          if (state['running'] == true ||
              state['busy'] == true ||
              state['checkingExit'] == true ||
              (state['update'] as Json?)?['busy'] == true ||
              activeAccount) {
            unawaited(_poll());
          }
        });
      }
    } on ProcessException {
      if (mounted) setState(() => issue = '找不到工作区组件。请解压完整的 Windows 便携包。');
    }
  }

  Future<Json> _send(String command, Json parameters) =>
      widget.transport?.call(command, parameters) ??
      bridge!.send(command, parameters);

  Future<List<String>> _readClashRules(int offset) async {
    if (issue case final error?) throw BridgeFailure(error);
    final answer = await _send('readClashRules', {'offset': offset});
    if (answer['error'] case final String error) throw BridgeFailure(error);
    return (answer['importedRules'] as List).cast<String>();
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
        setState(() => state = answer['state'] as Json);
        _scheduleAutomaticUpdate();
      }
    } on BridgeFailure catch (error) {
      timer?.cancel();
      if (mounted) setState(() => issue = error.message);
    } finally {
      polling = false;
    }
  }

  Future<String?> _command(String command, [Json parameters = const {}]) async {
    if (command == 'installUpdate' && !parameters.containsKey('processId')) {
      await _installUpdate();
      return null;
    }
    if (requesting) return '请等待上一个操作完成。';
    if (issue != null) return issue;
    setState(() => requesting = true);
    try {
      final response = await _send(command, parameters);
      if (mounted) setState(() => state = response['state'] as Json);
      return response['error'] as String?;
    } on BridgeFailure catch (error) {
      if (mounted) setState(() => issue = error.message);
      return error.message;
    } finally {
      if (mounted) setState(() => requesting = false);
    }
  }

  void _scheduleAutomaticUpdate() {
    final update = state['update'] as Json?;
    if (closing ||
        requesting ||
        update?['automatic'] != true ||
        update?['ready'] != true ||
        state['running'] == true ||
        state['busy'] == true ||
        state['checkingExit'] == true ||
        state['dirty'] == true ||
        state['clashImportPreview'] != null) {
      return;
    }
    final accounts = state['uniVpn'] as Json?;
    final activeAccount = ((accounts?['gateways'] as List?) ?? const [])
        .cast<Json>()
        .any(
          (gateway) => switch ((gateway['connection'] as Json?)?['status']) {
            'armed' ||
            'connecting' ||
            'waitingOtp' ||
            'authenticated' ||
            'disconnecting' => true,
            _ => gateway['checkingServer'] == true,
          },
        );
    final latest = update?['latestVersion'] as String?;
    if (activeAccount || latest == null || automaticUpdateAttempt == latest) {
      return;
    }
    automaticUpdateAttempt = latest;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) unawaited(_installUpdate(automatic: true));
    });
  }

  Future<void> _installUpdate({bool automatic = false}) async {
    if (closing || requesting || (state['update'] as Json?)?['ready'] != true) {
      return;
    }
    if (automatic &&
        (state['running'] == true ||
            state['busy'] == true ||
            state['dirty'] == true)) {
      return;
    }
    final context = navigator.currentContext;
    if (context == null) return;
    if (!automatic) {
      final proceed = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: const Text('重启并更新？'),
          content: Text(
            state['dirty'] == true
                ? '先保存当前规则，再关闭连接并更新。网络恢复确认后才会替换程序，工作区设置会保留。'
                : '将先关闭本工作台的连接并确认网络恢复，再更新和重新打开。工作区设置会保留。',
          ),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(context, false),
              child: const Text('取消'),
            ),
            FilledButton(
              onPressed: () => Navigator.pop(context, true),
              child: const Text('重启并更新'),
            ),
          ],
        ),
      );
      if (proceed != true || !mounted) return;
    }
    setState(() => closing = true);
    var inputClosed = false;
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
      final error = await _command('installUpdate', {
        'processId': pid,
        'automatic': automatic,
      });
      if (error != null) throw BridgeFailure(error);
      timer?.cancel();
      inputClosed = true;
      await bridge?.closeGracefully();
      if (widget.transport == null) {
        await ServicesBinding.instance.exitApplication(AppExitType.required);
      }
    } on BridgeFailure catch (error) {
      if (mounted) {
        if (inputClosed) setState(() => issue = error.message);
        if (context.mounted) {
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(SnackBar(content: Text(error.message)));
        }
      }
    } finally {
      if (mounted) setState(() => closing = false);
    }
  }

  Future<AppExitResponse> _confirmExit() async {
    if (closing || requesting) return AppExitResponse.cancel;
    final context = navigator.currentContext;
    if (context == null) return AppExitResponse.cancel;
    closing = true;
    try {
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
    }
  }

  Future<AppExitResponse> _finishExit() async {
    timer?.cancel();
    try {
      await bridge?.closeGracefully();
      return AppExitResponse.exit;
    } on BridgeFailure catch (error) {
      final context = navigator.currentContext;
      if (context == null || !context.mounted) return AppExitResponse.cancel;
      setState(() => issue = error.message);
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
              child: Text(error.recoveryUnconfirmed ? '退出，稍后重新检查' : '退出，稍后清理'),
            ),
          ],
        ),
      );
      return leave == true ? AppExitResponse.exit : AppExitResponse.cancel;
    }
  }

  @override
  void dispose() {
    lifecycle?.dispose();
    timer?.cancel();
    bridge?.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final supported = Platform.isWindows || widget.transport != null;
    return MaterialApp(
      title: 'RoutingStudio',
      navigatorKey: navigator,
      debugShowCheckedModeBanner: false,
      theme: studioTheme(),
      home: Studio(
        page: page,
        onNavigate: (value) => setState(() => page = value),
        snapshot: state,
        working: requesting || closing,
        platformNotice:
            issue ?? (supported ? null : '本机代理驱动尚未接入此平台；不会启用系统 VPN。'),
        command: _command,
        readClashRules: _readClashRules,
        readApplications: _readApplications,
      ),
    );
  }
}
