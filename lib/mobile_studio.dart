import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_localizations/flutter_localizations.dart';

import 'mobile_maintenance.dart';
import 'routing_design.dart';
import 'univpn_site_page.dart';

class MobileRoutingStudio extends StatelessWidget {
  const MobileRoutingStudio({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    debugShowCheckedModeBanner: false,
    title: 'RoutingStudio',
    locale: const Locale('zh', 'CN'),
    supportedLocales: const [Locale('zh', 'CN')],
    localizationsDelegates: GlobalMaterialLocalizations.delegates,
    theme: routingTheme(),
    darkTheme: routingTheme(brightness: Brightness.dark),
    home: const _MobileHome(),
  );
}

class _MobileHome extends StatefulWidget {
  const _MobileHome();

  @override
  State<_MobileHome> createState() => _MobileHomeState();
}

class _MobileHomeState extends State<_MobileHome> {
  static const _channel = MethodChannel('routingstudio/android_vpn');

  bool _busy = true;
  bool _reviewingClash = false;
  bool _ready = false;
  bool _hasProfile = false;
  String _status = 'stopped';
  Set<String> _selected = {};
  String? _notice;
  bool _noticeIsError = false;

  bool get _active =>
      _status == 'starting' || _status == 'connected' || _status == 'stopping';

  bool get _canEditRules =>
      _ready &&
      !_busy &&
      _hasProfile &&
      _selected.isNotEmpty &&
      _status != 'starting' &&
      _status != 'stopping' &&
      _status != 'checking' &&
      _status != 'status_unavailable';

  bool get _canConfigure =>
      _ready &&
      !_busy &&
      !_active &&
      _status != 'checking' &&
      _status != 'status_unavailable';

  @override
  void initState() {
    super.initState();
    _channel.setMethodCallHandler(_onNativeCall);
    unawaited(_refresh());
  }

  @override
  void dispose() {
    _channel.setMethodCallHandler(null);
    super.dispose();
  }

  Future<void> _onNativeCall(MethodCall call) async {
    if (call.method == 'vpnState' && mounted) {
      final status = call.arguments as String;
      setState(() {
        _status = status;
        _notice = _messageFor(status);
        _noticeIsError = _notice != null;
      });
    }
  }

  Future<void> _refresh() => _perform(() async {
    final snapshot = (await _channel.invokeMapMethod<String, Object?>(
      'snapshot',
    ))!;
    if (!mounted) return;
    setState(() {
      _ready = true;
      _hasProfile = snapshot['hasProfile'] as bool;
      _selected = (snapshot['selected'] as List<Object?>)
          .cast<String>()
          .toSet();
      _status = snapshot['state'] as String;
      _notice = _messageFor(_status);
      _noticeIsError = _notice != null;
    });
  });

