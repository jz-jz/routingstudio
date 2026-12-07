import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'app_maintenance.dart';

class MobileMaintenancePage extends StatefulWidget {
  const MobileMaintenancePage({super.key});

  @override
  State<MobileMaintenancePage> createState() => _MobileMaintenancePageState();
}

class _MobileMaintenancePageState extends State<MobileMaintenancePage> {
  static const _channel = MethodChannel('routingstudio/app_maintenance');
  Map<String, dynamic> _update = {};
  Map<String, dynamic>? _startup;
  bool _loaded = false;
  bool _pending = false;
  String? _error;

  @override
  void initState() {
    super.initState();
    _channel.setMethodCallHandler((call) async {
      if (call.method == 'maintenanceState') _receive(call.arguments);
    });
    unawaited(_command('snapshot'));
  }

  @override
  void dispose() {
    _channel.setMethodCallHandler(null);
    super.dispose();
  }

  void _receive(Object? value) {
    if (!mounted) return;
    final data = value as Map<Object?, Object?>;
    setState(() {
      _update = (data['update'] as Map<Object?, Object?>)
          .cast<String, dynamic>();
      _startup = (data['startup'] as Map<Object?, Object?>)
          .cast<String, dynamic>();
      _loaded = true;
    });
  }

  Future<void> _command(
    String command, [
    Map<String, Object?> arguments = const {},
  ]) async {
    if (_pending) return;
    setState(() {
      _pending = true;
      _error = null;
    });
    try {
      final value = await _channel.invokeMapMethod<String, Object?>(
        command,
        arguments,
      );
      _receive(value!);
    } on PlatformException catch (error) {
      if (mounted) {
        setState(() => _error = error.message ?? '操作未完成，请重试。');
      }
    } on MissingPluginException {
      if (mounted) {
        setState(() => _error = '应用维护组件不可用，请检查安装包。');
      }
    } finally {
      if (mounted) setState(() => _pending = false);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('应用更新与启动')),
    body: SafeArea(
      child: Center(
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 620),
          child: ListView(
            padding: const EdgeInsets.fromLTRB(16, 12, 16, 24),
            children: [
              if (_error != null) ...[
                Text(
                  _error!,
                  style: TextStyle(color: Theme.of(context).colorScheme.error),
                ),
                const SizedBox(height: 12),
              ],
              if (!_loaded && !_pending)
                OutlinedButton(
                  onPressed: () => _command('snapshot'),
                  child: const Text('重新读取设置'),
                ),
              AppMaintenance(
                update: _update,
                startup: _startup,
                command: _command,
                enabled: _loaded && !_pending,
                android: true,
              ),
              const SizedBox(height: 14),
              const Text(
                '安装更新始终需要 Android 系统确认。分流运行或状态未知时不会发起安装；开机恢复默认关闭，只使用已保存并授权的应用范围与配置。',
              ),
            ],
          ),
        ),
      ),
    ),
  );
}
