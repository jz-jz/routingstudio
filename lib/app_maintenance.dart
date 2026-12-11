import 'package:flutter/material.dart';

import 'routing_design.dart';

typedef MaintenanceCommand =
    Future<void> Function(String, [Map<String, Object?>]);

class AppMaintenance extends StatelessWidget {
  const AppMaintenance({
    super.key,
    required this.update,
    required this.command,
    required this.enabled,
    this.canRecheckRecovery = false,
    this.startup,
    this.android = false,
  });

  final Map<String, dynamic> update;
  final Map<String, dynamic>? startup;
  final MaintenanceCommand command;
  final bool enabled;
  final bool canRecheckRecovery;
  final bool android;

  @override
  Widget build(BuildContext context) {
    final phase = update['status'] as String? ?? 'idle';
    final busy = update['busy'] == true;
    final ready = update['ready'] == true;
    final latest = update['latestVersion'] as String?;
    final bytes = update['bytes'] as int? ?? 0;
    final total = update['total'] as int? ?? 0;
    final error = update['error'] as String?;
    final label =
        update['message'] as String? ??
        switch (phase) {
          'checking' => '正在检查最新版本…',
          'downloading' => '正在下载更新…',
          'preparing' => '正在校验和准备更新…',
          'applying' => '正在切换新版界面与核心，已有连接继续保持…',
          'ready' => android ? '更新已校验，等待系统确认安装。' : '更新已准备好。',
          'available' => '发现新版本 $latest',
          'current' => '已是最新版本',
          'error' => '更新未完成，可以重试。',
          _ => '从 RoutingStudio 官方 GitHub Release 检查更新。',
        };
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Card(
          margin: EdgeInsets.zero,
          child: Padding(
            padding: const EdgeInsets.all(18),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Text('应用更新', style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 6),
                Text(
                  '当前版本 ${update['currentVersion'] ?? '正在读取'}${latest == null ? '' : ' · 最新 $latest'}',
                ),
                const SizedBox(height: 10),
                Semantics(liveRegion: true, child: Text(error ?? label)),
                if (busy) ...[
                  const SizedBox(height: 10),
                  LinearProgressIndicator(
                    value: total > 0 ? bytes / total : null,
                  ),
                  if (total > 0)
                    Text(
                      '${(bytes / 1048576).toStringAsFixed(1)} / ${(total / 1048576).toStringAsFixed(1)} MiB',
                    ),
                ],
                const SizedBox(height: 10),
                Wrap(
                  spacing: 8,
                  runSpacing: 6,
                  children: [
                    OutlinedButton.icon(
                      key: const ValueKey('check-app-update'),
                      onPressed: canRecheckRecovery
                          ? () => command('recheckUpdateRecovery')
                          : enabled && !busy
                          ? () => command('checkUpdate')
                          : null,
                      icon: const Icon(Icons.refresh_rounded, size: 18),
                      label: Text(canRecheckRecovery ? '重新核验恢复' : '检查最新版本'),
                    ),
                    if (latest != null && !ready && !busy && phase != 'current')
                      FilledButton.icon(
                        key: const ValueKey('download-app-update'),
                        onPressed: enabled
                            ? () => command('downloadUpdate')
                            : null,
                        icon: const Icon(Icons.download_outlined, size: 18),
                        label: const Text('下载更新'),
                      ),
                    if (ready)
                      FilledButton.icon(
                        key: const ValueKey('apply-app-update'),
                        onPressed: enabled && update['installAllowed'] != false
                            ? () => command('installUpdate')
                            : null,
                        icon: const Icon(Icons.system_update_alt, size: 18),
                        label: Text(android ? '安装更新' : '立即热更新'),
                      ),
                    if (busy)
                      TextButton(
                        key: const ValueKey('cancel-app-update'),
                        onPressed: () => command('cancelUpdate'),
                        child: const Text('取消'),
                      ),
                  ],
                ),
                RoutingSwitchTile(
                  key: const ValueKey('automatic-app-update'),
                  contentPadding: EdgeInsets.zero,
                  title: const Text('自动更新'),
                  subtitle: Text(
                    android
                        ? '打开应用时检查并下载；前台且 VPN 停止时由 Android 确认安装。'
                        : '后台下载并校验，规则保存后自动热更新；已有连接保持，新连接使用新版核心。',
                  ),
                  value: update['automatic'] == true,
                  onChanged: enabled
                      ? (value) =>
                            command('setAutomaticUpdate', {'enabled': value})
                      : null,
                ),
              ],
            ),
          ),
        ),
        if (startup case final startup?) ...[
          const SizedBox(height: 14),
          Card(
            margin: EdgeInsets.zero,
            child: RoutingSwitchTile(
              key: const ValueKey('startup-enabled'),
              contentPadding: const EdgeInsets.symmetric(
                horizontal: 18,
                vertical: 8,
              ),
              title: Text(android ? '开机恢复 VPN' : '登录 Windows 时启动'),
              subtitle: Text(
                startup['error'] as String? ??
                    (android
                        ? '需已授权 VPN、保存配置并选择应用。检测到其他 VPN 时跳过。'
                        : '只打开工作台，系统分流仍需管理员授权。移动程序或被 Windows 停用后请检查启动应用设置。'),
              ),
              value: startup['enabled'] == true,
              onChanged: enabled && startup['available'] != false
                  ? (value) => command('setStartup', {'enabled': value})
                  : null,
            ),
          ),
        ],
      ],
    );
  }
}