  Future<void> _perform(Future<void> Function() operation) async {
    setState(() {
      _busy = true;
      _notice = null;
      _noticeIsError = false;
    });
    try {
      await operation();
    } on PlatformException catch (error) {
      if (mounted) {
        setState(() {
          _notice = _messageFor(error.code) ?? '操作未完成，请重试。';
          _noticeIsError = true;
        });
      }
    } on MissingPluginException {
      if (mounted) {
        setState(() {
          _notice = 'Android VPN 组件不可用，请检查安装包。';
          _noticeIsError = true;
        });
      }
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  Future<void> _chooseProfile() => _perform(() async {
    final preview = await _channel.invokeMapMethod<String, Object?>(
      'chooseProfile',
    );
    if (!mounted || preview == null) return;
    final outlets = preview['outlets'] as int;
    setState(() => _reviewingClash = true);
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('导入 Clash 配置'),
        scrollable: true,
        content: ClashImportReview(outlets: outlets, replacing: _hasProfile),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, true),
            child: const Text('确认导入'),
          ),
        ],
      ),
    );
    if (mounted) setState(() => _reviewingClash = false);
    if (confirmed != true || !mounted) {
      await _channel.invokeMethod<void>('discardClashImport');
      return;
    }
    final imported = await _channel.invokeMethod<bool>('confirmClashImport');
    if (mounted && imported == true) {
      setState(() {
        _hasProfile = true;
        _notice = 'Clash 配置已保存，未启动 VPN。';
      });
    }
  });

  Future<List<({String id, String label})>> _applications() async {
    final records = (await _channel.invokeListMethod<Object?>('applications'))!;
    return records.map((record) {
      final item = record as Map<Object?, Object?>;
      return (id: item['id'] as String, label: item['label'] as String);
    }).toList();
  }

  Future<void> _chooseApps() => _perform(() async {
    final apps = await _applications();
    if (!mounted) return;
    final selection = await showModalBottomSheet<Set<String>>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      showDragHandle: true,
      builder: (context) => _AppPicker(apps: apps, selected: _selected),
    );
    if (!mounted || selection == null) return;
    await _channel.invokeMethod<void>('saveScope', selection.toList());
    if (mounted) setState(() => _selected = selection);
  });

  Future<void> _addRule({String initialApp = '', String initialDomain = ''}) =>
      _perform(() async {
        final apps = (await _applications())
            .where((app) => _selected.contains(app.id))
            .toList();
        if (apps.length != _selected.length ||
            (initialApp.isNotEmpty &&
                !apps.any((app) => app.id == initialApp))) {
          throw PlatformException(code: 'invalid_app_scope');
        }
        final outlets = (await _channel.invokeListMethod<String>(
          'quickRuleOutlets',
        ))!;
        if (!mounted || _status == 'starting' || _status == 'stopping') return;
        final saved = await Navigator.of(context).push<bool>(
          MaterialPageRoute(
            builder: (_) => _QuickRulePage(
              apps: apps,
              outlets: outlets,
              initialApp: initialApp,
              initialDomain: initialDomain,
              onSave: (app, domain, outlet) => _channel.invokeMethod<void>(
                'prependQuickRule',
                {'app': app, 'domain': domain, 'outlet': outlet},
              ),
            ),
          ),
        );
        if (mounted && saved == true) {
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(const SnackBar(content: Text('规则已保存，下次连接时生效。')));
        }
      });

  Future<void> _openConnections() => Navigator.of(context).push<void>(
    MaterialPageRoute(
      builder: (_) => _MobileConnectionsPage(
        read: () async => (await _channel.invokeListMethod<Object?>(
          'connectionRecords',
        ))!.map((item) => Map<String, dynamic>.from(item as Map)).toList(),
        canRoute: (app) =>
            _canEditRules && (app.isEmpty || _selected.contains(app)),
        onRoute: (app, domain) async {
          await _addRule(initialApp: app, initialDomain: domain);
          if (_noticeIsError && _notice != null) {
            throw PlatformException(code: 'rule_not_saved', message: _notice);
          }
        },
      ),
    ),
  );

  Future<void> _connect() async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('启动选定应用的 VPN？'),
        content: const Text(
          'Android 同一用户只能运行一个系统 VPN。继续授权可能替换现有连接；若 UniVPN 或 Clash 正在连接，请取消。',
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, true),
            child: const Text('继续授权'),
          ),
        ],
      ),
    );
    if (!mounted || confirmed != true) return;
    await _perform(() async {
      final allowed = await _channel.invokeMethod<bool>('connect');
      if (mounted && allowed == false) {
        setState(() => _notice = '授权已取消，未启动 VPN。');
      }
    });
  }

  Future<void> _disconnect() =>
      _perform(() => _channel.invokeMethod<void>('disconnect'));

  @override
  Widget build(BuildContext context) {
    final colors = Theme.of(context).colorScheme;
    final text = Theme.of(context).textTheme;
    final connected = _status == 'connected';
    final headline = switch (_status) {
      'checking' => '正在检查连接',
      'status_unavailable' => '连接状态未知',
      'starting' => '正在连接',
      'connected' => 'VPN 已连接',
      'stopping' => '正在断开',
      _ => '未连接',
    };
    return Scaffold(
      appBar: AppBar(
        title: const RoutingBrand(),
        actions: [
          IconButton(
            tooltip: '开源许可',
            icon: const Icon(Icons.info_outline),
            onPressed: () => Navigator.of(context).push<void>(
              MaterialPageRoute(
                builder: (_) => const _OpenSourceNoticesPage(channel: _channel),
              ),
            ),
          ),
        ],
      ),
      body: SafeArea(
        bottom: false,
        child: Center(
          child: ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 620),
            child: ListView(
              padding: const EdgeInsets.all(16),
              children: [
                Card(
                  child: Padding(
                    padding: const EdgeInsets.all(16),
                    child: Row(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        RoutingIconTile(
                          connected
                              ? Icons.shield_rounded
                              : Icons.shield_outlined,
                          size: 46,
                        ),
                        const SizedBox(width: 12),
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(
                                '连接状态',
                                style: text.labelMedium?.copyWith(
                                  color: colors.onSurfaceVariant,
                                ),
                              ),
                              const SizedBox(height: 2),
                              Text(
                                headline,
                                style: text.titleLarge?.copyWith(
                                  fontWeight: FontWeight.w700,
                                ),
                              ),
                              const SizedBox(height: 4),
                              Text(
                                '只有你选定的应用进入此 VPN。',
                                style: text.bodySmall?.copyWith(
                                  color: colors.onSurfaceVariant,
                                ),
                              ),
                            ],
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
                if ((_busy && !_reviewingClash) || _status == 'checking')
                  const Padding(
                    padding: EdgeInsets.symmetric(vertical: 12),
                    child: LinearProgressIndicator(),
                  ),
                if (_notice case final notice?)
                  Semantics(
                    liveRegion: true,
                    child: Padding(
                      padding: const EdgeInsets.all(12),
                      child: Text(
                        notice,
                        style: text.bodyMedium?.copyWith(
                          color: _noticeIsError
                              ? colors.error
                              : colors.onSurfaceVariant,
                        ),
                      ),
                    ),
                  ),
                if ((!_ready || _status == 'status_unavailable') && !_busy)
                  OutlinedButton(
                    onPressed: _refresh,
                    child: const Text('重新检查'),
                  ),
                const SizedBox(height: 22),
                Text(
                  '配置与分流',
                  style: text.titleMedium?.copyWith(
                    fontWeight: FontWeight.w700,
                  ),
                ),
                const SizedBox(height: 8),
                Card(
                  child: Column(
                    children: [
                      ListTile(
                        leading: const RoutingIconTile(
                          Icons.system_update_outlined,
                        ),
                        title: const Text('应用更新与启动'),
                        subtitle: const Text('检查新版本、自动更新与开机恢复'),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: () => Navigator.of(context).push<void>(
                          MaterialPageRoute(
                            builder: (_) => const MobileMaintenancePage(),
                          ),
                        ),
                      ),
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(
                          Icons.description_outlined,
                        ),
                        title: const Text('Clash 配置'),
                        subtitle: Text(
                          _hasProfile ? '已保存在本机 · 点此更换' : '导入本机 YAML 配置文件',
                        ),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: _canConfigure ? _chooseProfile : null,
                      ),
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(Icons.business_outlined),
                        title: const Text('UniVPN 账号'),
                        subtitle: const Text('导入站点与用户名 · 不会发起连接'),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: () => Navigator.of(context).push<void>(
                          MaterialPageRoute(
                            builder: (_) =>
                                const UniVpnSitePage(channel: _channel),
                          ),
                        ),
                      ),
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(Icons.apps_outlined),
                        title: const Text('应用范围'),
                        subtitle: Text(
                          _selected.isEmpty
                              ? '至少选择一个要走 VPN 的应用'
                              : '已选 ${_selected.length} 个应用',
                        ),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: _canConfigure ? _chooseApps : null,
                      ),
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(Icons.alt_route_rounded),
                        title: const Text('添加分流规则'),
                        subtitle: Text(
                          _hasProfile && _selected.isNotEmpty
                              ? '按应用、域名或两者指定出口'
                              : '先导入配置并选择应用范围',
                        ),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: _canEditRules ? _addRule : null,
                      ),
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(
                          Icons.receipt_long_outlined,
                        ),
                        title: const Text('最近连接'),
                        subtitle: const Text('查看本 VPN 识别的应用和域名，快捷选择出口'),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: _ready && !_busy ? _openConnections : null,
                      ),
                    ],
                  ),
                ),
              ],
            ),
          ),
        ),
      ),
      bottomNavigationBar: DecoratedBox(
        decoration: BoxDecoration(
          color: colors.surface,
          border: Border(top: BorderSide(color: colors.outlineVariant)),
        ),
        child: SafeArea(
          child: Padding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 12),
            child: FilledButton.icon(
              icon: Icon(
                _active ? Icons.stop_circle_outlined : Icons.play_arrow,
              ),
              label: Text(_active ? '断开 VPN' : '启动 VPN'),
              onPressed: _busy || _status == 'stopping'
                  ? null
                  : _active
                  ? _disconnect
                  : _canConfigure && _hasProfile && _selected.isNotEmpty
                  ? _connect
                  : null,
            ),
          ),
        ),
      ),
    );
  }

  static String? _messageFor(String code) => switch (code) {
    'another_vpn' => '检测到另一个系统 VPN，RoutingStudio 未启动。',
    'permission_revoked' => 'Android 已撤销 VPN 授权，连接已停止。',
    'permission_required' => '请通过 Android 系统界面授权后重试。',
    'profile_invalid' => '无法读取文件。请选择不超过 1 MiB 的非空 YAML。',
    'profile_unsupported' => '未导入：请检查 YAML 语法、分流规则和 DNS 开关，或移除不受支持的设置。原配置未更改。',
    'profile_preview_missing' => '导入预览已失效，请重新选择 Clash 配置。',
    'profile_storage_failed' => '配置未保存，请检查应用存储空间。原配置未更改。',
    'profile_required' => '先导入 Clash 配置。',
    'profile_unavailable' => '暂时无法读取已保存配置，请检查应用存储后重试。',
    'rule_invalid' => '规则未保存。请检查域名、出口和配置的规则列表。',
    'rule_storage_failed' => '无法保存规则，请检查应用存储空间后重试。',
    'picker_unavailable' => '此设备没有可用的系统文件选择器。',
    'invalid_app_scope' => '应用范围无效。请重新选择仍已安装的应用。',
    'startup_failed' => 'VPN 未能启动。请检查配置格式、DNS 和应用范围。',
    'foreground_denied' => '系统拒绝启动前台服务。请保持应用可见后重试。',
    'status_unavailable' => '暂时无法确认 VPN 状态。请重新检查后再启动或修改配置。',
    'service_lost' ||
    'cleanup_failed' ||
    'cleanup_timeout' => 'VPN 服务已退出。请检查系统 VPN 状态后重试。',
    'busy' => 'VPN 正在处理上一步，请稍后重试。',
    'interrupted' => '操作已中断，请重试。',
    _ => null,
  };
}

