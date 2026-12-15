import 'dart:io';
import 'dart:math' as math;

import 'package:file_selector_platform_interface/file_selector_platform_interface.dart';
import 'package:file_selector_windows/file_selector_windows.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'bridge.dart';
import 'app_maintenance.dart';
import 'routing_design.dart';
import 'window_chrome.dart';

part 'studio_components.dart';
part 'studio_apps.dart';
part 'studio_accounts.dart';
part 'studio_connections.dart';
part 'studio_trace.dart';
part 'studio_feedback.dart';

const paper = routingCanvas;
const surface = routingSurface;
const ink = routingInk;
const gray = routingMuted;
const hairline = routingBorder;
const accent = routingAccent;
const accentWash = routingAccentWash;
const caution = Color(0xff9e342a);
const green = Color(0xff196746);
const routeKinds = ['应用进程', '域名后缀', 'IP ＋ 端口'];
const pages = ['规则', '代理地址', '连接', '配置'];
const icons = [
  Icons.alt_route_rounded,
  Icons.lan_outlined,
  Icons.show_chart_rounded,
  Icons.tune_rounded,
];
typedef StudioCommand = Future<String?> Function(String, [Json]);

ThemeData studioTheme() => routingTheme(desktop: true);

class Studio extends StatefulWidget {
  const Studio({
    super.key,
    required this.page,
    required this.onNavigate,
    required this.snapshot,
    required this.working,
    required this.command,
    this.readImportedRules,
    this.readApplications,
    this.readTrace,
    this.platformNotice,
  });
  final int page;
  final ValueChanged<int> onNavigate;
  final Json snapshot;
  final bool working;
  final StudioCommand command;
  final Future<List<Json>> Function(int, String?)? readImportedRules;
  final Future<List<Json>> Function()? readApplications;
  final Future<Json> Function(String, int)? readTrace;
  final String? platformNotice;

  @override
  State<Studio> createState() => _StudioState();
}

class _StudioState extends State<Studio> {
  int selected = 0;
  bool onlyFailures = false;
  bool _validationRequested = false;
  bool _quickRouteWaiting = false;
  bool? _showClashRules;
  int? _updatingRule;
  bool _savingRules = false;
  ({int? page, String message})? _actionIssue;
  _ConnectionMode connectionMode = _ConnectionMode.records;
  final connectionSearch = TextEditingController();
  final logSearch = TextEditingController();
  String get connectionQuery => connectionSearch.text.toLowerCase();
  final pageStorage = PageStorageBucket();
  Json get data => widget.snapshot;
  bool get running => data['running'] == true;
  bool get _snapshotStale => widget.platformNotice != null;
  bool get policySelectionDirty => data['policySelectionDirty'] == true;
  bool get pendingChanges =>
      data['pendingChanges'] == true || policySelectionDirty;
  bool get checkingExit => data['checkingExit'] == true;
  bool get canChange =>
      !widget.working && data['busy'] != true && !_snapshotStale;
  bool get rulesBlocked => data['rulesRestoreIssue'] != null;
  bool get editable => canChange && data['profile'] != null && !rulesBlocked;

