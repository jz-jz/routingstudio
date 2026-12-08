import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'routing_design.dart';

class UniVpnSitePage extends StatefulWidget {
  const UniVpnSitePage({
    required this.channel,
    this.android = false,
    super.key,
  });

  final MethodChannel channel;
  final bool android;

  @override
  State<UniVpnSitePage> createState() => _UniVpnSitePageState();
}

class _UniVpnSitePageState extends State<UniVpnSitePage> {
  final _username = TextEditingController();
  final _secret = TextEditingController();
  final _domain = TextEditingController();
  final _tlsName = TextEditingController();
  final _tunnelDns = TextEditingController();
  Timer? _poll;
  String _connection = 'disconnected';
  String? _connectionIssue;
  String? _pin;
  Future<void>? _statusRefresh;
  String? _operationNotice;
  String? _host;
  int? _port;
  String? _notice;
  bool _busy = false;
  bool _dirty = false;

  @override
  void initState() {
    super.initState();
    unawaited(_run('loadUniVpnSite'));
    if (widget.android) {
      unawaited(_refreshConnection());
      _poll = Timer.periodic(const Duration(seconds: 2), (_) {
        if (!_busy) unawaited(_refreshConnection());
      });
    }
  }

  @override
  void dispose() {
    _poll?.cancel();
    _secret.dispose();
    _domain.dispose();
    _tlsName.dispose();
    _tunnelDns.dispose();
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
      _secret.clear();
      _domain.clear();
      _tlsName.clear();
      _tunnelDns.clear();
      setState(() {
        _host = site['host'] as String;
        _port = site['port'] as int;
        _pin = site['pin'] as String?;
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

  Future<void> _refreshConnection() => _statusRefresh ??= _readConnection()
      .whenComplete(() => _statusRefresh = null);

  Future<void> _readConnection() async {
    try {
      final reply = await widget.channel.invokeMapMethod<String, Object?>(
        'uniStatus',
      );
      if (mounted && reply != null) _showConnection(reply);
    } on PlatformException {
      // 连接状态与保存站点共用服务通道，忙时由下一次轮询刷新。
    } on MissingPluginException {
      if (mounted) setState(() => _connection = 'tunnel_required');
    }
  }

  void _showConnection(Map<String, Object?> reply) {
    final next = reply['state'] as String? ?? 'disconnected';
    if (next == 'otp_required' && _connection != next) _secret.clear();
    setState(() {
      _connection = next;
      _connectionIssue = reply['issue'] as String?;
    });
  }

  Future<void> _operate(String method, {bool onDemand = false}) async {
    if (_busy) return;
    final needsSecret = method == 'uniStart' || method == 'uniOtp';
    final payload = <String, Object?>{
      if (needsSecret) ...{'secret': _secret.text, 'onDemand': onDemand},
      if (_domain.text.trim().isNotEmpty) 'domain': _domain.text.trim(),
      if (_tlsName.text.trim().isNotEmpty) 'tlsName': _tlsName.text.trim(),
      if (_tunnelDns.text.trim().isNotEmpty)
        'tunnelDns': _tunnelDns.text.trim(),
    };
    if (needsSecret) _secret.clear();
    setState(() {
      _busy = true;
      _operationNotice = null;
    });
    try {
      await _statusRefresh;
      if (!mounted) return;
      final reply = await widget.channel.invokeMapMethod<String, Object?>(
        method,
        payload,
      );
      if (!mounted || reply == null) return;
      _showConnection(reply);
      if (method == 'uniInspect') {
        final fingerprint = reply['sha256'] as String?;
        if (fingerprint == null) return;
        if (reply['systemTrusted'] == true && _pin == null) {
          setState(() => _operationNotice = '系统已信任此证书，无需固定。');
          return;
        }
        final confirmed = await showDialog<String>(
          context: context,
          builder: (_) => _ConfirmCertificate(fingerprint: fingerprint),
        );
        if (!mounted || confirmed == null) return;
        final pin = await widget.channel
            .invokeMethod<String>('confirmUniVpnCertificate', {
              'fingerprint': confirmed,
              if (_tlsName.text.trim().isNotEmpty)
                'tlsName': _tlsName.text.trim(),
            });
        if (mounted) {
          setState(() {
            _pin = pin;
            _operationNotice = '已为该网关固定证书。';
          });
        }
      }
    } on PlatformException catch (error) {
      if (mounted) {
        setState(() => _operationNotice = error.message ?? 'UniVPN 操作失败。');
      }
    } on MissingPluginException {
      if (mounted) setState(() => _operationNotice = '当前安装包不支持 UniVPN 连接。');
    } finally {
      payload.clear();
      if (mounted) setState(() => _busy = false);
    }
  }

  Widget _androidControls() {
    final active = {
      'connected',
      'armed',
      'connecting',
      'otp_required',
    }.contains(_connection);
    final otp = _connection == 'otp_required';
    final ready = !_busy && !_dirty && _connection != 'tunnel_required';
    final status = switch (_connection) {
      'connected' => '已连接',
      'armed' => '按需待命',
      'connecting' => '正在连接',
      'otp_required' => '输入验证码',
      'failed' => '连接失败',
      'tunnel_required' => '请先启动 Android 分流',
      _ => '未连接',
    };
    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text(status, style: Theme.of(context).textTheme.titleMedium),
            if (_connectionIssue case final issue?) Text(issue),
            if (_operationNotice case final notice?)
              Semantics(liveRegion: true, child: Text(notice)),
            if (_pin != null) const Text('已固定网关证书'),
            if (!active)
              ExpansionTile(
                title: const Text('认证选项'),
                tilePadding: EdgeInsets.zero,
                children: [
                  TextField(
                    controller: _domain,
                    enabled: !_busy,
                    autocorrect: false,
                    decoration: InputDecoration(
                      labelText: '认证域',
                      hintText: _host,
                    ),
                  ),
                  TextField(
                    controller: _tlsName,
                    enabled: !_busy,
                    autocorrect: false,
                    decoration: InputDecoration(
                      labelText: 'TLS 服务名',
                      hintText: _host,
                    ),
                  ),
                  TextField(
                    controller: _tunnelDns,
                    enabled: !_busy,
                    autocorrect: false,
                    decoration: const InputDecoration(
                      labelText: '隧道 DNS（可选）',
                      helperText:
                          '网关未分配 DNS 时，填写管理员提供的 IPv4 地址，多个用逗号分隔。仅本次连接使用。',
                      helperMaxLines: 3,
                    ),
                  ),
                ],
              ),
            if (!active && _connection == 'tunnel_required')
              Align(
                alignment: Alignment.centerLeft,
                child: TextButton(
                  onPressed: !_busy && !_dirty
                      ? () => _operate('uniInspect')
                      : null,
                  child: const Text('检查站点证书'),
                ),
              ),
            if (_connection != 'tunnel_required') ...[
              const SizedBox(height: 12),
              if (!active || otp)
                TextField(
                  controller: _secret,
                  enabled: ready,
                  obscureText: true,
                  autocorrect: false,
                  enableSuggestions: false,
                  maxLength: otp ? 32 : 4096,
                  decoration: InputDecoration(
                    labelText: otp ? '验证码' : '本次密码',
                    counterText: '',
                  ),
                  onChanged: (_) => setState(() {}),
                ),
              const SizedBox(height: 12),
              Wrap(
                spacing: 8,
                runSpacing: 8,
                children: [
                  if (otp)
                    FilledButton(
                      onPressed: ready && _secret.text.isNotEmpty
                          ? () => _operate('uniOtp')
                          : null,
                      child: const Text('提交验证码'),
                    ),
                  if (!active) ...[
                    FilledButton(
                      onPressed:
                          ready &&
                              _username.text.trim().isNotEmpty &&
                              _secret.text.isNotEmpty
                          ? () => _operate('uniStart')
                          : null,
                      child: const Text('手动连接'),
                    ),
                    OutlinedButton(
                      onPressed:
                          ready &&
                              _username.text.trim().isNotEmpty &&
                              _secret.text.isNotEmpty
                          ? () => _operate('uniStart', onDemand: true)
                          : null,
                      child: const Text('按需连接'),
                    ),
                    TextButton(
                      onPressed: ready ? () => _operate('uniInspect') : null,
                      child: const Text('检查站点证书'),
                    ),
                  ] else
                    OutlinedButton(
                      onPressed: !_busy
                          ? () => _operate('uniDisconnect')
                          : null,
                      child: const Text('关闭 UniVPN'),
                    ),
                ],
              ),
            ],
          ],
        ),
      ),
    );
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
              key: const ValueKey('mobile-univpn-list'),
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
                        if (_notice case final notice?)
                          Padding(
                            padding: const EdgeInsets.only(top: 10),
                            child: Semantics(
                              liveRegion: true,
                              child: Text(notice),
                            ),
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
                if (host != null && widget.android) _androidControls(),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

class _ConfirmCertificate extends StatefulWidget {
  const _ConfirmCertificate({required this.fingerprint});

  final String fingerprint;

  @override
  State<_ConfirmCertificate> createState() => _ConfirmCertificateState();
}

class _ConfirmCertificateState extends State<_ConfirmCertificate> {
  final _confirmation = TextEditingController();

  @override
  void dispose() {
    _confirmation.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('核对网关证书'),
    scrollable: true,
    content: Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        const Text('请从网关管理员处获取并独立核对 SHA-256 指纹。'),
        const SizedBox(height: 12),
        SelectableText(widget.fingerprint),
        const SizedBox(height: 12),
        TextField(
          controller: _confirmation,
          autocorrect: false,
          enableSuggestions: false,
          decoration: const InputDecoration(labelText: '输入已核对的指纹'),
          onChanged: (_) => setState(() {}),
        ),
      ],
    ),
    actions: [
      TextButton(
        onPressed: () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      FilledButton(
        onPressed:
            _confirmation.text.replaceAll(':', '').trim().toUpperCase() ==
                widget.fingerprint
            ? () => Navigator.pop(context, _confirmation.text)
            : null,
        child: const Text('固定证书'),
      ),
    ],
  );
}
