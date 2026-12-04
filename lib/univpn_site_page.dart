import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'routing_design.dart';

class UniVpnSitePage extends StatefulWidget {
  const UniVpnSitePage({required this.channel, super.key});

  final MethodChannel channel;

  @override
  State<UniVpnSitePage> createState() => _UniVpnSitePageState();
}

class _UniVpnSitePageState extends State<UniVpnSitePage> {
  final _username = TextEditingController();
  String? _host;
  int? _port;
  String? _notice;
  bool _busy = false;
  bool _dirty = false;

  @override
  void initState() {
    super.initState();
    unawaited(_run('loadUniVpnSite'));
  }

  @override
  void dispose() {
    _username.dispose();
    super.dispose();
  }

  Future<void> _run(String method, [Map<String, Object?>? arguments]) async {
    setState(() {
      _busy = true;
      _notice = null;
    });
    try {
      final site = await widget.channel.invokeMapMethod<String, Object?>(
        method,
        arguments,
      );
      if (!mounted || site == null) return;
      _username.text = site['username'] as String? ?? '';
      setState(() {
        _host = site['host'] as String;
        _port = site['port'] as int;
        _dirty = method == 'chooseUniVpnSite';
        _notice = switch (method) {
          'chooseUniVpnSite' when _username.text.isEmpty =>
            '配置未包含可用的用户名，可以手动填写。确认后再保存。',
          'chooseUniVpnSite' => '已预填用户名，请确认后保存。',
          'saveUniVpnSite' => '已保存在本机，未发起连接。',
          _ => null,
        };
      });
    } on PlatformException catch (error) {
      if (!mounted) return;
      setState(() {
        _notice = switch (error.code) {
          'univpn_invalid' when method == 'saveUniVpnSite' => '用户名格式无效，原记录未更改。',
          'univpn_invalid' => '无法读取站点。请选包含有效网关和端口的 UniVPN INI，原记录未更改。',
          'picker_unavailable' => '此设备没有可用的系统文件选择器。',
          'univpn_save_failed' => '保存失败，请检查应用存储空间。',
          _ => '操作未完成，请重试。',
        };
      });
    } on MissingPluginException {
      if (mounted) setState(() => _notice = '当前安装包不支持 UniVPN 站点导入。');
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final host = _host;
    final theme = Theme.of(context);
    final colors = theme.colorScheme;
    return Scaffold(
      appBar: AppBar(title: const Text('UniVPN 账号')),
      body: SafeArea(
        child: Center(
          child: ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 620),
            child: ListView(
              padding: const EdgeInsets.all(16),
              children: [
                Card(
                  child: Padding(
                    padding: const EdgeInsets.all(16),
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.stretch,
                      children: [
                        Row(
                          children: [
                            const RoutingIconTile(Icons.business_outlined),
                            const SizedBox(width: 10),
                            Expanded(
                              child: Text(
                                '站点文件',
                                style: theme.textTheme.titleMedium?.copyWith(
                                  fontWeight: FontWeight.w700,
                                ),
                              ),
                            ),
                          ],
                        ),
                        const SizedBox(height: 12),
                        Text(
                          '选择 UniVPN 导出的站点文件，仅保存网关、端口和用户名。不导入密码，也不会发起登录。',
                          style: theme.textTheme.bodyMedium?.copyWith(
                            color: colors.onSurfaceVariant,
                          ),
                        ),
                        const SizedBox(height: 14),
                        OutlinedButton.icon(
                          onPressed: _busy
                              ? null
                              : () => _run('chooseUniVpnSite'),
                          icon: const Icon(Icons.file_open_outlined),
                          label: const Text('选择 INI 文件'),
                        ),
                      ],
                    ),
                  ),
                ),
                if (_busy)
                  const Padding(
                    padding: EdgeInsets.only(top: 12),
                    child: LinearProgressIndicator(),
                  ),
                if (host != null) ...[
                  const SizedBox(height: 12),
                  Card(
                    child: Padding(
                      padding: const EdgeInsets.all(16),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.stretch,
                        children: [
                          Text(
                            '账号信息',
                            style: theme.textTheme.titleMedium?.copyWith(
                              fontWeight: FontWeight.w700,
                            ),
                          ),
                          const SizedBox(height: 6),
                          Text(
                            '网关',
                            style: theme.textTheme.bodySmall?.copyWith(
                              color: colors.onSurfaceVariant,
                            ),
                          ),
                          const SizedBox(height: 4),
                          SelectableText(
                            host,
                            key: const ValueKey('univpn-gateway'),
                          ),
                          const SizedBox(height: 8),
                          SelectableText('端口：$_port'),
                          const SizedBox(height: 12),
                          TextField(
                            controller: _username,
                            enabled: !_busy,
                            autocorrect: false,
                            enableSuggestions: false,
                            maxLength: 128,
                            decoration: const InputDecoration(
                              labelText: '用户名（可选）',
                              counterText: '',
                            ),
                            onChanged: (_) => setState(() => _dirty = true),
                          ),
                          const SizedBox(height: 12),
                          FilledButton(
                            onPressed: _busy || !_dirty
                                ? null
                                : () => _run('saveUniVpnSite', {
                                    'host': host,
                                    'port': _port,
                                    'username': _username.text,
                                  }),
                            child: const Text('保存到本机'),
                          ),
                        ],
                      ),
                    ),
                  ),
                ],
                if (_notice case final notice?)
                  Padding(
                    padding: const EdgeInsets.only(top: 12, left: 4, right: 4),
                    child: Semantics(liveRegion: true, child: Text(notice)),
                  ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}