  @override
  void didUpdateWidget(covariant Studio oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (_validationRequested &&
        oldWidget.snapshot['busy'] == true &&
        data['busy'] != true) {
      _finishValidation();
    }
    if (_quickRouteWaiting &&
        oldWidget.snapshot['busy'] == true &&
        data['busy'] != true) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) _finishQuickRoute();
      });
    }
  }

  @override
  void dispose() {
    connectionSearch.dispose();
    logSearch.dispose();
    super.dispose();
  }

  List<Json> rows(String key) => (data[key] as List? ?? const []).cast<Json>();
  Map<String, String> get policyAliases =>
      (data['policyAliases'] as Map?)?.cast<String, String>() ?? const {};
  Map<String, Json> get _uniVpnOutlets => {
    for (final gateway
        in ((data['uniVpn'] as Json?)?['gateways'] as List? ?? const [])
            .cast<Json>())
      if (gateway['policy'] case final String policy) policy: gateway,
  };

  List<String> get _routeOutlets {
    final policies = (data['policies'] as List? ?? const []).cast<String>();
    final uniVpn = _uniVpnOutlets;
    return [
      for (final policy in policies)
        if (policy == 'DIRECT' || policy == 'REJECT') policy,
      for (final policy in policies)
        if (uniVpn.containsKey(policy)) policy,
      for (final policy in policies)
        if (policy != 'DIRECT' &&
            policy != 'REJECT' &&
            !uniVpn.containsKey(policy))
          policy,
    ];
  }

  bool get _manualCapture => (data['capture'] as Json?)?['mode'] == 'manual';

  String get runtimeStatus => switch (data) {
    _ when widget.platformNotice != null => data.isEmpty ? '不可用' : '状态待确认',
    _ when data.isEmpty => '正在读取',
    {'updateRecoveryBlocked': true} => '更新恢复待处理',
    {'recoveryIssue': final String _} => '网络恢复待确认',
    {'busy': true, 'status': final String status} => status,
    {'running': true, 'capture': {'active': true}} => '系统分流中',
    {'running': true, 'capture': {'mode': 'tun'}} => '系统接入待确认',
    {'running': true} => '本地入口已运行',
    _ when rulesBlocked => '规则待恢复',
    {'issue': final String _} => '配置待修复',
    {'canStart': true} => '代理已停止',
    _ => '待配置',
  };
  String get setupHint => data['profile'] == null
      ? '导入订阅或本地配置，确认节点和规则后再连接。'
      : '使用 RoutingStudio 自研核心，原始配置保持不变。';

  String? get _runtimeIssue {
    final message = data['message'] as String?;
    final profileIssue = data['issue'] as String?;
    final rulesIssue = data['rulesRestoreIssue'] as String?;
    return widget.platformNotice ??
        (data['updateRecoveryBlocked'] == true
            ? ((data['update'] as Json?)?['error'] as String?)
            : null) ??
        (data['recoveryIssue'] as String?) ??
        (widget.page != 0 ? rulesIssue : null) ??
        (widget.page != 3 ? profileIssue : null) ??
        (_actionIssue?.page == null ? _actionIssue?.message : null) ??
        (data['warning'] == true &&
                message != null &&
                message.isNotEmpty &&
                message != rulesIssue &&
                message != profileIssue &&
                message != _actionIssue?.message
            ? message
            : null);
  }

  String? _pageIssue(int page) =>
      _actionIssue?.page == page &&
          _actionIssue?.message != widget.platformNotice
      ? _actionIssue?.message
      : null;

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, bounds) {
      final narrow = bounds.maxWidth < 730;
      final padding = narrow ? 17.0 : 34.0;
      return Scaffold(
        body: SafeArea(
          child: Column(
            children: [
              _Header(
                page: widget.page,
                narrow: narrow,
                navigate: widget.onNavigate,
                running: data.isEmpty || widget.platformNotice != null
                    ? null
                    : running,
              ),
              _RuntimeBar(
                narrow: narrow,
                running: running,
                status: runtimeStatus,
                issue: _runtimeIssue,
                profile: data['profile'] as String?,
                addresses: running && !narrow && widget.page != 1
                    ? () => widget.onNavigate(1)
                    : null,
                action: _runtimeAction(),
              ),
              if ((running && pendingChanges) ||
                  (!running && widget.page == 0 && data['dirty'] == true))
                _applyBar(padding),
              if (widget.page == 2)
                Padding(
                  padding: EdgeInsets.fromLTRB(padding, 12, padding, 0),
                  child: Center(
                    child: ConstrainedBox(
                      constraints: const BoxConstraints(maxWidth: 1120),
                      child: SizedBox(
                        width: double.infinity,
                        child: _connectionTabs(),
                      ),
                    ),
                  ),
                ),
              Expanded(
                child: PageStorage(
                  bucket: pageStorage,
                  child: SingleChildScrollView(
                    key: PageStorageKey(
                      widget.page == 2
                          ? 'page-2-${connectionMode.name}'
                          : 'page-${widget.page}',
                    ),
                    padding: EdgeInsets.fromLTRB(
                      padding,
                      widget.page == 2 ? 13 : (narrow ? 16 : 23),
                      padding,
                      32,
                    ),
                    child: Center(
                      child: ConstrainedBox(
                        constraints: const BoxConstraints(maxWidth: 1120),
                        child: SizedBox(
                          width: double.infinity,
                          child: switch (widget.page) {
                            0 => _rules(narrow),
                            1 when _snapshotStale => const _Empty(
                              icon: Icons.lan_outlined,
                              title: '代理入口待确认',
                              description: '恢复读取工作区状态后，自动刷新可用入口。',
                            ),
                            1 => _addresses(),
                            2 => _connections(),
                            _ => _configuration(narrow),
                          },
                        ),
                      ),
                    ),
                  ),
                ),
              ),
            ],
          ),
        ),
        bottomNavigationBar: narrow
            ? NavigationBar(
                height: 66,
                backgroundColor: surface,
                indicatorColor: accentWash,
                selectedIndex: widget.page,
                onDestinationSelected: widget.onNavigate,
                destinations: [
                  for (var index = 0; index < pages.length; index++)
                    NavigationDestination(
                      icon: Icon(icons[index]),
                      label: pages[index],
                    ),
                ],
              )
            : null,
      );
    },
  );

  Widget _runtimeAction() {
    if (data['recoveryIssue'] != null) {
      return FilledButton.icon(
        onPressed: canChange && data['canRetryRecovery'] == true
            ? () => _perform('retryRecovery')
            : null,
        icon: const Icon(Icons.restore_rounded, size: 18),
        label: Text(data['busy'] == true ? '正在恢复网络' : '重试恢复'),
      );
    }
    final busy = data['busy'] == true;
    final canStart = data['canStart'] == true;
    final canCancel = data['canCancel'] == true;
    final setup = !busy && !running && !canStart && data.isNotEmpty;
    final restoreRules = setup && rulesBlocked && data['profile'] != null;
    if (setup && !restoreRules && widget.page == 3) {
      return const SizedBox(height: 40);
    }
    return FilledButton.icon(
      key: const ValueKey('runtime'),
      style: FilledButton.styleFrom(
        backgroundColor: running ? accentWash : accent,
        foregroundColor: running ? accent : Colors.white,
        minimumSize: const Size(0, 40),
        padding: const EdgeInsets.symmetric(horizontal: 12),
      ),
      onPressed:
          widget.working ||
              widget.platformNotice != null ||
              (restoreRules && widget.page == 0 && data['dirty'] == true) ||
              (busy ? !canCancel : !canStart && !running && !setup)
          ? null
          : () {
              if (setup) {
                if (restoreRules) {
                  setState(() => _showClashRules = false);
                  if (widget.page == 0) {
                    _openRules();
                  } else {
                    widget.onNavigate(0);
                  }
                } else {
                  widget.onNavigate(3);
                }
              } else {
                _perform(
                  busy
                      ? 'cancel'
                      : running
                      ? 'stop'
                      : 'start',
                );
              }
            },
      icon: Icon(
        busy
            ? Icons.close_rounded
            : running
            ? Icons.stop_rounded
            : setup
            ? Icons.arrow_forward_rounded
            : Icons.play_arrow_rounded,
        size: 19,
      ),
      label: Text(
        busy
            ? (canCancel ? '取消操作' : '处理中')
            : running
            ? '停止代理'
            : setup
            ? (restoreRules ? '恢复规则' : '前往配置')
            : data['dirty'] == true
            ? '保存并启动'
            : '启动代理',
      ),
    );
  }

  Widget _applyBar(double padding) {
    final applying =
        running && data['busy'] == true && data['status'] == '正在热更新';
    return ColoredBox(
      color: accentWash,
      child: Padding(
        padding: EdgeInsets.symmetric(horizontal: padding, vertical: 4),
        child: Row(
          children: [
            Expanded(
              child: Semantics(
                liveRegion: true,
                child: Text(
                  applying
                      ? '正在热应用，已有连接继续运行。'
                      : running
                      ? '有变更待应用。'
                      : '有未保存的规则修改。',
                ),
              ),
            ),
            const SizedBox(width: 8),
            FilledButton(
              key: const ValueKey('apply-changes'),
              onPressed: canChange && !_savingRules
                  ? () => _saveRuleChanges(running ? 'apply' : 'saveRules')
                  : null,
              child: Text(
                applying
                    ? '正在应用…'
                    : _savingRules
                    ? '正在保存…'
                    : running
                    ? '保存并应用'
                    : '保存规则',
              ),
            ),
          ],
        ),
      ),
    );
  }

  Future<void> _saveRuleChanges(String command) async {
    setState(() => _savingRules = true);
    try {
      await _perform(command);
    } finally {
      if (mounted) setState(() => _savingRules = false);
    }
  }

  Future<void> _setRuleEnabled(int index, bool enabled) async {
    setState(() => _updatingRule = index);
    try {
      await _perform('setRuleEnabled', {'index': index, 'enabled': enabled});
    } finally {
      if (mounted) setState(() => _updatingRule = null);
    }
  }

  void _openClashRules() {
    setState(() => _showClashRules = true);
    widget.onNavigate(0);
  }

  Widget _rules(bool narrow) {
    final rules = rows('rules');
    final clash = data['clash'] as Json?;
    final aliases = policyAliases;
    final gateways = _uniVpnOutlets;
    final importedCount = clash?['ruleCount'] as int? ?? 0;
    final showingClash =
        importedCount > 0 && (_showClashRules ?? rules.isEmpty);
    final current = rules.isEmpty ? -1 : math.min(selected, rules.length - 1);
    final list = Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (rules.isEmpty)
          _Empty(
            icon: icons[0],
            title: data['profile'] == null ? '还没有配置' : '还没有自定义规则',
            description: data['profile'] == null
                ? setupHint
                : gateways.isNotEmpty
                ? '已导入的 UniVPN 站点可以在「新建规则」中选为出口。'
                : '没有自定义规则时，直接使用原配置的匹配顺序。',
            action: data['profile'] == null
                ? TextButton(
                    onPressed: () => widget.onNavigate(3),
                    child: const Text('打开配置'),
                  )
                : null,
          )
        else
          _RuleList(
            narrow: narrow,
            rows: [
              for (var index = 0; index < rules.length; index++)
                _RuleTile(
                  key: ValueKey('rule-$index'),
                  rule: rules[index],
                  alias: aliases[rules[index]['policy']],
                  uniVpn: gateways[rules[index]['policy']],
                  index: index,
                  narrow: narrow,
                  selected: current == index,
                  updating: _updatingRule == index,
                  onEnabled: editable && _updatingRule == null
                      ? (enabled) => _setRuleEnabled(index, enabled)
                      : null,
                  onTap: () {
                    setState(() => selected = index);
                    if (narrow) _showRuleDetails(index, rules);
                  },
                ),
            ],
          ),
      ],
    );
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '分流规则',
          caption: '${rules.length} 条自定义 · $importedCount 条 Clash 导入',
          action: FilledButton.icon(
            key: const ValueKey('new-rule'),
            onPressed: editable ? () => _edit(-1) : null,
            icon: const Icon(Icons.add_rounded, size: 19),
            label: const Text('新建规则'),
          ),
        ),
        const SizedBox(height: 14),
        if ((data['rulesRestoreIssue'] as String? ?? _pageIssue(0))
            case final String issue)
          _Notice(issue, warning: true),
        if (running && !_snapshotStale)
          _RoutingFeedback(
            data: data,
            onConnections: () => _viewConnections(),
            copy: _copy,
          ),
        if (importedCount > 0) ...[
          const SizedBox(height: 12),
          Align(
            alignment: Alignment.centerLeft,
            child: SegmentedButton<bool>(
              key: const ValueKey('rule-source'),
              showSelectedIcon: false,
              segments: const [
                ButtonSegment(value: false, label: Text('自定义')),
                ButtonSegment(value: true, label: Text('Clash 导入')),
              ],
              selected: {showingClash},
              onSelectionChanged: (source) =>
                  setState(() => _showClashRules = source.single),
            ),
          ),
        ],
        if (data['profile'] != null) ...[
          const SizedBox(height: 7),
          Wrap(
            spacing: narrow ? 0 : 6,
            children: [
              if (!showingClash)
                OutlinedButton.icon(
                  key: const ValueKey('choose-application'),
                  onPressed: editable ? _newApplicationRule : null,
                  icon: const Icon(Icons.apps_rounded, size: 18),
                  label: const Text('选择应用'),
                ),
              if (!showingClash || rulesBlocked)
                Tooltip(
                  message: data['dirty'] == true ? '先保存当前修改' : '打开本地规则文件',
                  child: TextButton(
                    onPressed: canChange && data['dirty'] != true
                        ? _openRules
                        : null,
                    child: Text(rulesBlocked ? '重新打开规则' : '打开规则'),
                  ),
                ),
              if (!showingClash ||
                  (clash?['disabledRuleCount'] as int? ?? 0) > 0)
                TextButton(
                  onPressed:
                      (rules.isNotEmpty ||
                              (clash?['disabledRuleCount'] as int? ?? 0) > 0 ||
                              (data['defaultOutlet'] as Json?)?['selected'] !=
                                  null) &&
                          canChange
                      ? _exportRules
                      : null,
                  child: const Text('导出脚本'),
                ),
            ],
          ),
        ],
        if (data['profile'] != null && !rulesBlocked && !showingClash)
          _HelpDetails(
            title: '如何检查规则生效',
            message: (data['capture'] as Json?)?['mode'] == 'manual'
                ? '在应用中填入代理地址，再访问目标并核对命中记录。'
                : '启动系统分流 → 在目标应用访问 → 到「连接」核对命中规则。',
          ),
        const SizedBox(height: 14),
        if (showingClash)
          _clashRules(clash!)
        else if (narrow || current < 0)
          list
        else
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(child: list),
              const SizedBox(width: 18),
              SizedBox(width: 268, child: _inspector(current, rules)),
            ],
          ),
      ],
    );
  }

  Widget _clashRules(Json clash) {
    final count = clash['ruleCount'] as int;
    final revision = clash['rulesRevision'] as String?;
    final read = widget.readImportedRules;
    final preview =
        (clash['rulePreviewRows'] as List?)?.cast<Json>() ??
        [
          for (final (index, text)
              in (clash['rulePreview'] as List? ?? const []).indexed)
            {'index': index, 'text': text, 'enabled': true},
        ];
    return _ImportedClashRules(
      key: ValueKey(revision ?? data['profile']),
      ruleCount: count,
      disabledCount: clash['disabledRuleCount'] as int? ?? 0,
      preview: preview,
      readPage: read == null ? null : (offset) => read(offset, revision),
      aliases: policyAliases,
      canEdit: editable,
      running: running,
      setEnabled: revision == null || read == null
          ? null
          : (index, enabled) => widget.command('setImportedRuleEnabled', {
              'revision': revision,
              'index': index,
              'enabled': enabled,
            }),
    );
  }

  Future<void> _showRuleDetails(int index, List<Json> rules) async {
    final action = await showModalBottomSheet<String>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      showDragHandle: true,
      backgroundColor: surface,
      barrierColor: const Color(0x66181d2b),
      constraints: const BoxConstraints(maxWidth: 600),
      builder: (context) => SafeArea(
        top: false,
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(14, 0, 14, 14),
          child: _inspector(
            index,
            rules,
            close: (action) => Navigator.pop(context, action),
          ),
        ),
      ),
    );
    if (mounted && editable && action != null) {
      await _ruleAction(action, index);
    }
  }

  Future<void> _ruleAction(String action, int index) => switch (action) {
    'up' => _move(index, -1),
    'down' => _move(index, 1),
    'remove' => _remove(index),
    _ => _edit(index),
  };

  Widget _inspector(
    int index,
    List<Json> rules, {
    ValueChanged<String?>? close,
  }) {
    final rule = rules[index];
    final port = rule['port'] as String;
    final policy = rule['policy'] as String;
    final alias = policyAliases[policy];
    final gateway = _uniVpnOutlets[policy];
    final enabled = rule['enabled'] != false;
    void act(String action) {
      if (close == null) {
        _ruleAction(action, index);
      } else {
        close(action);
      }
    }

    return _Panel(
      padding: const EdgeInsets.all(19),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Expanded(
                child: Semantics(
                  header: true,
                  child: const Text(
                    '规则详情',
                    style: TextStyle(fontWeight: FontWeight.w700, fontSize: 16),
                  ),
                ),
              ),
              _Chip('优先级 ${index + 1}'),
              if (close != null)
                IconButton(
                  tooltip: '关闭详情',
                  onPressed: () => close(null),
                  icon: const Icon(Icons.close_rounded),
                ),
            ],
          ),
          const SizedBox(height: 16),
          _PathNode(
            '匹配条件 · ${routeKinds[rule['kind'] as int]}',
            '${rule['target']}${port.isEmpty ? '' : ' · 端口 $port'}',
          ),
          const Padding(
            padding: EdgeInsets.only(left: 9),
            child: SizedBox(
              height: 17,
              child: VerticalDivider(width: 1, color: hairline),
            ),
          ),
          _PathNode(
            '配置的出口',
            alias ?? (gateway == null ? policy : _uniVpnOutletName(gateway)),
            endpoint: true,
            original: alias == null ? null : policy,
          ),
          if (gateway != null)
            Text(
              _uniVpnOutletStatus(gateway),
              style: const TextStyle(color: gray),
            ),
          if (!enabled)
            const Padding(
              padding: EdgeInsets.only(top: 8),
              child: Text('规则已停用', style: TextStyle(color: gray)),
            ),
          const SizedBox(height: 8),
          TextButton.icon(
            onPressed: rule['kind'] == 0
                ? _snapshotStale || data['checkingApplicationRoute'] == true
                      ? null
                      : () => _perform('diagnoseApplicationRoute', {
                          'index': index,
                        })
                : () => _viewConnections(rule['target'] as String),
            icon: const Icon(Icons.fact_check_outlined, size: 17),
            label: Text(
              rule['kind'] == 0 && data['checkingApplicationRoute'] == true
                  ? '正在诊断…'
                  : '检查这条规则',
            ),
          ),
          if (rule['kind'] == 0) ...[
            if (data['applicationRouteDiagnosis'] case final Json diagnosis
                when !_snapshotStale &&
                    diagnosis['application'] == rule['target'] &&
                    diagnosis['policy'] == policy)
              _ApplicationRouteDiagnosis(diagnosis),
            TextButton(
              onPressed: () => _viewConnections(rule['target'] as String),
              child: const Text('查看应用连接记录'),
            ),
          ],
          const SizedBox(height: 15),
          const Divider(height: 1),
          const SizedBox(height: 9),
          Row(
            children: [
              Expanded(
                child: TextButton(
                  onPressed: editable ? () => act('edit') : null,
                  style: TextButton.styleFrom(
                    alignment: Alignment.centerLeft,
                    padding: const EdgeInsets.symmetric(horizontal: 8),
                  ),
                  child: const Text('编辑规则'),
                ),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '上移规则',
                onPressed: editable && index > 0 ? () => act('up') : null,
                icon: const Icon(Icons.arrow_upward_rounded),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '下移规则',
                onPressed: editable && index + 1 < rules.length
                    ? () => act('down')
                    : null,
                icon: const Icon(Icons.arrow_downward_rounded),
              ),
              IconButton(
                constraints: const BoxConstraints(minWidth: 40, minHeight: 40),
                tooltip: '移除规则',
                onPressed: editable ? () => act('remove') : null,
                icon: const Icon(Icons.delete_outline_rounded),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _addresses() => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      _Section(title: '代理地址', caption: '用于应用的 HTTP 或 SOCKS5 代理设置。'),
      const SizedBox(height: 13),
      _LocalNetworkPanel(
        data: data['network'] as Json?,
        onCheck: canChange && !checkingExit
            ? () => _perform('checkNetwork')
            : null,
      ),
      _HelpDetails(
        title: '出口检测与第三方服务',
        message:
            '本页检测所选入口的出口；目标应用实际使用的规则和出口可在「连接」核对。'
            '选中 DIRECT（直连）时，出口 IP 也可能与本机相同。检测不会修改网络设置。\n'
            '$_exitCheckDisclosure',
      ),
      const SizedBox(height: 6),
      if (_pageIssue(1) case final String issue) ...[
        _Notice(issue, warning: true),
        const SizedBox(height: 8),
      ],
      if (checkingExit) ...[
        const _ExitCheckProgress(),
        const SizedBox(height: 8),
      ] else if (data['exitCheck'] case final Json result) ...[
        _ExitCheckResult(result),
        const SizedBox(height: 8),
      ],
      if (rows('addresses').isEmpty)
        const _Empty(
          icon: Icons.lan_outlined,
          title: '没有可用入口',
          description: '导入配置并启动 Windows 工作区后，可在这里查看本机代理入口。',
        ),
      for (final address in rows('addresses')) ...[
        _addressCard(address),
        const SizedBox(height: 8),
      ],
    ],
  );

  Widget _addressCard(Json address) {
    final entry = address['key'] as String?;
    final name = entry ?? '默认入口';
    final port = address['port'] as int;
    final activePort = running ? address['activePort'] as int : 0;
    final activeAddress = '127.0.0.1:$activePort';
    return _Panel(
      padding: const EdgeInsets.fromLTRB(16, 12, 9, 12),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              _TileIcon(
                entry == null ? Icons.hub_outlined : Icons.apps_rounded,
              ),
              const SizedBox(width: 13),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Tooltip(
                      message: name,
                      child: Text(
                        name,
                        maxLines: 2,
                        overflow: TextOverflow.ellipsis,
                        style: const TextStyle(fontWeight: FontWeight.w700),
                      ),
                    ),
                    Text(
                      running
                          ? activePort == 0
                                ? '入口尚未生效'
                                : activeAddress
                          : port == 0
                          ? '启动时自动分配'
                          : '127.0.0.1:$port',
                      style: const TextStyle(color: gray),
                    ),
                    if (running && (activePort == 0 || activePort != port))
                      Text(
                        '待应用端口：${port == 0 ? '自动分配' : port}',
                        style: const TextStyle(color: accent),
                      ),
                  ],
                ),
              ),
              IconButton(
                tooltip: '更改端口',
                onPressed: canChange ? () => _port(address) : null,
                icon: const Icon(Icons.settings_outlined),
              ),
            ],
          ),
          if (activePort != 0)
            Wrap(
              alignment: WrapAlignment.end,
              spacing: 8,
              runSpacing: 4,
              children: [
                TextButton(
                  onPressed: () => _copy(activeAddress),
                  child: const Text('复制地址'),
                ),
                OutlinedButton.icon(
                  key: ValueKey('check-exit-${entry ?? 'default'}'),
                  onPressed: canChange && !checkingExit
                      ? () => _perform('checkExit', {'value': entry})
                      : null,
                  icon: const Icon(Icons.public, size: 16),
                  label: const Text('检测出口 IP'),
                ),
              ],
            ),
        ],
      ),
    );
  }

  Widget _connectionTabs() => Wrap(
    spacing: 8,
    runSpacing: 4,
    children: [
      for (final mode in _ConnectionMode.values)
        ChoiceChip(
          key: ValueKey(mode.tabKey),
          label: Text(mode.label),
          selected: connectionMode == mode,
          onSelected: (_) => setState(() => connectionMode = mode),
        ),
    ],
  );

  Widget _connections() => switch (connectionMode) {
    _ConnectionMode.live => _LiveConnections(
      connections: rows('activeConnections'),
      issue: data['connectionsIssue'] as String?,
      monitoring: data['monitoringConnections'] == true,
      stale: _snapshotStale || data['connectionsStale'] == true,
      running: running,
      manualCapture: _manualCapture,
      probe: _connectionProbe(),
      onRoute: editable ? _quickRoute : null,
      readTrace: _snapshotStale ? null : widget.readTrace,
      command: widget.command,
    ),
    _ConnectionMode.records => _connectionRecords(),
    _ConnectionMode.logs => _RuntimeLogs(
      logs: rows('logs'),
      search: logSearch,
      copy: _copyText,
      onRoute: editable ? _quickRoute : null,
    ),
  };

  Widget? _connectionProbe() {
    if (_snapshotStale ||
        !running ||
        !rows('addresses').any(
          (address) =>
              address['key'] == null && (address['activePort'] as int) != 0,
        )) {
      return null;
    }
    return _ConnectionProbe(
      onCheck: canChange && !checkingExit
          ? () {
              widget.onNavigate(1);
              _perform('checkExit', const {'value': null});
            }
          : null,
    );
  }

  Widget _connectionRecords() {
    final all = rows('records');
    final session = _snapshotStale
        ? '上次快照（待刷新）'
        : running
        ? '本次会话'
        : '上次会话（代理已停止）';
    final certificatePending = all
        .where((item) => item['certificatePending'] == true)
        .toList();
    final outletUnavailable = all.where(_awaitsUniVpnAuth).toList();
    final failures = all.where(_isConnectionFailure).toList();
    final pendingOutlets = certificatePending
        .map((item) => item['outlet'] as String?)
        .whereType<String>()
        .toSet();
    final pendingCount = certificatePending.length;
    final unavailableCount = outletUnavailable.length;
    final unavailableOutlets = outletUnavailable
        .map((item) => item['outlet'] as String?)
        .whereType<String>()
        .toSet();
    final query = connectionQuery.trim();
    final shown = (onlyFailures ? failures : all)
        .where(
          (item) =>
              query.isEmpty ||
              '${item['target']} ${item['matchedRule'] ?? ''} ${item['outlet']} '
                      '${_matchedRuleLabel(item['matchedRule'] as String?)} '
                      '${item['process'] ?? ''} ${item['application'] ?? ''} '
                      '${(item['processAncestors'] as List? ?? const []).join(' ')}'
                  .toLowerCase()
                  .contains(query),
        )
        .toList();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (pendingCount > 0) ...[
          _Panel(
            padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(
                  children: [
                    const Icon(
                      Icons.verified_user_outlined,
                      size: 20,
                      color: caution,
                    ),
                    const SizedBox(width: 8),
                    Expanded(
                      child: Text(
                        '证书待确认 · ${pendingOutlets.length} 个出口',
                        style: const TextStyle(fontWeight: FontWeight.w700),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 6),
                Text(
                  '这些连接已命中 UniVPN 规则，但认证前被安全拒绝。'
                  '期间有 $pendingCount 条连接因此未转发；'
                  '确认证书后请新建连接。',
                  style: const TextStyle(color: gray),
                ),
                for (final outlet in pendingOutlets) ...[
                  const SizedBox(height: 6),
                  Text(outlet, overflow: TextOverflow.ellipsis),
                ],
                TextButton(
                  onPressed: _showUniVpnSites,
                  child: const Text('核对网关证书'),
                ),
              ],
            ),
          ),
          const SizedBox(height: 12),
        ],
        if (unavailableCount > 0) ...[
          _Panel(
            padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(
                  children: [
                    const Icon(
                      Icons.key_off_outlined,
                      size: 20,
                      color: caution,
                    ),
                    const SizedBox(width: 8),
                    Expanded(
                      child: Text(
                        'UniVPN 待认证 · ${unavailableOutlets.length} 个出口',
                        style: const TextStyle(fontWeight: FontWeight.w700),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 6),
                Text(
                  '这些连接已命中 UniVPN 规则，但账号尚未认证，本次未发起连接。'
                  '期间有 $unavailableCount 条连接因此未转发；'
                  '完成认证后请新建连接。',
                  style: const TextStyle(color: gray),
                ),
                for (final outlet in unavailableOutlets) ...[
                  const SizedBox(height: 6),
                  Text(outlet, overflow: TextOverflow.ellipsis),
                ],
                TextButton(
                  onPressed: _showUniVpnSites,
                  child: const Text('前往认证'),
                ),
              ],
            ),
          ),
          const SizedBox(height: 12),
        ],
        _Section(
          title: '连接记录',
          caption:
              '$session · ${all.length} 条 · '
              '${failures.length} 条拦截或失败${pendingCount > 0 ? ' · $pendingCount 条证书待确认' : ''}'
              '${unavailableCount > 0 ? ' · $unavailableCount 条待认证' : ''}',
          action: FilterChip(
            label: const Text('仅拦截/失败'),
            selected: onlyFailures,
            onSelected: (value) => setState(() => onlyFailures = value),
          ),
        ),
        const SizedBox(height: 13),
        TextField(
          key: const ValueKey('connection-search'),
          controller: connectionSearch,
          decoration: const InputDecoration(
            labelText: '搜索目标、规则或出口',
            prefixIcon: Icon(Icons.search_rounded),
          ),
          onChanged: (_) => setState(() {}),
        ),
        const SizedBox(height: 12),
        if (shown.isEmpty)
          _Empty(
            icon: icons[2],
            title: all.isNotEmpty ? '没有符合筛选的连接' : '尚无连接记录',
            description: all.isNotEmpty
                ? '可修改搜索内容或关闭「仅拦截/失败」。'
                : _snapshotStale
                ? '恢复读取工作区状态后，自动刷新连接记录。'
                : !running
                ? '启动代理后，从目标应用发起连接。$_connectionScope'
                : (data['capture'] as Json?)?['mode'] == 'manual'
                ? '把本机代理地址填入目标应用后，再从该应用发起连接。$_connectionScope'
                : '在目标应用重新发起连接，然后返回查看命中记录。$_connectionScope',
            action: switch ((all.isNotEmpty, running && !_snapshotStale)) {
              (true, _) => TextButton(
                onPressed: () => setState(() {
                  onlyFailures = false;
                  connectionSearch.clear();
                }),
                child: const Text('查看全部连接'),
              ),
              (false, true) => TextButton(
                onPressed: () => widget.onNavigate(1),
                child: const Text('查看代理地址'),
              ),
              _ => null,
            },
          ),
        if (all.isEmpty) ?_connectionProbe(),
        for (final item in shown)
          Padding(
            padding: const EdgeInsets.only(bottom: 7),
            child: _Panel(
              padding: const EdgeInsets.fromLTRB(14, 8, 12, 8),
              child: Row(
                children: [
                  if (_closedNormally(item))
                    const _TileIcon(Icons.link_off_rounded, tint: gray)
                  else
                    _TileIcon(
                      item['problem'] == null
                          ? Icons.check_rounded
                          : Icons.error_outline_rounded,
                      tint: item['problem'] == null ? green : caution,
                    ),
                  const SizedBox(width: 12),
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          item['target'] as String,
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(fontWeight: FontWeight.w700),
                        ),
                        Text(
                          '${item['time']}  ·  ${item['outlet']}',
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(color: gray),
                        ),
                        if (item['process'] != null ||
                            item['application'] != null)
                          Text(
                            _connectionApplication(item),
                            overflow: TextOverflow.ellipsis,
                            style: const TextStyle(color: gray, fontSize: 12),
                          ),
                        Text(
                          _ruleMatched(item)
                              ? '命中：${_matchedRuleLabel(item['matchedRule'] as String?)}'
                              : _matchedRuleLabel(
                                  item['matchedRule'] as String?,
                                ),
                          maxLines: 2,
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(color: ink, fontSize: 12),
                        ),
                      ],
                    ),
                  ),
                  if ((widget.readTrace, item['id']) case (
                    final read?,
                    final String flowId,
                  ) when !_snapshotStale)
                    IconButton(
                      tooltip: '查看连接报文',
                      onPressed: () => _showConnectionTrace(
                        context,
                        flowId: flowId,
                        target: item['target'] as String,
                        readTrace: read,
                      ),
                      icon: const Icon(Icons.data_object_rounded, size: 20),
                    ),
                  _ConnectionActions(
                    item: item,
                    onRoute: editable ? _quickRoute : null,
                  ),
                  const SizedBox(width: 5),
                  ConstrainedBox(
                    constraints: const BoxConstraints(maxWidth: 112),
                    child: Tooltip(
                      message: item['certificatePending'] == true
                          ? '证书待确认，本次未发起认证'
                          : (item['problem'] as String?)?.startsWith(
                                  'UniVPN 账号未认证',
                                ) ==
                                true
                          ? 'UniVPN 账号未认证，本次未发起连接'
                          : item['problem'] as String? ?? '核心已将此连接交给显示的出口',
                      child: _Chip(
                        item['certificatePending'] == true
                            ? '证书待确认'
                            : (item['problem'] as String?)?.startsWith(
                                    'UniVPN 账号未认证',
                                  ) ==
                                  true
                            ? '待认证'
                            : item['problem'] as String? ?? '已转发',
                        warning:
                            (item['problem'] != null &&
                                !_closedNormally(item)) ||
                            item['certificatePending'] == true,
                      ),
                    ),
                  ),
                ],
              ),
            ),
          ),
      ],
    );
  }

  Widget _configuration(bool narrow) {
    final ready = widget.platformNotice == null && data.isNotEmpty;
    final canImport = ready && canChange;
    final policyGroups = rows('policyGroups');
    final renameablePolicies = {
      ..._routeOutlets,
      for (final group in policyGroups)
        ...(group['options'] as List).cast<String>(),
    }.where((policy) => policy != 'DIRECT' && policy != 'REJECT').toList();
    final detected = data['detectedClash'] as Json?;
    final preview = data['clashImportPreview'] as Json?;
    final clash = data['clash'] as Json?;
    final clashCard = _setting(
      Icons.description_outlined,
      'Clash 配置',
      clash == null ? '尚未导入' : data['profile'] as String? ?? '尚未导入',
      null,
      Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (data['issue'] case final String issue) ...[
            _Notice(issue, warning: true),
            const SizedBox(height: 8),
          ],
          if (clash != null) ...[
            Text(
              '订阅来源：${clash['subscriptionName'] ?? '未关联，仅导入本地配置'}',
              style: const TextStyle(fontWeight: FontWeight.w600),
            ),
            if ((clash['proxyProviderNames'] as List).isNotEmpty)
              Text(
                'YAML 节点提供器：${(clash['proxyProviderNames'] as List).join('、')}',
              ),
            if (clash['ruleCount'] as int > 0)
              TextButton(
                onPressed: _openClashRules,
                child: Text('已导入 ${clash['ruleCount']} 条原规则 · 前往规则'),
              ),
            const Divider(),
          ],
          if (ready) ...[
            if (detected?['issue'] case final String issue) ...[
              _Notice(issue, warning: true),
              const SizedBox(height: 8),
            ],
            _HelpDetails(
              title: '本机配置检测说明',
              message: detected == null
                  ? '未在 Clash Verge Rev 默认目录检测到当前配置，可以手动选择文件。'
                  : detected['generated'] == true
                  ? '检测到 Clash Verge Rev 当前生效的合并配置。导入不修改原文件，也不刷新原订阅。'
                  : '检测到 Clash Verge Rev 当前选中的原始配置，不包含合并覆写。导入不修改原文件，也不刷新原订阅。',
            ),
          ],
          Wrap(
            spacing: 6,
            runSpacing: 4,
            children: [
              if (detected != null)
                OutlinedButton(
                  key: const ValueKey('import-clash'),
                  onPressed: canImport ? () => _perform('importClash') : null,
                  child: const Text('预览本机配置'),
                ),
              OutlinedButton(
                onPressed: canImport
                    ? () => _pick(
                        'profile',
                        const XTypeGroup(
                          label: 'Clash 配置',
                          extensions: ['yaml', 'yml', 'json'],
                        ),
                      )
                    : null,
                child: const Text('手动选文件'),
              ),
              if (ready)
                TextButton(
                  key: const ValueKey('detect-clash'),
                  onPressed: canImport ? () => _perform('detectClash') : null,
                  child: const Text('重新检测'),
                ),
            ],
          ),
          if (preview != null) ...[
            const SizedBox(height: 12),
            const Divider(),
            const SizedBox(height: 12),
            ClashImportReview(
              outlets: preview['outlets'] as int,
              rules: preview['rules'] as int,
              replacing: data['profile'] != null,
            ),
            if (preview['subscriptionName'] case final String source)
              Text('订阅来源：$source'),
            if (preview['issue'] case final String issue)
              _Notice(issue, warning: true)
            else
              const Text(
                '导入只读取本地配置。启动、应用或校验时，核心可能访问配置中声明的节点和规则集地址。',
                style: TextStyle(color: gray),
              ),
            const SizedBox(height: 14),
            Wrap(
              spacing: 6,
              runSpacing: 4,
              children: [
                FilledButton(
                  onPressed: canImport
                      ? () => _perform('confirmClashImport')
                      : null,
                  child: const Text('确认导入'),
                ),
                TextButton(
                  onPressed: canImport
                      ? () => _perform('discardClashImport')
                      : null,
                  child: const Text('取消预览'),
                ),
              ],
            ),
          ],
        ],
      ),
    );
    final captureState = data['capture'] as Json? ?? const {};
    final ipv6Profile = switch (captureState['configuredIpv6']) {
      true => '启用',
      false => '禁用',
      _ => '未配置',
    };
    final ipv6Current = switch (captureState['effectiveIpv6']) {
      true => '启用',
      false => '禁用',
      _ => '未就绪',
    };
    // 只展示工作区确认的值，保存失败时不保留下拉框的临时选择。
    Widget captureChoice({
      required Key key,
      required String value,
      required InputDecoration decoration,
      required List<DropdownMenuItem<String>> items,
      required ValueChanged<String>? onChanged,
    }) => InputDecorator(
      decoration: decoration.copyWith(enabled: onChanged != null),
      child: DropdownButtonHideUnderline(
        child: DropdownButton<String>(
          key: key,
          value: value,
          isExpanded: true,
          isDense: true,
          items: items,
          onChanged: onChanged == null
              ? null
              : (next) {
                  if (next != null && next != value) onChanged(next);
                },
        ),
      ),
    );

    final coreCard = _setting(
      Icons.memory_outlined,
      '分流与接入',
      data['core'] as String? ?? '正在读取路由状态',
      switch (data['capture']) {
        {
          'active': true,
          'receivedPackets': final int received,
          'returnedPackets': final int returned,
        } =>
          '网卡已接收 $received 包、返回 $returned 包（含启动自检）。',
        _ => null,
      },
      Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          captureChoice(
            key: ValueKey('capture-mode-${captureState['mode']}'),
            value: captureState['mode'] as String? ?? 'tun',
            decoration: const InputDecoration(labelText: '流量接入方式'),
            items: const [
              DropdownMenuItem(value: 'tun', child: Text('系统分流 · TUN')),
              DropdownMenuItem(value: 'manual', child: Text('仅本地入口 · 高级')),
            ],
            onChanged: ready && canChange && !running
                ? (mode) => _perform('setCaptureMode', {'value': mode})
                : null,
          ),
          const SizedBox(height: 12),
          captureChoice(
            key: ValueKey('ipv6-${captureState['ipv6Override']}'),
            value: switch (captureState['ipv6Override']) {
              true => 'enabled',
              false => 'disabled',
              _ => 'profile',
            },
            decoration: InputDecoration(
              labelText: 'IPv6 转发',
              helperText:
                  '导入配置：$ipv6Profile。'
                  '${running ? '当前运行：$ipv6Current；修改后保存并应用。' : '只影响本工作区，不改原配置。'}',
              helperMaxLines: 4,
            ),
            items: const [
              DropdownMenuItem(value: 'profile', child: Text('跟随导入配置')),
              DropdownMenuItem(value: 'enabled', child: Text('启用 IPv6')),
              DropdownMenuItem(value: 'disabled', child: Text('禁用 IPv6')),
            ],
            onChanged: ready && canChange
                ? (mode) => _perform('setIpv6Enabled', {
                    'enabled': mode == 'profile' ? null : mode == 'enabled',
                  })
                : null,
          ),
          const SizedBox(height: 8),
          const _HelpDetails(
            title: '接入方式说明',
            message:
                '系统分流需要 Windows 管理员授权，停止时恢复本应用接管的网络设置。'
                '仅本地入口需要在目标应用中填写代理地址。',
          ),
          TextButton(
            onPressed: () => widget.onNavigate(2),
            child: const Text('查看实际连接与命中'),
          ),
        ],
      ),
    );
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '工作区配置',
          caption: data['profile'] == null ? setupHint : '管理配置、出口和流量接入。',
          action: Wrap(
            spacing: 8,
            runSpacing: 6,
            children: [
              OutlinedButton(
                onPressed: ready && data['canStart'] == true && !widget.working
                    ? () => _perform('validate')
                    : null,
                child: const Text('校验配置'),
              ),
              WindowExitButton(enabled: !widget.working),
            ],
          ),
        ),
        const SizedBox(height: 13),
        if (_pageIssue(3) case final String issue
            when issue != data['issue']) ...[
          _Notice(issue, warning: true),
          const SizedBox(height: 8),
        ],
        if (data['defaultOutlet'] is Json ||
            policyGroups.isNotEmpty ||
            renameablePolicies.isNotEmpty) ...[
          _setting(
            Icons.alt_route_rounded,
            '出口与策略组',
            policyGroups.isEmpty
                ? '${_routeOutlets.length} 个可选出口'
                : running
                ? (pendingChanges ? '待应用选择' : '当前选中的出口')
                : (policySelectionDirty ? '待保存选择' : '已选出口 · 启动后生效'),
            null,
            Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                if (data['defaultOutlet'] case final Json fallback) ...[
                  _defaultOutlet(fallback),
                  const SizedBox(height: 10),
                ],
                if (renameablePolicies.isNotEmpty)
                  Align(
                    alignment: Alignment.centerLeft,
                    child: OutlinedButton.icon(
                      key: const ValueKey('manage-policy-aliases'),
                      onPressed: canImport
                          ? () => showDialog<void>(
                              context: context,
                              builder: (_) => _PolicyAliasesDialog(
                                policies: renameablePolicies,
                                aliases: policyAliases,
                                uniVpnOutlets: _uniVpnOutlets,
                                submit: (policy, alias) => widget.command(
                                  'setPolicyAlias',
                                  {'policy': policy, 'alias': alias},
                                ),
                              ),
                            )
                          : null,
                      icon: const Icon(Icons.drive_file_rename_outline_rounded),
                      label: const Text('管理出口名称'),
                    ),
                  ),
                for (final (index, group) in policyGroups.indexed) ...[
                  if (index > 0 || renameablePolicies.isNotEmpty)
                    const SizedBox(height: 12),
                  _policyGroup(group),
                ],
                if (policyGroups.isNotEmpty)
                  _HelpDetails(
                    title: '出口选择说明',
                    message: running
                        ? '切换后点击「保存并应用」，新连接使用更新后的选择，代理继续运行。'
                        : '选择后可先保存，启动代理时生效。',
                  ),
                if (!running &&
                    (policySelectionDirty || data['dirty'] == true)) ...[
                  const SizedBox(height: 12),
                  Align(
                    alignment: Alignment.centerLeft,
                    child: FilledButton.tonal(
                      key: const ValueKey('save-policy-selection'),
                      onPressed: editable && !_savingRules
                          ? () => _saveRuleChanges('saveRules')
                          : null,
                      child: Text(
                        _savingRules
                            ? '正在保存…'
                            : policySelectionDirty &&
                                  data['defaultOutlet'] == null
                            ? '保存策略组选择'
                            : '保存规则与出口',
                      ),
                    ),
                  ),
                ],
              ],
            ),
          ),
          const SizedBox(height: 12),
        ],
        if (data['uniVpn'] case final Json uniVpn) ...[
          _UniVpnSettings(
            data: uniVpn,
            canChange: canImport,
            onImport: _importUniVpn,
            onView: _showUniVpnSites,
            onDetect: () => _perform('detectUniVpn'),
            onAutoImport: (enabled) =>
                _perform('setUniVpnAutoImport', {'enabled': enabled}),
          ),
          const SizedBox(height: 12),
        ],
        if (data['update'] case final Json update) ...[
          AppMaintenance(
            update: update,
            startup: data['startup'] as Json?,
            enabled: ready && !widget.working && data['busy'] != true,
            canRecheckRecovery: data['canRecheckUpdateRecovery'] == true,
            command: _perform,
          ),
          const SizedBox(height: 14),
        ],
        if (narrow)
          Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [clashCard, const SizedBox(height: 12), coreCard],
          )
        else
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(flex: 5, child: clashCard),
              const SizedBox(width: 16),
              Expanded(flex: 4, child: coreCard),
            ],
          ),
      ],
    );
  }

  Widget _defaultOutlet(Json state) {
    final inherited = state['inherited'] as String;
    final selected = state['selected'] as String?;
    final policy = selected ?? inherited;
    final options = _routeOutlets;
    final aliases = policyAliases;
    final gateways = _uniVpnOutlets;
    final gateway = gateways[policy];
    final inheritedName = aliases[inherited] ?? _builtInOutlet(inherited);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        InputDecorator(
          decoration: const InputDecoration(labelText: '默认出口'),
          child: DropdownButtonHideUnderline(
            child: DropdownButton<String>(
              key: const ValueKey('default-outlet'),
              isExpanded: true,
              itemHeight: null,
              value: selected ?? '',
              items: [
                DropdownMenuItem(
                  value: '',
                  child: _OutletLabel(
                    inherited,
                    builtInLabel: '跟随配置（$inheritedName）',
                  ),
                ),
                for (final option in options)
                  DropdownMenuItem(
                    value: option,
                    child: _OutletLabel(
                      option,
                      alias: aliases[option],
                      uniVpn: gateways[option],
                      builtInLabel: _builtInOutlet(option),
                    ),
                  ),
                if (selected != null && !options.contains(selected))
                  DropdownMenuItem(
                    value: selected,
                    enabled: false,
                    child: _OutletLabel(selected, builtInLabel: '出口已缺失'),
                  ),
              ],
              onChanged: editable
                  ? (value) {
                      if (value == null || value == (selected ?? '')) return;
                      _perform('setDefaultOutlet', {
                        'policy': value.isEmpty ? null : value,
                      });
                    }
                  : null,
            ),
          ),
        ),
        const SizedBox(height: 6),
        const Text('只用于未命中前面规则的新连接。', style: TextStyle(color: gray)),
        if (gateway != null)
          _UniVpnOutletNotice(
            gateway: gateway,
            manualCapture: _manualCapture,
            onAccounts: _showUniVpnSites,
          ),
      ],
    );
  }

  Widget _policyGroup(Json group) {
    final name = group['name'] as String;
    final options = (group['options'] as List).cast<String>();
    final selectedPolicy = group['selected'] as String?;
    final aliases = policyAliases;
    final gateways = _uniVpnOutlets;
    Widget label(String policy, {bool isDefault = false}) => _OutletLabel(
      policy,
      alias: aliases[policy],
      uniVpn: gateways[policy],
      builtInLabel: policy == 'DIRECT' ? '直连·使用本机出口' : null,
      isDefault: isDefault,
    );

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        label(name),
        const SizedBox(height: 4),
        Semantics(
          label: '${aliases[name] ?? name} 的出口',
          child: InputDecorator(
            decoration: const InputDecoration(isDense: true),
            child: DropdownButtonHideUnderline(
              child: DropdownButton<String>(
                key: ValueKey('policy-group-$name'),
                isExpanded: true,
                itemHeight: null,
                value: options.contains(selectedPolicy) ? selectedPolicy : null,
                hint: options.isEmpty
                    ? const Text('请先校验配置以加载出口')
                    : selectedPolicy == null
                    ? label(options.first, isDefault: true)
                    : label(selectedPolicy),
                items: [
                  for (final policy in options)
                    DropdownMenuItem(value: policy, child: label(policy)),
                ],
                onChanged: canChange && options.isNotEmpty
                    ? (value) {
                        if (value == null || value == selectedPolicy) return;
                        _perform('setPolicySelection', {
                          'group': name,
                          'policy': value,
                        });
                      }
                    : null,
              ),
            ),
          ),
        ),
      ],
    );
  }

  Widget _setting(
    IconData icon,
    String title,
    String value,
    String? detail,
    Widget actions,
  ) => _Panel(
    padding: const EdgeInsets.all(19),
    child: Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        RoutingIconTile(icon),
        const SizedBox(height: 11),
        Text(
          title,
          style: const TextStyle(fontSize: 18, fontWeight: FontWeight.w700),
        ),
        const SizedBox(height: 5),
        Tooltip(
          message: value,
          child: Text(value, maxLines: 1, overflow: TextOverflow.ellipsis),
        ),
        if (detail != null) ...[
          const SizedBox(height: 4),
          Text(detail, style: const TextStyle(color: gray)),
        ],
        const SizedBox(height: 15),
        actions,
      ],
    ),
  );

  Future<void> _perform(String command, [Json args = const {}]) async {
    final page = switch (command) {
      'start' || 'stop' || 'apply' || 'cancel' => null,
      'checkNetwork' || 'checkExit' => 1,
      _ => widget.page,
    };
    if (_actionIssue != null) setState(() => _actionIssue = null);
    if (command == 'validate') _validationRequested = true;
    final error = await widget.command(command, args);
    if (!mounted) return;
    if (error != null) {
      if (command == 'validate') _validationRequested = false;
      setState(() => _actionIssue = (page: page, message: error));
      return;
    }
    if (command == 'confirmClashImport') {
      _openClashRules();
    }
    if (!const {
      'validate',
      'saveRules',
      'exportRules',
      'confirmClashImport',
    }.contains(command)) {
      return;
    }
    // 命令回包后，等父组件先提交快照再判断操作结果。
    await WidgetsBinding.instance.endOfFrame;
    if (!mounted) return;
    if (command == 'validate') {
      if (_validationRequested && data['busy'] != true) _finishValidation();
      return;
    }
    if (data['warning'] == true) return;
    final feedback = switch (command) {
      'saveRules' when data['dirty'] != true => '规则已保存。',
      'exportRules' => '脚本已导出。',
      'confirmClashImport' => '已导入 Clash 配置。',
      _ => null,
    };
    if (feedback != null) _toast(feedback);
  }

  void _finishValidation() {
    _validationRequested = false;
    if (data['validated'] == true && data['warning'] != true) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) _toast('配置校验通过。');
      });
      WidgetsBinding.instance.ensureVisualUpdate();
    }
  }

  void _toast(String text) => ScaffoldMessenger.of(context)
    ..removeCurrentSnackBar()
    ..showSnackBar(
      SnackBar(
        content: Text(text),
        behavior: SnackBarBehavior.floating,
        duration: const Duration(seconds: 2),
      ),
    );

  Future<void> _copy(String address) => _copyText(address, '已复制 $address');

  Future<void> _copyText(String value, String feedback) async {
    await Clipboard.setData(ClipboardData(text: value));
    if (mounted) _toast(feedback);
  }

  Future<void> _importUniVpn() async {
    final error = await widget.command('importUniVpn');
    if (!mounted) return;
    if (error != null) {
      _toast(error);
      return;
    }
    // 等父组件把导入后的快照传给 Studio，再打开站点列表。
    await WidgetsBinding.instance.endOfFrame;
    if (mounted) await _showUniVpnSites();
  }

  Future<void> _showUniVpnSites() => showDialog<void>(
    context: context,
    builder: (_) => _SavedUniVpnSites(
      credentialCommand: canChange ? widget.command : null,
      readGateways: () => [
        for (final gateway
            in ((data['uniVpn'] as Json)['gateways'] as List).cast<Json>())
          if (policyAliases[gateway['policy']] case final alias?)
            {...gateway, 'policyAlias': alias}
          else
            gateway,
      ],
      copy: _copyText,
      systemCaptureActive:
          data['capture'] is Json &&
          (data['capture'] as Json)['active'] == true,
      inspect: canChange
          ? (index) => widget.command('inspectUniVpn', {'index': index})
          : null,
      trust: canChange
          ? (index, sha256) => widget.command('trustUniVpnCertificate', {
              'index': index,
              'sha256': sha256,
            })
          : null,
      connect: canChange
          ? (index, secret, domain, tlsName, onDemand) =>
                widget.command('connectUniVpn', {
                  'index': index,
                  'secret': secret,
                  'domain': domain,
                  'tlsName': tlsName,
                  'onDemand': onDemand,
                })
          : null,
      disconnect: (index) =>
          widget.command('disconnectUniVpn', {'index': index}),
      submitOtp: (index, code) =>
          widget.command('submitUniVpnOtp', {'index': index, 'code': code}),
      saveUsername: canChange
          ? (index, username) => widget.command('setUniVpnUsername', {
              'index': index,
              'username': username,
            })
          : null,
    ),
  );

  Future<void> _pick(String command, XTypeGroup type) async {
    final file = await FileSelectorWindows().openFile(
      acceptedTypeGroups: [type],
    );
    if (mounted && file != null) await _perform(command, {'value': file.path});
  }

  Future<void> _openRules() =>
      _pick('loadRules', const XTypeGroup(label: '分流规则', extensions: ['json']));
  Future<void> _exportRules() =>
      _saveFile('exportRules', 'routing-rules.js', 'js');

  Future<void> _saveFile(String command, String name, String extension) async {
    final file = await FileSelectorWindows().getSaveLocation(
      options: SaveDialogOptions(suggestedName: name),
      acceptedTypeGroups: [
        XTypeGroup(label: extension.toUpperCase(), extensions: [extension]),
      ],
    );
    if (mounted && file != null) await _perform(command, {'value': file.path});
  }

  void _viewConnections([String query = '']) {
    connectionSearch.text = query;
    setState(() {
      connectionMode = _ConnectionMode.records;
      onlyFailures = false;
    });
    widget.onNavigate(2);
  }

  Future<void> _quickRoute(int kind, String target) async {
    if (_actionIssue != null) setState(() => _actionIssue = null);
    final changed = await showDialog<bool>(
      context: context,
      builder: (_) => _Editor(
        readOutlets: () => (policies: _routeOutlets, gateways: _uniVpnOutlets),
        aliases: policyAliases,
        manualCapture: _manualCapture,
        onAccounts: _showUniVpnSites,
        initialKind: kind,
        initialTarget: target,
        quick: true,
        submit: (rule) => widget.command('quickRoute', {'rule': rule}),
      ),
    );
    if (changed != true || !mounted) return;
    await WidgetsBinding.instance.endOfFrame;
    if (!mounted) return;
    _quickRouteWaiting = true;
    if (data['busy'] == true) {
      _toast('快捷规则已保存，正在应用。已有连接保持原出口。');
    } else {
      _finishQuickRoute();
    }
  }

  void _finishQuickRoute() {
    if (!_quickRouteWaiting) return;
    _quickRouteWaiting = false;
    if (running && (pendingChanges || data['warning'] == true)) {
      setState(
        () => _actionIssue = (
          page: null,
          message:
              '快捷规则已保存，但未应用。${data['message'] as String? ?? '请重试「保存并应用」。'}',
        ),
      );
    } else {
      _toast(running ? '快捷规则已应用，新连接生效；已有连接保持原出口。' : '快捷规则已保存，下次启动生效。');
    }
  }

  Future<void> _newApplicationRule() async {
    final application = await showDialog<String>(
      context: context,
      builder: (_) => _ApplicationPicker(read: widget.readApplications),
    );
    if (mounted && application != null) {
      await _edit(-1, initialKind: 0, application: application);
    }
  }

  Future<void> _edit(
    int index, {
    int initialKind = 1,
    String? application,
  }) async {
    final entries = rows('rules');
    final changed = await showDialog<bool>(
      context: context,
      builder: (_) => _Editor(
        rule: index == -1 ? null : entries[index],
        readOutlets: () => (policies: _routeOutlets, gateways: _uniVpnOutlets),
        aliases: policyAliases,
        manualCapture: _manualCapture,
        onAccounts: _showUniVpnSites,
        initialKind: initialKind,
        readApplications: widget.readApplications,
        initialTarget: application,
        submit: (rule) =>
            widget.command('setRule', {'index': index, 'rule': rule}),
      ),
    );
    if (changed == true && mounted) {
      setState(() {
        selected = index == -1 ? entries.length : index;
        _showClashRules = false;
      });
    }
  }

  Future<void> _move(int index, int offset) async {
    final destination = index + offset;
    final error = await widget.command('move', {
      'index': index,
      'destination': destination,
    });
    if (!mounted) return;
    if (error == null) {
      setState(() => selected = destination);
    } else {
      setState(() => _actionIssue = (page: 0, message: error));
    }
  }

  Future<void> _remove(int index) async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('移除规则？'),
        content: Text(
          '移除「${rows('rules')[index]['target']}」。'
          '${running ? '保存并应用后，' : ''}后续流量会继续匹配剩余规则。',
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context),
            child: const Text('取消'),
          ),
          FilledButton(
            style: FilledButton.styleFrom(backgroundColor: caution),
            onPressed: () => Navigator.pop(context, true),
            child: const Text('移除'),
          ),
        ],
      ),
    );
    if (confirmed == true && mounted) {
      await _perform('remove', {'index': index});
    }
  }

  Future<void> _port(Json address) => showDialog<void>(
    context: context,
    builder: (_) => _PortEditor(
      address: address,
      submit: (port) =>
          widget.command('setPort', {'value': address['key'], 'port': port}),
    ),
  );
}
