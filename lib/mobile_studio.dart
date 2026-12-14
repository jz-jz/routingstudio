import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_localizations/flutter_localizations.dart';

import 'mobile_maintenance.dart';
import 'routing_design.dart';
import 'univpn_site_page.dart';

const _savedUnconfirmed = '配置已保存，暂时无法确认是否已应用。';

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
  bool _hasSubscription = false;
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
      _hasSubscription = snapshot['hasSubscription'] == true;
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
          _notice = error.message ?? _messageFor(error.code) ?? '操作未完成，请重试。';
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
    await _reviewProfile(preview, subscription: false);
  });

  Future<void> _reviewProfile(
    Map<String, Object?> preview, {
    required bool subscription,
  }) async {
    final outlets = preview['outlets'] as int;
    setState(() => _reviewingClash = true);
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: Text(subscription ? '应用订阅配置' : '导入 Clash 配置'),
        scrollable: true,
        content: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            ClashImportReview(outlets: outlets, replacing: _hasProfile),
            if (preview['rules'] case final int rules)
              Text('$rules 条规则 · ${preview['groups']} 个策略组'),
          ],
        ),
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
    var unconfirmed = false;
    try {
      final imported = await _channel.invokeMethod<bool>('confirmClashImport');
      if (imported != true) return;
    } on PlatformException catch (error) {
      if (error.code != 'reload_unavailable') rethrow;
      unconfirmed = true;
    }
    if (!mounted) return;
    setState(() {
      _hasProfile = true;
      _hasSubscription = subscription;
      if (!unconfirmed) _notice = 'Clash 配置已保存。';
    });
    if (unconfirmed) {
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(const SnackBar(content: Text(_savedUnconfirmed)));
    }
  }

  Future<void> _showConfig() => Navigator.of(context).push<void>(
    MaterialPageRoute(
      builder: (_) => _ProfilePage(
        read: () => _channel.invokeMapMethod<String, Object?>('profileSummary'),
        setIpv6: (mode) =>
            _channel.invokeMethod<void>('setIpv6', {'mode': mode}),
        select: (group, outlet) => _channel.invokeMethod<void>('selectPolicy', {
          'group': group,
          'outlet': outlet,
        }),
      ),
    ),
  );

  Future<void> _subscription() async {
    final action = await showModalBottomSheet<String>(
      context: context,
      useSafeArea: true,
      builder: (sheet) => ListView(
        shrinkWrap: true,
        padding: const EdgeInsets.symmetric(vertical: 8),
        children: [
          if (_hasSubscription)
            ListTile(
              leading: const Icon(Icons.refresh),
              title: const Text('刷新当前订阅'),
              onTap: () => Navigator.pop(sheet, 'refresh'),
            ),
          ListTile(
            leading: const Icon(Icons.link),
            title: const Text('输入 HTTPS 订阅链接'),
            onTap: () => Navigator.pop(sheet, 'add'),
          ),
        ],
      ),
    );
    if (!mounted || action == null) return;
    final url = action == 'add'
        ? await showDialog<String>(
            context: context,
            builder: (_) => const _SubscriptionDialog(),
          )
        : null;
    if (!mounted || (action == 'add' && url == null)) return;
    await _perform(() async {
      final preview = await _channel.invokeMapMethod<String, Object?>(
        action == 'refresh' ? 'refreshSubscription' : 'previewSubscription',
        url == null ? null : {'url': url},
      );
      if (mounted && preview != null) {
        await _reviewProfile(preview, subscription: true);
      }
    });
  }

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
        final confirmed = await Navigator.of(context).push<bool>(
          MaterialPageRoute(
            builder: (_) => _QuickRulePage(
              apps: apps,
              outlets: outlets,
              initialApp: initialApp,
              initialDomain: initialDomain,
              onSave: (app, domain, outlet, cidr, port) =>
                  _channel.invokeMethod<void>('prependQuickRule', {
                    'app': app,
                    'domain': domain,
                    'outlet': outlet,
                    if (cidr.isNotEmpty) 'cidr': cidr,
                    if (port.isNotEmpty) 'port': port,
                  }),
            ),
          ),
        );
        if (!mounted || confirmed == null) return;
        final message = confirmed ? '规则已保存。' : _savedUnconfirmed;
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(message)));
      });

  Future<void> _openConnections() => Navigator.of(context).push<void>(
    MaterialPageRoute(
      builder: (_) => _MobileConnectionsPage(
        read: () async => (await _channel.invokeListMethod<Object?>(
          'connectionRecords',
        ))!.map((item) => Map<String, dynamic>.from(item as Map)).toList(),
        readTraffic: () => _channel.invokeMapMethod<String, Object?>('traffic'),
        probe: () => _channel.invokeMapMethod<String, Object?>('probeIp'),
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
              key: const ValueKey('mobile-home-list'),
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
                        key: const ValueKey('mobile-univpn-account'),
                        title: const Text('UniVPN 账号'),
                        subtitle: const Text('导入站点、手动连接或按需连接'),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: () async {
                          await Navigator.of(context).push<void>(
                            MaterialPageRoute(
                              builder: (_) => const UniVpnSitePage(
                                channel: _channel,
                                android: true,
                              ),
                            ),
                          );
                          if (mounted) await _refresh();
                        },
                      ),
                      if (_hasProfile) ...[
                        const Divider(height: 1, indent: 66),
                        ListTile(
                          leading: const RoutingIconTile(Icons.tune),
                          title: const Text('规则与策略组'),
                          subtitle: const Text('查看生效顺序并切换出口'),
                          trailing: const Icon(Icons.chevron_right),
                          onTap: _ready && !_busy ? _showConfig : null,
                        ),
                      ],
                      const Divider(height: 1, indent: 66),
                      ListTile(
                        leading: const RoutingIconTile(Icons.link),
                        title: const Text('Clash 订阅'),
                        subtitle: Text(
                          _hasSubscription ? '已保存 · 可刷新' : '使用 HTTPS 链接导入',
                        ),
                        trailing: const Icon(Icons.chevron_right),
                        onTap:
                            _ready &&
                                !_busy &&
                                _status != 'starting' &&
                                _status != 'stopping'
                            ? _subscription
                            : null,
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

class _ProfilePage extends StatefulWidget {
  const _ProfilePage({
    required this.read,
    required this.select,
    required this.setIpv6,
  });

  final Future<Map<String, Object?>?> Function() read;
  final Future<void> Function(String, String) select;
  final Future<void> Function(String) setIpv6;

  @override
  State<_ProfilePage> createState() => _ProfilePageState();
}

class _ProfilePageState extends State<_ProfilePage> {
  Map<String, Object?>? _profile;
  int _selectionRevision = 0;
  String? _error;
  bool _busy = true;

  @override
  void initState() {
    super.initState();
    unawaited(_reload());
  }

  Future<void> _reload({
    String? group,
    String? outlet,
    String? ipv6Mode,
  }) async {
    setState(() {
      _selectionRevision++;
      _busy = true;
      _error = null;
    });
    try {
      try {
        if (group != null && outlet != null) await widget.select(group, outlet);
        if (ipv6Mode != null) await widget.setIpv6(ipv6Mode);
      } on PlatformException catch (error) {
        if (error.code != 'reload_unavailable') rethrow;
        if (!mounted) return;
        setState(() => _error = _savedUnconfirmed);
      }
      if (!mounted) return;
      setState(() => _profile = null);
      final profile = await widget.read();
      if (mounted) setState(() => _profile = profile);
    } on PlatformException catch (error) {
      if (mounted) setState(() => _error ??= error.message ?? '无法读取或更新分流配置。');
    } on MissingPluginException {
      if (mounted) setState(() => _error ??= '分流配置不可用。');
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final profile = _profile;
    final rules = (profile?['rules'] as List<Object?>?)?.cast<String>() ?? [];
    final groups =
        (profile?['groups'] as List<Object?>?)?.cast<Map<Object?, Object?>>() ??
        [];
    return Scaffold(
      appBar: AppBar(title: const Text('规则与策略组')),
      body: SafeArea(
        child: ListView(
          padding: const EdgeInsets.all(16),
          children: [
            if (_busy) const LinearProgressIndicator(),
            if (_error case final error?)
              Text(
                error,
                style: TextStyle(color: Theme.of(context).colorScheme.error),
              ),
            if (profile != null) ...[
              ListTile(
                contentPadding: EdgeInsets.zero,
                title: Text('兜底出口 · ${profile['defaultOutlet']}'),
                subtitle: Text(
                  '已保存配置 · IPv6 ${profile['ipv6'] == true ? '已启用' : '已禁用'}',
                ),
              ),
              DropdownButtonFormField<String>(
                // 写入失败时用原快照重建下拉框，避免重置表单再次触发写入。
                key: ValueKey((profile['ipv6Mode'], _selectionRevision)),
                initialValue: profile['ipv6Mode'] as String? ?? 'source',
                decoration: const InputDecoration(labelText: '系统分流 IPv6'),
                items: const [
                  DropdownMenuItem(value: 'source', child: Text('跟随配置')),
                  DropdownMenuItem(value: 'enabled', child: Text('启用')),
                  DropdownMenuItem(value: 'disabled', child: Text('禁用')),
                ],
                onChanged: _busy
                    ? null
                    : (mode) {
                        if (mode != null) unawaited(_reload(ipv6Mode: mode));
                      },
              ),
              const SizedBox(height: 12),
              for (final group in groups)
                Padding(
                  padding: const EdgeInsets.only(bottom: 12),
                  child: DropdownButtonFormField<String>(
                    key: ValueKey((
                      group['name'],
                      group['selected'],
                      _selectionRevision,
                    )),
                    isExpanded: true,
                    initialValue: group['selected'] as String?,
                    decoration: InputDecoration(
                      labelText: group['name'] as String,
                    ),
                    items: [
                      for (final option
                          in (group['members'] as List<Object?>).cast<String>())
                        DropdownMenuItem(
                          value: option,
                          child: Text(option, overflow: TextOverflow.ellipsis),
                        ),
                    ],
                    onChanged: _busy
                        ? null
                        : (option) {
                            if (option != null) {
                              unawaited(
                                _reload(
                                  group: group['name'] as String,
                                  outlet: option,
                                ),
                              );
                            }
                          },
                  ),
                ),
              Text(
                '规则（${profile['ruleCount']}）',
                style: Theme.of(context).textTheme.titleMedium,
              ),
              for (final rule in rules)
                Padding(
                  padding: const EdgeInsets.only(top: 12),
                  child: SelectableText(rule),
                ),
              if ((profile['ruleCount'] as int) > rules.length)
                const Text('最多展示前 200 条规则。'),
            ],
          ],
        ),
      ),
    );
  }
}

class _SubscriptionDialog extends StatefulWidget {
  const _SubscriptionDialog();

  @override
  State<_SubscriptionDialog> createState() => _SubscriptionDialogState();
}

class _SubscriptionDialogState extends State<_SubscriptionDialog> {
  final _link = TextEditingController();

  @override
  void dispose() {
    _link.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('输入 HTTPS 订阅链接'),
    content: TextField(
      controller: _link,
      obscureText: true,
      keyboardType: TextInputType.url,
      autocorrect: false,
      enableSuggestions: false,
      decoration: const InputDecoration(labelText: '订阅链接'),
      onChanged: (_) => setState(() {}),
    ),
    actions: [
      TextButton(
        onPressed: () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      FilledButton(
        onPressed: Uri.tryParse(_link.text.trim())?.scheme == 'https'
            ? () => Navigator.pop(context, _link.text.trim())
            : null,
        child: const Text('查看导入摘要'),
      ),
    ],
  );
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
  final Future<void> Function(
    String app,
    String domain,
    String outlet,
    String cidr,
    String port,
  )
  onSave;
  final String initialApp;
  final String initialDomain;

  @override
  State<_QuickRulePage> createState() => _QuickRulePageState();
}

class _QuickRulePageState extends State<_QuickRulePage> {
  late String _app = widget.initialApp;
  late final _domain = TextEditingController(text: widget.initialDomain);
  final _cidr = TextEditingController();
  final _port = TextEditingController();
  String? _outlet;
  String? _error;
  bool _saving = false;

  @override
  void dispose() {
    _domain.dispose();
    _cidr.dispose();
    _port.dispose();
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
      await widget.onSave(
        _app,
        _domain.text.trim(),
        outlet,
        _cidr.text.trim(),
        _port.text.trim(),
      );
      if (mounted) Navigator.pop(context, true);
    } on PlatformException catch (error) {
      if (!mounted) return;
      if (error.code == 'reload_unavailable') {
        Navigator.pop(context, false);
        return;
      }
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
                  const Text('规则按顺序匹配。填写多个条件时须同时匹配，重载成功后新连接按新规则匹配。'),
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
                            (_app.isEmpty &&
                                _domain.text.trim().isEmpty &&
                                _cidr.text.trim().isEmpty &&
                                _port.text.trim().isEmpty)
                        ? null
                        : _save,
                    child: Text(_saving ? '正在保存…' : '保存规则'),
                  ),
                  ExpansionTile(
                    title: const Text('匹配网段或端口'),
                    childrenPadding: const EdgeInsets.fromLTRB(12, 4, 12, 12),
                    children: [
                      TextField(
                        controller: _cidr,
                        enabled: !_saving,
                        autocorrect: false,
                        decoration: const InputDecoration(
                          labelText: 'IP 网段（CIDR）',
                          hintText: '192.0.2.0/24',
                        ),
                        onChanged: (_) => setState(() {}),
                      ),
                      TextField(
                        controller: _port,
                        enabled: !_saving,
                        keyboardType: TextInputType.number,
                        inputFormatters: [
                          FilteringTextInputFormatter.digitsOnly,
                        ],
                        decoration: const InputDecoration(
                          labelText: '目标端口',
                          hintText: '443',
                        ),
                        onChanged: (_) => setState(() {}),
                      ),
                    ],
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
    required this.readTraffic,
    required this.probe,
  });
  final Future<List<Map<String, dynamic>>> Function() read;
  final Future<Map<String, Object?>?> Function() readTraffic;
  final Future<Map<String, Object?>?> Function() probe;
  final Future<void> Function(String, String) onRoute;
  final bool Function(String) canRoute;

  @override
  State<_MobileConnectionsPage> createState() => _MobileConnectionsPageState();
}

class _MobileConnectionsPageState extends State<_MobileConnectionsPage> {
  List<Map<String, dynamic>> _records = [];
  Map<String, Object?>? _traffic;
  Map<String, Object?>? _ip;
  bool _probing = false;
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
      try {
        final traffic = await widget.readTraffic();
        if (mounted) setState(() => _traffic = traffic);
      } on MissingPluginException {
        // 旧版安装包仍可显示连接记录。
      }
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

  Future<void> _detect() async {
    setState(() {
      _probing = true;
      _error = null;
      _ip = null;
    });
    try {
      final value = await widget.probe();
      if (mounted) setState(() => _ip = value);
    } on PlatformException catch (error) {
      if (mounted) setState(() => _error = error.message ?? '出口检测失败。');
    } on MissingPluginException {
      if (mounted) setState(() => _error = '当前安装包不支持出口检测。');
    } finally {
      if (mounted) setState(() => _probing = false);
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
              '最多保留 100 条内存记录，重试合并。UDP 可直连，代理出口不支持时会明确阻断。快捷规则重载成功后，新连接按新规则匹配。',
            ),
            if (_traffic case final traffic?)
              ListTile(
                contentPadding: EdgeInsets.zero,
                title: Text(
                  '已转发 ↑ ${traffic['uploaded']} B · ↓ ${traffic['downloaded']} B',
                ),
                subtitle: Text(
                  '设备网卡地址 ${(traffic['local'] as List<Object?>?)?.join('、') ?? '未知'}',
                ),
              ),
            if (_ip case final ip?)
              SelectableText('实际出口 ${ip['outlet']} · ${ip['ip']}'),
            Align(
              alignment: Alignment.centerLeft,
              child: TextButton(
                onPressed: _probing || _loading ? null : _detect,
                child: Text(_probing ? '正在检测…' : '检测出口 IP（ipify）'),
              ),
            ),
            if (_probing) const Text('若 UniVPN 需要验证码，可返回账号页提交；检测期间仍可关闭连接。'),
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
                      'univpn_ipv6_only' || 'univpn_no_ipv4' => 'UniVPN 无法连接纯 IPv6 目标',
                      'univpn_dns' => 'UniVPN 私有 DNS 查询失败',
                      'ipv6_disabled' => 'IPv6 已禁用',
                      'udp_unsupported' => '所选出口不支持 UDP',
                      'udp_sent' => 'UDP 数据已发出',
                      'udp_replied' => 'UDP 已收到回包',
                      'udp_unreachable' => 'UDP 直连不可达',
                      'udp_too_large' => 'UDP 回包超出 VPN 网卡大小',
                      'udp_capacity' => 'UDP 连接数达到上限',
                      'quic_unsupported' => '已阻断 UDP 443（含 QUIC）',
                      'univpn_unavailable' => 'UniVPN 会话未就绪',
                      'univpn_timeout' => '等待 UniVPN 超时',
                      _ => '已选定出口',
                    }}',
                  ),
                  trailing: PopupMenuButton<({String app, String domain})>(
                    tooltip: '快捷分流',
                    enabled:
                        !_routing &&
                        record['transport'] != 'udp' &&
                        widget.canRoute(''),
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