class _QuickRulePage extends StatefulWidget {
  const _QuickRulePage({
    required this.apps,
    required this.outlets,
    required this.onSave,
    this.initialApp = '',
    this.initialDomain = '',
  });

  final List<({String id, String label})> apps;
  final List<String> outlets;
  final Future<void> Function(String app, String domain, String outlet) onSave;
  final String initialApp;
  final String initialDomain;

  @override
  State<_QuickRulePage> createState() => _QuickRulePageState();
}

class _QuickRulePageState extends State<_QuickRulePage> {
  late String _app = widget.initialApp;
  late final _domain = TextEditingController(text: widget.initialDomain);
  String? _outlet;
  String? _error;
  bool _saving = false;

  @override
  void dispose() {
    _domain.dispose();
    super.dispose();
  }

  Future<void> _save() async {
    final outlet = _outlet!;
    FocusScope.of(context).unfocus();
    setState(() {
      _saving = true;
      _error = null;
    });
    try {
      await widget.onSave(_app, _domain.text.trim(), outlet);
      if (mounted) Navigator.pop(context, true);
    } on PlatformException catch (error) {
      if (!mounted) return;
      setState(() {
        _saving = false;
        _error = _MobileHomeState._messageFor(error.code) ?? '规则未保存，请重试。';
      });
    } on MissingPluginException {
      if (!mounted) return;
      setState(() {
        _saving = false;
        _error = 'Android VPN 组件不可用，请检查安装包。';
      });
    }
  }

