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
    this.readClashRules,
    this.readApplications,
    this.platformNotice,
  });
  final int page;
  final ValueChanged<int> onNavigate;
  final Json snapshot;
  final bool working;
  final StudioCommand command;
  final Future<List<String>> Function(int)? readClashRules;
  final Future<List<Json>> Function()? readApplications;
  final String? platformNotice;

  @override
  State<Studio> createState() => _StudioState();
}

class _StudioState extends State<Studio> {
  int selected = 0;
  bool onlyFailures = false;
  bool _validationRequested = false;
  bool _quickRouteWaiting = false;
  ({int? page, String message})? _actionIssue;
  _ConnectionMode connectionMode = _ConnectionMode.records;
  final connectionSearch = TextEditingController();
  final logSearch = TextEditingController();
  String get connectionQuery => connectionSearch.text.toLowerCase();
  final pageStorage = PageStorageBucket();
  Json get data => widget.snapshot;
  bool get running => data['running'] == true;
  bool get policySelectionDirty => data['policySelectionDirty'] == true;
  bool get pendingChanges =>
      data['pendingChanges'] == true || policySelectionDirty;
  bool get checkingExit => data['checkingExit'] == true;
  bool get canChange =>
      !widget.working && data['busy'] != true && widget.platformNotice == null;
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
  String get runtimeStatus => switch (data) {
    _ when widget.platformNotice != null => '不可用',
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
                showWorkspaceLabel: bounds.maxWidth >= 840,
                navigate: widget.onNavigate,
                running: data.isEmpty ? null : running,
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
              if (running && pendingChanges) _applyBar(padding),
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
      return const SizedBox.shrink();
    }
    final busy = data['busy'] == true;
    final canStart = data['canStart'] == true;
    final canCancel = data['canCancel'] == true;
    final setup = !busy && !running && !canStart && data.isNotEmpty;
    if (setup && widget.page == 3) return const SizedBox(height: 40);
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
              (busy ? !canCancel : !canStart && !running && !setup)
          ? null
          : () {
              if (setup) {
                widget.onNavigate(rulesBlocked ? 0 : 3);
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
            ? (rulesBlocked ? '恢复规则' : '前往配置')
            : data['dirty'] == true
            ? '保存并启动'
            : '启动代理',
      ),
    );
  }

  Widget _applyBar(double padding) => ColoredBox(
    color: accentWash,
    child: Padding(
      padding: EdgeInsets.symmetric(horizontal: padding, vertical: 4),
      child: Row(
        children: [
          Expanded(
            child: Semantics(
              liveRegion: true,
              child: const Text('有变更待应用，代理继续运行。'),
            ),
          ),
          const SizedBox(width: 8),
          FilledButton(
            key: const ValueKey('apply-changes'),
            onPressed: canChange ? () => _perform('apply') : null,
            child: const Text('保存并应用'),
          ),
        ],
      ),
    ),
  );

  Widget _rules(bool narrow) {
    final rules = rows('rules');
    final clash = data['clash'] as Json?;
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
                  index: index,
                  narrow: narrow,
                  selected: current == index,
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
          caption:
              '${rules.length} 条自定义 · ${clash?['ruleCount'] ?? 0} 条导入${data['dirty'] == true ? ' · 有修改' : ''}',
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
        if (running)
          _RoutingFeedback(
            data: data,
            onConnections: () => _viewConnections(),
            copy: _copy,
          ),
        if (data['profile'] != null) ...[
          const SizedBox(height: 7),
          Wrap(
            spacing: narrow ? 0 : 6,
            children: [
              OutlinedButton.icon(
                key: const ValueKey('choose-application'),
                onPressed: editable ? _newApplicationRule : null,
                icon: const Icon(Icons.apps_rounded, size: 18),
                label: const Text('选择应用'),
              ),
              Tooltip(
                message: data['dirty'] == true ? '先保存当前修改' : '打开本地规则文件',
                child: TextButton(
                  onPressed:
                      canChange &&
                          data['profile'] != null &&
                          data['dirty'] != true
                      ? _openRules
                      : null,
                  child: Text(rulesBlocked ? '重新打开规则' : '打开规则'),
                ),
              ),
              if (!running)
                TextButton(
                  onPressed: editable && data['dirty'] == true
                      ? _saveRules
                      : null,
                  child: const Text('保存规则'),
                ),
              TextButton(
                onPressed:
                    rules.isNotEmpty && !widget.working && data['busy'] != true
                    ? _exportRules
                    : null,
                child: const Text('导出脚本'),
              ),
            ],
          ),
        ],
        if (data['profile'] != null && !rulesBlocked)
          _HelpDetails(
            title: '如何检查规则生效',
            message: (data['capture'] as Json?)?['mode'] == 'manual'
                ? '在应用中填入代理地址，再访问目标并核对命中记录。'
                : '启动系统分流 → 在目标应用访问 → 到「连接」核对命中规则。',
          ),
        const SizedBox(height: 14),
        if (clash != null && rules.isEmpty) ...[
          _clashRuleSummary(clash),
          const SizedBox(height: 12),
        ],
        if (narrow || current < 0)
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
        if (clash != null && rules.isNotEmpty) ...[
          const SizedBox(height: 12),
          _clashRuleSummary(clash),
        ],
      ],
    );
  }

  Widget _clashRuleSummary(Json clash) {
    final count = clash['ruleCount'] as int;
    final read = widget.readClashRules;
    final preview = (clash['rulePreview'] as List? ?? const []).cast<String>();
    return _Panel(
      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 10),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              const Icon(Icons.rule_folder_outlined, size: 20, color: accent),
              const SizedBox(width: 8),
              Expanded(
                child: Text(
                  'Clash 原规则 · $count 条',
                  style: const TextStyle(fontWeight: FontWeight.w700),
                ),
              ),
              if (count > 0 && read != null)
                TextButton(
                  onPressed: () => showDialog<void>(
                    context: context,
                    builder: (_) => _ImportedClashRulesDialog(
                      ruleCount: count,
                      readPage: read,
                    ),
                  ),
                  child: const Text('查看 Clash 原规则'),
                ),
            ],
          ),
          for (final (index, rule) in preview.indexed)
            Padding(
              padding: const EdgeInsets.only(top: 3),
              child: Tooltip(
                message: rule,
                child: Text(
                  '${index + 1}. $rule',
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: const TextStyle(fontSize: 12, color: gray),
                ),
              ),
            ),
        ],
      ),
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
          _PathNode('配置的出口', rule['policy'] as String, endpoint: true),
          const SizedBox(height: 8),
          TextButton.icon(
            onPressed: () => _viewConnections(rule['target'] as String),
            icon: const Icon(Icons.fact_check_outlined, size: 17),
            label: const Text('检查这条规则'),
          ),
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
      stale: data['connectionsStale'] == true,
      running: running,
      probe: _connectionProbe(),
      onRoute: editable ? _quickRoute : null,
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
    if (!running ||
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
    final failures = all.where((item) => item['problem'] != null).toList();
    final shown = (onlyFailures ? failures : all)
        .where(
          (item) =>
              '${item['target']} ${item['matchedRule'] ?? ''} ${item['outlet']}'
                  .toLowerCase()
                  .contains(connectionQuery),
        )
        .toList();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Section(
          title: '连接记录',
          caption:
              '${data['running'] == true ? '本次会话' : '上次会话（代理已停止）'} · ${all.length} 条 · ${failures.length} 条拦截或失败',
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
                : !running
                ? '启动代理后，从目标应用发起连接。$_connectionScope'
                : (data['capture'] as Json?)?['mode'] == 'manual'
                ? '把本机代理地址填入目标应用后，再从该应用发起连接。$_connectionScope'
                : '在目标应用重新发起连接，然后返回查看命中记录。$_connectionScope',
            action: switch ((all.isNotEmpty, data['running'] == true)) {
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
                        Text(
                          '命中：${_matchedRuleLabel(item['matchedRule'] as String?)}',
                          maxLines: 2,
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(color: ink, fontSize: 12),
                        ),
                      ],
                    ),
                  ),
                  _ConnectionActions(
                    item: item,
                    onRoute: editable ? _quickRoute : null,
                  ),
                  const SizedBox(width: 5),
                  ConstrainedBox(
                    constraints: const BoxConstraints(maxWidth: 112),
                    child: Tooltip(
                      message: item['problem'] as String? ?? '核心已将此连接交给显示的出口',
                      child: _Chip(
                        item['problem'] as String? ?? '已转发',
                        warning: item['problem'] != null,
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
    final detected = data['detectedClash'] as Json?;
    final preview = data['clashImportPreview'] as Json?;
    final clash = data['clash'] as Json?;
    final clashCard = _setting(
      Icons.description_outlined,
      'Clash 配置',
      data['profile'] as String? ?? '尚未导入',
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
            TextButton(
              onPressed: () => widget.onNavigate(0),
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
          DropdownButtonFormField<String>(
            key: ValueKey(
              'capture-mode-${(data['capture'] as Json?)?['mode']}',
            ),
            initialValue:
                (data['capture'] as Json?)?['mode'] as String? ?? 'tun',
            isExpanded: true,
            decoration: const InputDecoration(labelText: '流量接入方式'),
            items: const [
              DropdownMenuItem(value: 'tun', child: Text('系统分流 · TUN')),
              DropdownMenuItem(value: 'manual', child: Text('仅本地入口 · 高级')),
            ],
            onChanged: running || data['busy'] == true || widget.working
                ? null
                : (mode) => _perform('setCaptureMode', {'value': mode}),
          ),
          const SizedBox(height: 12),
          DropdownButtonFormField<String>(
            key: ValueKey('ipv6-${captureState['ipv6Override']}'),
            initialValue: switch (captureState['ipv6Override']) {
              true => 'enabled',
              false => 'disabled',
              _ => 'profile',
            },
            isExpanded: true,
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
            onChanged: data['busy'] == true || widget.working
                ? null
                : (mode) => _perform('setIpv6Enabled', {
                    'enabled': mode == 'profile' ? null : mode == 'enabled',
                  }),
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
          action: OutlinedButton(
            onPressed: ready && data['canStart'] == true && !widget.working
                ? () => _perform('validate')
                : null,
            child: const Text('校验配置'),
          ),
        ),
        const SizedBox(height: 13),
        if (_pageIssue(3) case final String issue
            when issue != data['issue']) ...[
          _Notice(issue, warning: true),
          const SizedBox(height: 8),
        ],
        if (policyGroups.isNotEmpty) ...[
          _setting(
            Icons.alt_route_rounded,
            '策略组选项',
            running
                ? (pendingChanges ? '待应用选择' : '当前选中的出口')
                : (policySelectionDirty ? '待保存选择' : '已选出口 · 启动后生效'),
            null,
            Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                for (final (index, group) in policyGroups.indexed) ...[
                  if (index > 0) const SizedBox(height: 12),
                  _policyGroup(group),
                ],
                _HelpDetails(
                  title: '出口选择说明',
                  message: running
                      ? '切换后点击「保存并应用」，新连接使用更新后的选择，代理继续运行。'
                      : '选择后可先保存，启动代理时生效。',
                ),
                if (!running && policySelectionDirty) ...[
                  const SizedBox(height: 12),
                  Align(
                    alignment: Alignment.centerLeft,
                    child: FilledButton.tonal(
                      key: const ValueKey('save-policy-selection'),
                      onPressed: editable ? _saveRules : null,
                      child: const Text('保存策略组选择'),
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

  Widget _policyGroup(Json group) {
    final name = group['name'] as String;
    final options = (group['options'] as List).cast<String>();
    final selectedPolicy = group['selected'] as String?;

    Widget label(String text) => Tooltip(
      message: text,
      child: Text(text, maxLines: 1, overflow: TextOverflow.ellipsis),
    );

    String policyLabel(String policy) =>
        policy == 'DIRECT' ? '直连·使用本机出口' : policy;

    final hint = options.isEmpty
        ? '请先校验配置以加载出口'
        : selectedPolicy == null
        ? '默认：首项（${policyLabel(options.first)}）'
        : policyLabel(selectedPolicy);

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        label(name),
        const SizedBox(height: 4),
        Semantics(
          label: '$name 的出口',
          child: InputDecorator(
            decoration: const InputDecoration(isDense: true),
            child: DropdownButtonHideUnderline(
              child: DropdownButton<String>(
                key: ValueKey('policy-group-$name'),
                isExpanded: true,
                value: options.contains(selectedPolicy) ? selectedPolicy : null,
                hint: label(hint),
                items: [
                  for (final policy in options)
                    DropdownMenuItem(
                      value: policy,
                      child: label(policyLabel(policy)),
                    ),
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
      widget.onNavigate(0);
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
      readGateways: () =>
          ((data['uniVpn'] as Json)['gateways'] as List).cast<Json>(),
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
  Future<void> _saveRules() => _perform('saveRules');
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
        options: (data['policies'] as List).cast<String>(),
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
        options: (data['policies'] as List).cast<String>(),
        initialKind: initialKind,
        readApplications: widget.readApplications,
        initialTarget: application,
        submit: (rule) =>
            widget.command('setRule', {'index': index, 'rule': rule}),
      ),
    );
    if (changed == true && mounted) {
      setState(() => selected = index == -1 ? entries.length : index);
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