  String _outletLabel(String outlet) => switch (outlet) {
    'DIRECT' => '直连 · DIRECT',
    'REJECT' => '拒绝 · REJECT',
    _ => outlet,
  };

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return PopScope(
      canPop: !_saving,
      child: Scaffold(
        appBar: AppBar(title: const Text('新增分流规则')),
        body: SafeArea(
          child: Center(
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 620),
              child: ListView(
                padding: const EdgeInsets.fromLTRB(16, 12, 16, 24),
                children: [
                  const Text(
                    '这条规则优先于现有规则，应用和域名都填写时必须同时匹配。运行中也可保存，下次重新连接生效，不会自动断开 VPN。',
                  ),
                  const SizedBox(height: 24),
                  DropdownButtonFormField<String>(
                    initialValue: _app,
                    isExpanded: true,
                    decoration: const InputDecoration(
                      labelText: '匹配应用',
                      border: OutlineInputBorder(),
                    ),
                    items: [
                      const DropdownMenuItem(value: '', child: Text('所有选定应用')),
                      for (final app in widget.apps)
                        DropdownMenuItem(
                          value: app.id,
                          child: Text(
                            '${app.label} · ${app.id}',
                            overflow: TextOverflow.ellipsis,
                          ),
                        ),
                    ],
                    onChanged: _saving
                        ? null
                        : (app) => setState(() {
                            _app = app!;
                            _error = null;
                          }),
                  ),
                  const SizedBox(height: 16),
                  TextField(
                    controller: _domain,
                    enabled: !_saving,
                    keyboardType: TextInputType.url,
                    autocorrect: false,
                    maxLength: 254,
                    decoration: const InputDecoration(
                      labelText: '域名',
                      hintText: 'example.com',
                      border: OutlineInputBorder(),
                    ),
                    onChanged: (domain) => setState(() {
                      _error = null;
                    }),
                  ),
                  const SizedBox(height: 6),
                  Text(
                    '包含子域名；按应用分流时可留空。',
                    style: theme.textTheme.bodySmall?.copyWith(
                      color: theme.colorScheme.onSurfaceVariant,
                    ),
                  ),
                  const SizedBox(height: 16),
                  DropdownButtonFormField<String>(
                    isExpanded: true,
                    decoration: const InputDecoration(
                      labelText: '选择出口',
                      border: OutlineInputBorder(),
                    ),
                    items: [
                      for (final outlet in widget.outlets)
                        DropdownMenuItem(
                          value: outlet,
                          child: Text(
                            _outletLabel(outlet),
                            overflow: TextOverflow.ellipsis,
                          ),
                        ),
                    ],
                    onChanged: _saving
                        ? null
                        : (outlet) => setState(() {
                            _outlet = outlet;
                            _error = null;
                          }),
                  ),
                  if (_error case final message?)
                    Padding(
                      padding: const EdgeInsets.only(top: 16),
                      child: Semantics(
                        liveRegion: true,
                        child: Text(
                          message,
                          style: TextStyle(color: theme.colorScheme.error),
                        ),
                      ),
                    ),
                  const SizedBox(height: 24),
                  FilledButton(
                    onPressed:
                        _saving ||
                            _outlet == null ||
                            (_app.isEmpty && _domain.text.trim().isEmpty)
                        ? null
                        : _save,
                    child: Text(_saving ? '正在保存…' : '保存规则'),
                  ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }
}

class _MobileConnectionsPage extends StatefulWidget {
  const _MobileConnectionsPage({
    required this.read,
    required this.onRoute,
    required this.canRoute,
  });
  final Future<List<Map<String, dynamic>>> Function() read;
  final Future<void> Function(String, String) onRoute;
  final bool Function(String) canRoute;

  @override
  State<_MobileConnectionsPage> createState() => _MobileConnectionsPageState();
}

class _MobileConnectionsPageState extends State<_MobileConnectionsPage> {
  List<Map<String, dynamic>> _records = [];
  bool _loading = false;
  bool _routing = false;
  String? _error;

  @override
  void initState() {
    super.initState();
    unawaited(_load());
  }

  Future<void> _load() async {
    setState(() {
      _loading = true;
      _error = null;
    });
    try {
      final records = await widget.read();
      if (mounted) setState(() => _records = records);
    } on PlatformException catch (error) {
      if (mounted) {
        setState(
          () => _error =
              _MobileHomeState._messageFor(error.code) ?? '连接记录读取失败，请重试。',
        );
      }
    } on MissingPluginException {
      if (mounted) setState(() => _error = 'Android VPN 组件不可用，请检查安装包。');
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  Future<void> _route(String app, String domain) async {
    setState(() {
      _routing = true;
      _error = null;
    });
    try {
      await widget.onRoute(app, domain);
    } on PlatformException catch (error) {
      if (mounted) {
        setState(
          () => _error =
              error.message ??
              _MobileHomeState._messageFor(error.code) ??
              '规则未保存。',
        );
      }
    } finally {
      if (mounted) setState(() => _routing = false);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(
      title: const Text('最近连接'),
      actions: [
        IconButton(
          tooltip: '刷新连接',
          onPressed: _loading || _routing ? null : _load,
          icon: const Icon(Icons.refresh),
        ),
      ],
    ),
    body: SafeArea(
      child: RefreshIndicator(
        onRefresh: _load,
        child: ListView(
          padding: const EdgeInsets.all(16),
          children: [
            const Text(
              '仅显示本 VPN 识别的 TCP 应用与目标，最多 100 条，重试合并，仅存内存。没有识别到的域名不提供域名选项；规则下次重连生效。',
            ),
            if (_loading) const LinearProgressIndicator(),
            if (_error case final error?)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 12),
                child: Text(
                  error,
                  style: TextStyle(color: Theme.of(context).colorScheme.error),
                ),
              ),
            if (!_loading && _records.isEmpty)
              const Padding(
                padding: EdgeInsets.symmetric(vertical: 24),
                child: Text('暂无已识别连接。启动 VPN 后从选定应用访问网站，再刷新。'),
              ),
            for (final record in _records)
              Card(
                child: ListTile(
                  isThreeLine: true,
                  title: Text(
                    '${record['host'] as String} · ${record['port']}',
                  ),
                  subtitle: Text(
                    '${record['app'] as String}\n${record['outlet'] == 'DIRECT' ? '直连 · DIRECT' : record['outlet'] as String} · ${switch (record['outcome']) {
                      'rejected' => '规则拒绝',
                      'connected' => '出口已建立',
                      'ended' => '连接结束或出口失败',
                      _ => '已选定出口',
                    }}',
                  ),
                  trailing: PopupMenuButton<({String app, String domain})>(
                    tooltip: '快捷分流',
                    enabled: !_routing && widget.canRoute(''),
                    icon: const Icon(Icons.alt_route_rounded),
                    onSelected: (value) => _route(value.app, value.domain),
                    itemBuilder: (_) => [
                      if (record['domain'] case final String domain
                          when domain.isNotEmpty)
                        PopupMenuItem(
                          value: (app: '', domain: domain),
                          child: Text('域名：$domain'),
                        ),
                      if (widget.canRoute(record['app'] as String))
                        PopupMenuItem(
                          value: (app: record['app'] as String, domain: ''),
                          child: const Text('此应用的所有连接'),
                        ),
                    ],
                  ),
                ),
              ),
          ],
        ),
      ),
    ),
  );
}

class _OpenSourceNoticesPage extends StatefulWidget {
  const _OpenSourceNoticesPage({required this.channel});

  final MethodChannel channel;

  @override
  State<_OpenSourceNoticesPage> createState() => _OpenSourceNoticesPageState();
}

class _OpenSourceNoticesPageState extends State<_OpenSourceNoticesPage> {
  late final Future<List<String>?> _notices = _loadNotices();

  Future<List<String>?> _loadNotices() async {
    final text = await widget.channel.invokeMethod<String>(
      'readBundledNotices',
    );
    return text?.split(RegExp(r'\r?\n[ \t]*\r?\n'));
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('开源许可')),
    body: SafeArea(
      child: Center(
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 720),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              ListTile(
                leading: const Icon(Icons.article_outlined),
                title: const Text('Flutter 依赖许可'),
                trailing: const Icon(Icons.chevron_right),
                onTap: () => showLicensePage(
                  context: context,
                  applicationName: 'RoutingStudio',
                ),
              ),
              const Divider(height: 1),
              Expanded(
                child: FutureBuilder<List<String>?>(
                  future: _notices,
                  builder: (context, snapshot) {
                    if (snapshot.connectionState != ConnectionState.done) {
                      return const Center(
                        child: CircularProgressIndicator(
                          semanticsLabel: '加载许可声明',
                        ),
                      );
                    }
                    final sections = snapshot.data;
                    if (sections == null ||
                        sections.every((part) => part.isEmpty)) {
                      return Center(
                        child: Padding(
                          padding: const EdgeInsets.all(24),
                          child: Text(
                            snapshot.hasError
                                ? '无法读取随包提供的第三方声明。'
                                : '当前安装包未附带原生依赖声明。',
                          ),
                        ),
                      );
                    }
                    return SelectionArea(
                      child: ListView.separated(
                        padding: const EdgeInsets.all(16),
                        itemCount: sections.length,
                        separatorBuilder: (_, _) => const SizedBox(height: 12),
                        itemBuilder: (context, index) => Text(sections[index]),
                      ),
                    );
                  },
                ),
              ),
            ],
          ),
        ),
      ),
    ),
  );
}

class _AppPicker extends StatefulWidget {
  const _AppPicker({required this.apps, required this.selected});

  final List<({String id, String label})> apps;
  final Set<String> selected;

  @override
  State<_AppPicker> createState() => _AppPickerState();
}

class _AppPickerState extends State<_AppPicker> {
  late final Set<String> _selection = widget.selected.intersection(
    widget.apps.map((app) => app.id).toSet(),
  );
  String _query = '';

  @override
  Widget build(BuildContext context) {
    final apps = widget.apps
        .where(
          (app) =>
              app.id.toLowerCase().contains(_query) ||
              app.label.toLowerCase().contains(_query),
        )
        .toList();
    return FractionallySizedBox(
      heightFactor: .86,
      child: Padding(
        padding: EdgeInsets.only(
          bottom: MediaQuery.viewInsetsOf(context).bottom,
        ),
        child: Column(
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(18, 0, 18, 8),
              child: TextField(
                decoration: const InputDecoration(
                  labelText: '搜索应用或包名',
                  prefixIcon: Icon(Icons.search),
                ),
                onChanged: (query) =>
                    setState(() => _query = query.trim().toLowerCase()),
              ),
            ),
            Expanded(
              child: apps.isEmpty
                  ? const Center(child: Text('没有找到应用'))
                  : ListView.builder(
                      itemCount: apps.length,
                      itemBuilder: (context, index) {
                        final app = apps[index];
                        final selected = _selection.contains(app.id);
                        return CheckboxListTile(
                          value: selected,
                          title: Text(app.label),
                          subtitle: Text(app.id),
                          onChanged: !selected && _selection.length >= 100
                              ? null
                              : (checked) => setState(() {
                                  if (checked == true) {
                                    _selection.add(app.id);
                                  } else {
                                    _selection.remove(app.id);
                                  }
                                }),
                        );
                      },
                    ),
            ),
            SafeArea(
              top: false,
              minimum: const EdgeInsets.fromLTRB(18, 4, 18, 12),
              child: SizedBox(
                width: double.infinity,
                child: FilledButton(
                  onPressed: () => Navigator.pop(context, _selection),
                  child: Text('保存应用范围（${_selection.length}）'),
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }
}
